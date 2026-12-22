using System.Diagnostics;
using System.Globalization;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Polling;
using Ips.Modbus.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ips.Modbus.Client.Core;

/// <summary>
/// Executes a one-shot raw Modbus write request across FC <c>0x05</c>, <c>0x06</c>, <c>0x0F</c>, <c>0x10</c>,
/// and <c>0x16</c> with defense-in-depth read-only enforcement, optional wire-exact <c>--verify</c> read-back,
/// <c>modbus.write</c> (<c>Internal</c>) <c>Activity</c> spans, and <c>3000–3999</c> structured log events.
/// </summary>
public static class RawWriteService
{
    public static async Task<RawWriteResult> ExecuteAsync(
        RawWriteRequest request,
        ITcpStreamConnector connector,
        TimeProvider timeProvider,
        IModbusDiagnosticsSink diagnosticsSink,
        IpsTelemetry? telemetry = null,
        ILogger? logger = null,
        SecretRedactor? redactor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(diagnosticsSink);

        var log = logger ?? NullLogger.Instance;
        var secretRedactor = redactor ?? SecretRedactor.Default;
        var target = request.ConnectionOptions.TargetDisplay;
        var addressText = request.Address.ToString();
        var tagLabel = request.Tag ?? string.Empty;

        using var writeActivity = telemetry?.StartModbusWriteActivity(
            target,
            request.UnitId,
            request.EffectiveFunctionCode,
            sessionId: null,
            tagName: request.Tag);

        await using var transport = new ModbusTcpTransport(connector, request.ConnectionOptions, timeProvider, diagnosticsSink);
        await using var client = new ModbusClient(
            transport,
            new ModbusClientOptions(request.ReadOnly, request.ForceMultipleWrites),
            timeProvider);

        var writeOutcome = await DispatchWriteAsync(client, request, cancellationToken).ConfigureAwait(false);
        return await CompleteWriteAndVerifyAsync(
            client,
            request,
            writeOutcome,
            telemetry,
            writeActivity,
            timeProvider,
            log,
            secretRedactor,
            cancellationToken).ConfigureAwait(false);
    }

    public static async Task<RawWriteResult> ExecuteOnConnectionAsync(
        RawWriteRequest request,
        ManagedModbusConnection connection,
        IpsTelemetry? telemetry = null,
        ILogger? logger = null,
        SecretRedactor? redactor = null,
        string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(connection);

        var log = logger ?? NullLogger.Instance;
        var secretRedactor = redactor ?? SecretRedactor.Default;
        var target = request.ConnectionOptions.TargetDisplay;
        var addressText = request.Address.ToString();
        var fcText = FormatFunctionCode(request.EffectiveFunctionCode);

        using var writeActivity = telemetry?.StartModbusWriteActivity(
            target,
            request.UnitId,
            request.EffectiveFunctionCode,
            sessionId,
            tagName: request.Tag);

        if (request.ReadOnly)
        {
            var now = connection.TimeProvider.GetUtcNow();
            var policyMsg = $"Write blocked by read-only policy for FC {fcText}.";
            var policyDiag = new ModbusTransactionDiagnostics(
                target,
                TransactionId: 0,
                request.UnitId,
                request.EffectiveFunctionCode,
                ReadOnlyMemory<byte>.Empty,
                ReadOnlyMemory<byte>.Empty,
                TimeSpan.Zero,
                now,
                now,
                ModbusOutcomeKind.PolicyError,
                ErrorMessage: policyMsg);
            var safePolicy = secretRedactor.Redact(policyMsg);
            IpsLogMessages.WriteBlocked(log, target, addressText, fcText, safePolicy);
            telemetry?.CompleteModbusWriteActivity(writeActivity, succeeded: false, "PolicyBlocked", 0, errorMessage: safePolicy);
            return CreateResult(request, policyDiag, RawWriteOutcomeKind.PolicyBlocked, null, null, null, false, policyMsg, 0);
        }

        var clientOptions = new ModbusClientOptions(request.ReadOnly, request.ForceMultipleWrites);

        try
        {
            // When --verify is active with VerifyDelay == 0, keep write + read-back inside ONE High lease
            // so no Normal poll block can interleave between them (spec §5.5).
            if (request.Verify && request.VerifyDelay == TimeSpan.Zero)
            {
                return await connection.ExecuteHighPriorityAsync(
                    async (rawTransport, ct) =>
                    {
                        // Do NOT dispose client: connection owns rawTransport.
                        var client = new ModbusClient(rawTransport, clientOptions, connection.TimeProvider);
                        var writeOutcome = await DispatchWriteAsync(client, request, ct).ConfigureAwait(false);
                        return await CompleteWriteAndVerifyAsync(
                            client,
                            request,
                            writeOutcome,
                            telemetry,
                            writeActivity,
                            connection.TimeProvider,
                            log,
                            secretRedactor,
                            ct).ConfigureAwait(false);
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            var writeOutcome = await connection.ExecuteHighPriorityAsync(
                (rawTransport, ct) =>
                {
                    // Do NOT dispose client: connection owns rawTransport.
                    var client = new ModbusClient(rawTransport, clientOptions, connection.TimeProvider);
                    return DispatchWriteAsync(client, request, ct);
                },
                cancellationToken).ConfigureAwait(false);

            if (!request.Verify || !writeOutcome.IsSuccess)
            {
                return await CompleteWriteAndVerifyAsync(
                    client: null,
                    request,
                    writeOutcome,
                    telemetry,
                    writeActivity,
                    connection.TimeProvider,
                    log,
                    secretRedactor,
                    cancellationToken).ConfigureAwait(false);
            }

            // VerifyDelay > 0: wait outside the gate, then acquire High priority per read-back attempt.
            var verifyResult = await VerifyReadBackOnConnectionAsync(
                connection,
                clientOptions,
                request,
                log,
                secretRedactor,
                cancellationToken).ConfigureAwait(false);

            return FinalizeVerifyOutcome(
                request,
                writeOutcome.Diagnostics,
                verifyResult,
                telemetry,
                writeActivity,
                log,
                secretRedactor);
        }
        catch (ModbusConnectionOfflineException ex)
        {
            var now = connection.TimeProvider.GetUtcNow();
            var offlineDiag = new ModbusTransactionDiagnostics(
                target,
                TransactionId: 0,
                request.UnitId,
                request.EffectiveFunctionCode,
                ReadOnlyMemory<byte>.Empty,
                ReadOnlyMemory<byte>.Empty,
                TimeSpan.Zero,
                now,
                now,
                ModbusOutcomeKind.TransportError,
                ErrorMessage: ex.Message);
            var safeError = secretRedactor.Redact(ex.Message);
            IpsLogMessages.WriteFailed(log, target, request.UnitId, addressText, fcText, "Offline", safeError);
            telemetry?.CompleteModbusWriteActivity(writeActivity, succeeded: false, "Offline", 0, errorMessage: safeError);
            return CreateResult(request, offlineDiag, RawWriteOutcomeKind.Offline, null, null, null, false, ex.Message, 0);
        }
    }

    private static async Task<RawWriteResult> CompleteWriteAndVerifyAsync(
        ModbusClient? client,
        RawWriteRequest request,
        ModbusTransactionOutcome<ModbusWriteAck> writeOutcome,
        IpsTelemetry? telemetry,
        Activity? writeActivity,
        TimeProvider timeProvider,
        ILogger log,
        SecretRedactor secretRedactor,
        CancellationToken cancellationToken)
    {
        var target = request.ConnectionOptions.TargetDisplay;
        var addressText = request.Address.ToString();
        var tagLabel = request.Tag ?? string.Empty;
        var actualFc = writeOutcome.Diagnostics.FunctionCode;
        var actualFcText = FormatFunctionCode(actualFc);
        var writeRtt = writeOutcome.Diagnostics.Rtt;

        if (!writeOutcome.IsSuccess)
        {
            var failureKind = MapWriteFailureKind(writeOutcome.Kind);
            var safeError = secretRedactor.Redact(writeOutcome.ErrorMessage ?? writeOutcome.Kind.ToString());

            if (writeOutcome.Kind == ModbusOutcomeKind.PolicyError)
            {
                IpsLogMessages.WriteBlocked(log, target, addressText, actualFcText, safeError);
            }
            else
            {
                IpsLogMessages.WriteFailed(log, target, request.UnitId, addressText, actualFcText, failureKind.ToString(), safeError);
            }

            telemetry?.CompleteModbusWriteActivity(
                writeActivity,
                succeeded: false,
                failureKind.ToString(),
                writeRtt.TotalMilliseconds,
                writeOutcome.ExceptionCode,
                safeError);

            return CreateResult(
                request,
                writeOutcome.Diagnostics,
                failureKind,
                verified: null,
                readBackValues: null,
                readBackRawHex: null,
                succeeded: false,
                errorMessage: writeOutcome.ErrorMessage,
                verifyAttempts: 0);
        }

        if (!request.Verify)
        {
            IpsLogMessages.WriteExecuted(log, target, request.UnitId, tagLabel, addressText, actualFcText, "Success", writeRtt.TotalMilliseconds, request.RawHex);
            telemetry?.CompleteModbusWriteActivity(writeActivity, succeeded: true, "Success", writeRtt.TotalMilliseconds);

            return CreateResult(
                request,
                writeOutcome.Diagnostics,
                RawWriteOutcomeKind.Success,
                verified: null,
                readBackValues: null,
                readBackRawHex: null,
                succeeded: true,
                errorMessage: null,
                verifyAttempts: 0);
        }

        var verifyResult = await VerifyReadBackAsync(
            client!,
            request,
            timeProvider,
            log,
            secretRedactor,
            cancellationToken).ConfigureAwait(false);

        return FinalizeVerifyOutcome(
            request,
            writeOutcome.Diagnostics,
            verifyResult,
            telemetry,
            writeActivity,
            log,
            secretRedactor);
    }

    private static RawWriteResult FinalizeVerifyOutcome(
        RawWriteRequest request,
        ModbusTransactionDiagnostics writeDiagnostics,
        VerifyAttemptResult verifyResult,
        IpsTelemetry? telemetry,
        Activity? writeActivity,
        ILogger log,
        SecretRedactor secretRedactor)
    {
        var target = request.ConnectionOptions.TargetDisplay;
        var addressText = request.Address.ToString();
        var tagLabel = request.Tag ?? string.Empty;
        var actualFcText = FormatFunctionCode(writeDiagnostics.FunctionCode);
        var writeRtt = writeDiagnostics.Rtt;

        if (verifyResult.Matched)
        {
            IpsLogMessages.WriteExecuted(log, target, request.UnitId, tagLabel, addressText, actualFcText, "Success", writeRtt.TotalMilliseconds, request.RawHex);
            IpsLogMessages.WriteVerifyPassed(log, target, addressText, verifyResult.Attempts, verifyResult.ReadBackRawHex ?? string.Empty);
            telemetry?.CompleteModbusWriteActivity(writeActivity, succeeded: true, "Success", writeRtt.TotalMilliseconds);

            return CreateResult(
                request,
                writeDiagnostics,
                RawWriteOutcomeKind.Success,
                verified: true,
                verifyResult.ReadBackValues,
                verifyResult.ReadBackRawHex,
                succeeded: true,
                errorMessage: null,
                verifyResult.Attempts);
        }

        var redactedVerifyError = secretRedactor.Redact(verifyResult.ErrorMessage ?? verifyResult.OutcomeKind.ToString());
        IpsLogMessages.WriteVerifyFailed(log, target, addressText, verifyResult.Attempts, redactedVerifyError);
        telemetry?.CompleteModbusWriteActivity(
            writeActivity,
            succeeded: false,
            verifyResult.OutcomeKind.ToString(),
            writeRtt.TotalMilliseconds,
            verifyResult.ExceptionCode,
            redactedVerifyError);

        return CreateResult(
            request,
            writeDiagnostics,
            verifyResult.OutcomeKind,
            verified: false,
            verifyResult.ReadBackValues,
            verifyResult.ReadBackRawHex,
            succeeded: false,
            errorMessage: verifyResult.ErrorMessage,
            verifyResult.Attempts);
    }

    private static async Task<VerifyAttemptResult> VerifyReadBackOnConnectionAsync(
        ManagedModbusConnection connection,
        ModbusClientOptions clientOptions,
        RawWriteRequest request,
        ILogger logger,
        SecretRedactor redactor,
        CancellationToken cancellationToken)
    {
        var maxAttempts = 1 + Math.Max(0, request.VerifyRetries);
        var target = request.ConnectionOptions.TargetDisplay;
        var addressText = request.Address.ToString();
        var effectiveScale = request.RawBypass ? LinearScale.Identity : request.Scale;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (request.VerifyDelay > TimeSpan.Zero)
            {
                await Task.Delay(request.VerifyDelay, connection.TimeProvider, cancellationToken).ConfigureAwait(false);
            }

            VerifyAttemptResult current;
            try
            {
                current = await connection.ExecuteHighPriorityAsync(
                    (rawTransport, ct) =>
                    {
                        var client = new ModbusClient(rawTransport, clientOptions, connection.TimeProvider);
                        return request.OperationKind == RawWriteOperationKind.Coil
                            ? VerifyCoilsOnceAsync(client, request, attempt, ct)
                            : VerifyRegistersOnceAsync(client, request, effectiveScale, attempt, ct);
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (ModbusConnectionOfflineException ex)
            {
                // Preserve the already-succeeded write diagnostics instead of masking it as an Offline write.
                return new VerifyAttemptResult(
                    Matched: false,
                    RawWriteOutcomeKind.Offline,
                    ExceptionCode: null,
                    ReadBackValues: null,
                    ReadBackRawHex: null,
                    $"Verify read-back failed: {ex.Message}",
                    attempt);
            }

            if (current.Matched || attempt == maxAttempts)
            {
                return current;
            }

            IpsLogMessages.WriteVerifyRetry(
                logger,
                target,
                addressText,
                attempt,
                maxAttempts,
                redactor.Redact(current.ErrorMessage ?? current.OutcomeKind.ToString()));
        }

        throw new InvalidOperationException("Verify loop terminated unexpectedly.");
    }

    private static RawWriteResult CreateResult(
        RawWriteRequest request,
        ModbusTransactionDiagnostics diagnostics,
        RawWriteOutcomeKind outcomeKind,
        bool? verified,
        IReadOnlyList<DecodedModbusValue>? readBackValues,
        string? readBackRawHex,
        bool succeeded,
        string? errorMessage,
        int verifyAttempts) =>
        new(
            outcomeKind,
            diagnostics.RxTimestamp,
            request.ConnectionOptions.TargetDisplay,
            request.UnitId,
            request.Tag,
            request.Address.ToString(),
            diagnostics.FunctionCode,
            request.RequestedValues,
            request.RequestedMaskText,
            request.RawHex,
            diagnostics.Rtt,
            verified,
            readBackValues,
            readBackRawHex,
            succeeded,
            errorMessage,
            diagnostics,
            verifyAttempts);

    private static Task<ModbusTransactionOutcome<ModbusWriteAck>> DispatchWriteAsync(
        ModbusClient client,
        RawWriteRequest request,
        CancellationToken cancellationToken)
    {
        return request.OperationKind switch
        {
            RawWriteOperationKind.Coil => DispatchCoilWriteAsync(client, request, cancellationToken),
            RawWriteOperationKind.Register => DispatchRegisterWriteAsync(client, request, cancellationToken),
            RawWriteOperationKind.RegisterBit or RawWriteOperationKind.MaskRegister =>
                client.MaskWriteRegisterAsync(
                    request.UnitId,
                    request.Address.Offset,
                    request.AndMask!.Value,
                    request.OrMask!.Value,
                    request.Timeout,
                    cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(request), request.OperationKind, "Unsupported write operation kind."),
        };
    }

    private static Task<ModbusTransactionOutcome<ModbusWriteAck>> DispatchCoilWriteAsync(
        ModbusClient client,
        RawWriteRequest request,
        CancellationToken cancellationToken)
    {
        var coils = request.Coils!;
        if (request.ExplicitFunctionCode == ModbusFunctionCode.WriteSingleCoil)
        {
            return client.WriteSingleCoilAsync(request.UnitId, request.Address.Offset, coils[0], request.Timeout, cancellationToken);
        }

        if (request.ExplicitFunctionCode == ModbusFunctionCode.WriteMultipleCoils || coils.Length > 1)
        {
            return client.WriteMultipleCoilsAsync(request.UnitId, request.Address.Offset, coils, request.Timeout, cancellationToken);
        }

        return client.WriteCoilAsync(request.UnitId, request.Address.Offset, coils[0], request.Timeout, cancellationToken);
    }

    private static Task<ModbusTransactionOutcome<ModbusWriteAck>> DispatchRegisterWriteAsync(
        ModbusClient client,
        RawWriteRequest request,
        CancellationToken cancellationToken)
    {
        var registers = request.Registers!;
        if (request.ExplicitFunctionCode == ModbusFunctionCode.WriteSingleRegister)
        {
            return client.WriteSingleRegisterAsync(request.UnitId, request.Address.Offset, registers[0], request.Timeout, cancellationToken);
        }

        if (request.ExplicitFunctionCode == ModbusFunctionCode.WriteMultipleRegisters || registers.Length > 1)
        {
            return client.WriteMultipleRegistersAsync(request.UnitId, request.Address.Offset, registers, request.Timeout, cancellationToken);
        }

        return client.WriteRegisterAsync(request.UnitId, request.Address.Offset, registers[0], request.Timeout, cancellationToken);
    }

    private static async Task<VerifyAttemptResult> VerifyReadBackAsync(
        ModbusClient client,
        RawWriteRequest request,
        TimeProvider timeProvider,
        ILogger logger,
        SecretRedactor redactor,
        CancellationToken cancellationToken)
    {
        var maxAttempts = 1 + Math.Max(0, request.VerifyRetries);
        var target = request.ConnectionOptions.TargetDisplay;
        var addressText = request.Address.ToString();
        var effectiveScale = request.RawBypass ? LinearScale.Identity : request.Scale;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (request.VerifyDelay > TimeSpan.Zero)
            {
                await Task.Delay(request.VerifyDelay, timeProvider, cancellationToken).ConfigureAwait(false);
            }

            VerifyAttemptResult current;
            if (request.OperationKind == RawWriteOperationKind.Coil)
            {
                current = await VerifyCoilsOnceAsync(client, request, attempt, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                current = await VerifyRegistersOnceAsync(client, request, effectiveScale, attempt, cancellationToken).ConfigureAwait(false);
            }

            if (current.Matched || attempt == maxAttempts)
            {
                return current;
            }

            IpsLogMessages.WriteVerifyRetry(
                logger,
                target,
                addressText,
                attempt,
                maxAttempts,
                redactor.Redact(current.ErrorMessage ?? current.OutcomeKind.ToString()));
        }

        throw new InvalidOperationException("Verify loop terminated unexpectedly.");
    }

    private static async Task<VerifyAttemptResult> VerifyCoilsOnceAsync(
        ModbusClient client,
        RawWriteRequest request,
        int attempt,
        CancellationToken cancellationToken)
    {
        var expected = request.Coils!;
        var readOutcome = await client.ReadCoilsAsync(
            request.UnitId,
            request.Address.Offset,
            (ushort)expected.Length,
            request.Timeout,
            cancellationToken).ConfigureAwait(false);

        if (!readOutcome.IsSuccess)
        {
            return new VerifyAttemptResult(
                Matched: false,
                MapWriteFailureKind(readOutcome.Kind),
                readOutcome.ExceptionCode,
                ReadBackValues: null,
                ReadBackRawHex: null,
                $"Verify read-back failed: {readOutcome.ErrorMessage ?? readOutcome.Kind.ToString()}",
                attempt);
        }

        var actual = readOutcome.Value!;
        var readBackValues = actual.Select(ModbusValueDecoder.DecodeBit).ToArray();
        var readBackHex = string.Join(' ', actual.Select(RegisterWireCodec.FormatCoilRawHex));
        var expectedHex = string.Join(' ', expected.Select(RegisterWireCodec.FormatCoilRawHex));

        if (actual.AsSpan().SequenceEqual(expected))
        {
            return new VerifyAttemptResult(true, RawWriteOutcomeKind.Success, null, readBackValues, readBackHex, null, attempt);
        }

        return new VerifyAttemptResult(
            Matched: false,
            RawWriteOutcomeKind.VerifyMismatch,
            ExceptionCode: null,
            readBackValues,
            readBackHex,
            $"Verify mismatch: expected [{expectedHex}], read back [{readBackHex}].",
            attempt);
    }

    private static async Task<VerifyAttemptResult> VerifyRegistersOnceAsync(
        ModbusClient client,
        RawWriteRequest request,
        LinearScale effectiveScale,
        int attempt,
        CancellationToken cancellationToken)
    {
        ushort quantity = request.OperationKind switch
        {
            RawWriteOperationKind.Register => (ushort)request.Registers!.Length,
            RawWriteOperationKind.RegisterBit or RawWriteOperationKind.MaskRegister => 1,
            _ => throw new InvalidOperationException($"Unexpected operation kind {request.OperationKind}."),
        };

        var readOutcome = await client.ReadHoldingRegistersAsync(
            request.UnitId,
            request.Address.Offset,
            quantity,
            request.Timeout,
            cancellationToken).ConfigureAwait(false);

        if (!readOutcome.IsSuccess)
        {
            return new VerifyAttemptResult(
                Matched: false,
                MapWriteFailureKind(readOutcome.Kind),
                readOutcome.ExceptionCode,
                ReadBackValues: null,
                ReadBackRawHex: null,
                $"Verify read-back failed: {readOutcome.ErrorMessage ?? readOutcome.Kind.ToString()}",
                attempt);
        }

        var actualWords = readOutcome.Value!;
        var readBackHex = RegisterWireCodec.FormatRawHex(actualWords);

        switch (request.OperationKind)
        {
            case RawWriteOperationKind.Register:
                var expectedWords = request.Registers!;
                var width = RegisterWireCodec.GetRegisterWidth(request.DataType);
                var elementCount = actualWords.Length / width;
                var decodedValues = new DecodedModbusValue[elementCount];
                for (var i = 0; i < elementCount; i++)
                {
                    decodedValues[i] = ModbusValueDecoder.DecodeRegisters(
                        actualWords.AsSpan(i * width, width),
                        request.DataType,
                        request.Endianness,
                        effectiveScale,
                        bitIndex: null);
                }

                if (actualWords.AsSpan().SequenceEqual(expectedWords))
                {
                    return new VerifyAttemptResult(true, RawWriteOutcomeKind.Success, null, decodedValues, readBackHex, null, attempt);
                }

                var expectedHex = RegisterWireCodec.FormatRawHex(expectedWords);
                return new VerifyAttemptResult(
                    false,
                    RawWriteOutcomeKind.VerifyMismatch,
                    null,
                    decodedValues,
                    readBackHex,
                    $"Verify mismatch: expected {expectedHex}, read back {readBackHex}.",
                    attempt);

            case RawWriteOperationKind.RegisterBit:
                var bitIndex = request.Address.BitIndex!.Value;
                var expectedBit = request.RequestedValues![0].AsBool();
                var actualBit = RegisterWireCodec.ExtractBit(actualWords[0], bitIndex);
                var bitDecoded = new[] { DecodedModbusValue.FromBool(actualBit) };
                if (actualBit == expectedBit)
                {
                    return new VerifyAttemptResult(true, RawWriteOutcomeKind.Success, null, bitDecoded, readBackHex, null, attempt);
                }

                return new VerifyAttemptResult(
                    false,
                    RawWriteOutcomeKind.VerifyMismatch,
                    null,
                    bitDecoded,
                    readBackHex,
                    $"Verify mismatch on bit {bitIndex}: expected {(expectedBit ? "true" : "false")}, read back {(actualBit ? "true" : "false")} (word {readBackHex}).",
                    attempt);

            case RawWriteOperationKind.MaskRegister:
                var andMask = request.AndMask!.Value;
                var orMask = request.OrMask!.Value;
                var maskDecoded = new[] { DecodedModbusValue.FromHex($"0x{actualWords[0]:X4}", actualWords[0]) };
                if (RegisterWireCodec.VerifyMaskWriteReadBack(actualWords[0], andMask, orMask))
                {
                    return new VerifyAttemptResult(true, RawWriteOutcomeKind.Success, null, maskDecoded, readBackHex, null, attempt);
                }

                var cleared = (ushort)~andMask;
                var expectedMasked = (ushort)(orMask & cleared);
                var actualMasked = (ushort)(actualWords[0] & cleared);
                return new VerifyAttemptResult(
                    false,
                    RawWriteOutcomeKind.VerifyMismatch,
                    null,
                    maskDecoded,
                    readBackHex,
                    $"Verify mismatch for FC 0x16 ({RegisterWireCodec.FormatMaskWriteRawHex(andMask, orMask)}): expected (value & 0x{cleared:X4}) == 0x{expectedMasked:X4}, read back 0x{actualMasked:X4} (word {readBackHex}).",
                    attempt);

            default:
                throw new InvalidOperationException($"Unexpected operation kind {request.OperationKind}.");
        }
    }

    private static RawWriteOutcomeKind MapWriteFailureKind(ModbusOutcomeKind kind) => kind switch
    {
        ModbusOutcomeKind.PolicyError => RawWriteOutcomeKind.PolicyBlocked,
        ModbusOutcomeKind.ModbusException => RawWriteOutcomeKind.ModbusException,
        ModbusOutcomeKind.Timeout => RawWriteOutcomeKind.Timeout,
        ModbusOutcomeKind.ProtocolError => RawWriteOutcomeKind.ProtocolError,
        _ => RawWriteOutcomeKind.TransportError,
    };

    private static string FormatFunctionCode(ModbusFunctionCode functionCode) =>
        $"0x{((byte)functionCode).ToString("X2", CultureInfo.InvariantCulture)}";

    private sealed record VerifyAttemptResult(
        bool Matched,
        RawWriteOutcomeKind OutcomeKind,
        ModbusExceptionCode? ExceptionCode,
        IReadOnlyList<DecodedModbusValue>? ReadBackValues,
        string? ReadBackRawHex,
        string? ErrorMessage,
        int Attempts);
}
