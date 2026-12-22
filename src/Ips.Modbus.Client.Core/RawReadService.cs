using Ips.Modbus.Client.Core.Polling;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core;

/// <summary>
/// Executes a one-shot raw Modbus read request using <see cref="IModbusClient"/> and decodes all elements.
/// </summary>
public static class RawReadService
{
    public static async Task<RawReadResult> ExecuteAsync(
        RawReadRequest request,
        ITcpStreamConnector connector,
        TimeProvider timeProvider,
        IModbusDiagnosticsSink diagnosticsSink,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(diagnosticsSink);

        await using var transport = new ModbusTcpTransport(connector, request.ConnectionOptions, timeProvider, diagnosticsSink);
        await using var client = new ModbusClient(transport);

        return await ExecuteOnClientAsync(request, client, sessionId: null, targetName: null, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<RawReadResult> ExecuteOnConnectionAsync(
        RawReadRequest request,
        ManagedModbusConnection connection,
        string? sessionId = null,
        string? targetName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(connection);

        try
        {
            return await connection.ExecuteHighPriorityAsync(
                (rawTransport, ct) =>
                {
                    // Do NOT dispose client: connection owns rawTransport.
                    var client = new ModbusClient(rawTransport, timeProvider: connection.TimeProvider);
                    return ExecuteOnClientAsync(request, client, sessionId, targetName, ct);
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (ModbusConnectionOfflineException ex)
        {
            var now = connection.TimeProvider.GetUtcNow();
            var offlineDiag = new ModbusTransactionDiagnostics(
                request.ConnectionOptions.TargetDisplay,
                TransactionId: 0,
                request.UnitId,
                request.StartAddress.ReadFunctionCode,
                ReadOnlyMemory<byte>.Empty,
                ReadOnlyMemory<byte>.Empty,
                TimeSpan.Zero,
                now,
                now,
                ModbusOutcomeKind.TransportError,
                ErrorMessage: ex.Message);
            return new RawReadResult(ModbusOutcomeKind.TransportError, offlineDiag, [], ex.Message);
        }
    }

    private static async Task<RawReadResult> ExecuteOnClientAsync(
        RawReadRequest request,
        ModbusClient client,
        string? sessionId,
        string? targetName,
        CancellationToken cancellationToken)
    {
        var effectiveTarget = targetName ?? request.ConnectionOptions.TargetDisplay;
        var fc = request.StartAddress.ReadFunctionCode;
        if (fc is ModbusFunctionCode.ReadCoils or ModbusFunctionCode.ReadDiscreteInputs)
        {
            var bitsOutcome = fc == ModbusFunctionCode.ReadCoils
                ? await client.ReadCoilsAsync(request.UnitId, request.StartAddress.Offset, request.Quantity, request.Timeout, cancellationToken).ConfigureAwait(false)
                : await client.ReadDiscreteInputsAsync(request.UnitId, request.StartAddress.Offset, request.Quantity, request.Timeout, cancellationToken).ConfigureAwait(false);

            if (!bitsOutcome.IsSuccess)
            {
                return new RawReadResult(bitsOutcome.Kind, bitsOutcome.Diagnostics, [], bitsOutcome.ErrorMessage);
            }

            var bits = bitsOutcome.Value!;
            var items = new ReadSampleItem[bits.Length];
            for (var i = 0; i < bits.Length; i++)
            {
                var itemAddress = new ModbusAddress(request.StartAddress.Area, (ushort)(request.StartAddress.Offset + i));
                items[i] = new ReadSampleItem(
                    bitsOutcome.Diagnostics.RxTimestamp,
                    sessionId,
                    effectiveTarget,
                    request.UnitId,
                    request.Tag,
                    itemAddress.ToString(),
                    ToCanonicalDataTypeToken(request.DataType),
                    RegisterWireCodec.FormatCoilRawHex(bits[i]),
                    ModbusValueDecoder.DecodeBit(bits[i]),
                    request.Units,
                    SampleQuality.Good,
                    QualityDetail: null);
            }

            return new RawReadResult(ModbusOutcomeKind.Success, bitsOutcome.Diagnostics, items, ErrorMessage: null);
        }

        var regsOutcome = fc == ModbusFunctionCode.ReadHoldingRegisters
            ? await client.ReadHoldingRegistersAsync(request.UnitId, request.StartAddress.Offset, request.Quantity, request.Timeout, cancellationToken).ConfigureAwait(false)
            : await client.ReadInputRegistersAsync(request.UnitId, request.StartAddress.Offset, request.Quantity, request.Timeout, cancellationToken).ConfigureAwait(false);

        if (!regsOutcome.IsSuccess)
        {
            return new RawReadResult(regsOutcome.Kind, regsOutcome.Diagnostics, [], regsOutcome.ErrorMessage);
        }

        var regItems = DecodeRegisterItems(request, regsOutcome.Value!, regsOutcome.Diagnostics.RxTimestamp, sessionId, effectiveTarget);
        return new RawReadResult(ModbusOutcomeKind.Success, regsOutcome.Diagnostics, regItems, ErrorMessage: null);
    }

    private static ReadSampleItem[] DecodeRegisterItems(
        RawReadRequest request,
        ushort[] registers,
        DateTimeOffset timestamp,
        string? sessionId,
        string effectiveTarget)
    {
        var width = RegisterWireCodec.GetRegisterWidth(request.DataType);
        var elementCount = registers.Length / width;
        var regItems = new ReadSampleItem[elementCount];

        for (var i = 0; i < elementCount; i++)
        {
            var slice = registers.AsSpan(i * width, width);
            var itemAddress = new ModbusAddress(
                request.StartAddress.Area,
                (ushort)(request.StartAddress.Offset + (i * width)),
                request.StartAddress.BitIndex);
            var decoded = ModbusValueDecoder.DecodeRegisters(
                slice,
                request.DataType,
                request.Endianness,
                request.Scale,
                request.StartAddress.BitIndex);

            regItems[i] = new ReadSampleItem(
                timestamp,
                sessionId,
                effectiveTarget,
                request.UnitId,
                request.Tag,
                itemAddress.ToString(),
                ToCanonicalDataTypeToken(request.DataType),
                RegisterWireCodec.FormatRawHex(slice),
                decoded,
                request.Units,
                SampleQuality.Good,
                QualityDetail: null);
        }

        return regItems;
    }

    public static string ToCanonicalDataTypeToken(TagDataType dataType) => dataType switch
    {
        TagDataType.Bool => "BOOL",
        TagDataType.Int16 => "INT16",
        TagDataType.UInt16 => "UINT16",
        TagDataType.Int32 => "INT32",
        TagDataType.UInt32 => "UINT32",
        TagDataType.Int64 => "INT64",
        TagDataType.UInt64 => "UINT64",
        TagDataType.Float32 => "FLOAT32",
        TagDataType.Float64 => "FLOAT64",
        TagDataType.Hex16 => "HEX16",
        TagDataType.Hex32 => "HEX32",
        _ => throw new ArgumentOutOfRangeException(nameof(dataType), dataType, "Unsupported data type."),
    };
}
