namespace Ips.Modbus.Protocol;

/// <summary>
/// Typed Modbus client built over <see cref="IModbusTransport"/> and <see cref="ModbusPduCodec"/>,
/// enforcing <see cref="ModbusClientOptions.ForceMultipleWrites"/> on logical single writes and
/// an unbypassable pre-wire read-only guard across all five write function codes.
/// </summary>
public sealed class ModbusClient : IModbusClient
{
    private readonly IModbusTransport _transport;
    private readonly ModbusClientOptions _options;
    private readonly TimeProvider _timeProvider;

    public ModbusClient(
        IModbusTransport transport,
        ModbusClientOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
        _options = options ?? new ModbusClientOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool IsReadOnly => _options.ReadOnly;

    public bool ForceMultipleWrites => _options.ForceMultipleWrites;

    public Task<ModbusTransactionOutcome<bool[]>> ReadCoilsAsync(
        byte unitId,
        ushort startAddress,
        ushort quantity,
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        ReadBitsAsync(ModbusFunctionCode.ReadCoils, unitId, startAddress, quantity, timeout, cancellationToken);

    public Task<ModbusTransactionOutcome<bool[]>> ReadDiscreteInputsAsync(
        byte unitId,
        ushort startAddress,
        ushort quantity,
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        ReadBitsAsync(ModbusFunctionCode.ReadDiscreteInputs, unitId, startAddress, quantity, timeout, cancellationToken);

    public Task<ModbusTransactionOutcome<ushort[]>> ReadHoldingRegistersAsync(
        byte unitId,
        ushort startAddress,
        ushort quantity,
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        ReadRegistersAsync(ModbusFunctionCode.ReadHoldingRegisters, unitId, startAddress, quantity, timeout, cancellationToken);

    public Task<ModbusTransactionOutcome<ushort[]>> ReadInputRegistersAsync(
        byte unitId,
        ushort startAddress,
        ushort quantity,
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        ReadRegistersAsync(ModbusFunctionCode.ReadInputRegisters, unitId, startAddress, quantity, timeout, cancellationToken);

    public Task<ModbusTransactionOutcome<ModbusWriteAck>> WriteSingleCoilAsync(
        byte unitId,
        ushort address,
        bool value,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (IsReadOnly)
        {
            return Task.FromResult(CreateReadOnlyBlockedOutcome(unitId, ModbusFunctionCode.WriteSingleCoil));
        }

        var requestPdu = ModbusPduCodec.EncodeWriteSingleCoilRequest(address, value);
        return ExecuteWriteAsync(
            unitId,
            requestPdu,
            new ModbusWriteAck(ModbusFunctionCode.WriteSingleCoil, address, 1),
            timeout,
            cancellationToken);
    }

    public Task<ModbusTransactionOutcome<ModbusWriteAck>> WriteSingleRegisterAsync(
        byte unitId,
        ushort address,
        ushort value,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (IsReadOnly)
        {
            return Task.FromResult(CreateReadOnlyBlockedOutcome(unitId, ModbusFunctionCode.WriteSingleRegister));
        }

        var requestPdu = ModbusPduCodec.EncodeWriteSingleRegisterRequest(address, value);
        return ExecuteWriteAsync(
            unitId,
            requestPdu,
            new ModbusWriteAck(ModbusFunctionCode.WriteSingleRegister, address, 1),
            timeout,
            cancellationToken);
    }

    public Task<ModbusTransactionOutcome<ModbusWriteAck>> WriteMultipleCoilsAsync(
        byte unitId,
        ushort startAddress,
        ReadOnlyMemory<bool> values,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (IsReadOnly)
        {
            return Task.FromResult(CreateReadOnlyBlockedOutcome(unitId, ModbusFunctionCode.WriteMultipleCoils));
        }

        var requestPdu = ModbusPduCodec.EncodeWriteMultipleCoilsRequest(startAddress, values.Span);
        var quantity = (ushort)values.Length;
        return ExecuteWriteAsync(
            unitId,
            requestPdu,
            new ModbusWriteAck(ModbusFunctionCode.WriteMultipleCoils, startAddress, quantity),
            timeout,
            cancellationToken);
    }

    public Task<ModbusTransactionOutcome<ModbusWriteAck>> WriteMultipleRegistersAsync(
        byte unitId,
        ushort startAddress,
        ReadOnlyMemory<ushort> values,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (IsReadOnly)
        {
            return Task.FromResult(CreateReadOnlyBlockedOutcome(unitId, ModbusFunctionCode.WriteMultipleRegisters));
        }

        var requestPdu = ModbusPduCodec.EncodeWriteMultipleRegistersRequest(startAddress, values.Span);
        var quantity = (ushort)values.Length;
        return ExecuteWriteAsync(
            unitId,
            requestPdu,
            new ModbusWriteAck(ModbusFunctionCode.WriteMultipleRegisters, startAddress, quantity),
            timeout,
            cancellationToken);
    }

    public Task<ModbusTransactionOutcome<ModbusWriteAck>> MaskWriteRegisterAsync(
        byte unitId,
        ushort referenceAddress,
        ushort andMask,
        ushort orMask,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (IsReadOnly)
        {
            return Task.FromResult(CreateReadOnlyBlockedOutcome(unitId, ModbusFunctionCode.MaskWriteRegister));
        }

        var requestPdu = ModbusPduCodec.EncodeMaskWriteRegisterRequest(referenceAddress, andMask, orMask);
        return ExecuteWriteAsync(
            unitId,
            requestPdu,
            new ModbusWriteAck(ModbusFunctionCode.MaskWriteRegister, referenceAddress, 1),
            timeout,
            cancellationToken);
    }

    public Task<ModbusTransactionOutcome<ModbusWriteAck>> WriteCoilAsync(
        byte unitId,
        ushort address,
        bool value,
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        ForceMultipleWrites
            ? WriteMultipleCoilsAsync(unitId, address, new[] { value }, timeout, cancellationToken)
            : WriteSingleCoilAsync(unitId, address, value, timeout, cancellationToken);

    public Task<ModbusTransactionOutcome<ModbusWriteAck>> WriteRegisterAsync(
        byte unitId,
        ushort address,
        ushort value,
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        ForceMultipleWrites
            ? WriteMultipleRegistersAsync(unitId, address, new[] { value }, timeout, cancellationToken)
            : WriteSingleRegisterAsync(unitId, address, value, timeout, cancellationToken);

    public ValueTask DisposeAsync() => _transport.DisposeAsync();

    private ModbusTransactionOutcome<ModbusWriteAck> CreateReadOnlyBlockedOutcome(
        byte unitId,
        ModbusFunctionCode functionCode)
    {
        var now = _timeProvider.GetUtcNow();
        var message = $"Write blocked by read-only policy for FC 0x{(byte)functionCode:X2}.";
        var diagnostics = new ModbusTransactionDiagnostics(
            string.Empty,
            TransactionId: 0,
            unitId,
            functionCode,
            ReadOnlyMemory<byte>.Empty,
            ReadOnlyMemory<byte>.Empty,
            TimeSpan.Zero,
            now,
            now,
            ModbusOutcomeKind.PolicyError,
            ErrorMessage: message);

        return ModbusTransactionOutcome.PolicyError<ModbusWriteAck>(diagnostics, message);
    }

    private async Task<ModbusTransactionOutcome<ModbusWriteAck>> ExecuteWriteAsync(
        byte unitId,
        byte[] requestPdu,
        ModbusWriteAck ack,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var transportOutcome = await _transport.TransactAsync(unitId, requestPdu, timeout, cancellationToken).ConfigureAwait(false);
        if (!transportOutcome.IsSuccess)
        {
            return ModbusTransactionOutcome.FromFailure<ModbusWriteAck>(transportOutcome);
        }

        var validation = ModbusPduCodec.ValidateResponsePdu(requestPdu, transportOutcome.ResponsePdu.Span);
        return validation.Kind switch
        {
            ModbusOutcomeKind.Success => ModbusTransactionOutcome.Success(ack, transportOutcome.Diagnostics),
            ModbusOutcomeKind.ModbusException => ModbusTransactionOutcome.ModbusException<ModbusWriteAck>(validation.ExceptionCode!.Value, transportOutcome.Diagnostics, validation.ErrorMessage),
            _ => ModbusTransactionOutcome.ProtocolError<ModbusWriteAck>(transportOutcome.Diagnostics, validation.ErrorMessage!),
        };
    }

    private async Task<ModbusTransactionOutcome<bool[]>> ReadBitsAsync(
        ModbusFunctionCode functionCode,
        byte unitId,
        ushort startAddress,
        ushort quantity,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var requestPdu = ModbusPduCodec.EncodeReadRequest(functionCode, startAddress, quantity);
        var transportOutcome = await _transport.TransactAsync(unitId, requestPdu, timeout, cancellationToken).ConfigureAwait(false);
        if (!transportOutcome.IsSuccess)
        {
            return ModbusTransactionOutcome.FromFailure<bool[]>(transportOutcome);
        }

        var decoded = ModbusPduCodec.DecodeReadBitsResponse(functionCode, quantity, transportOutcome.ResponsePdu.Span);
        return decoded.Kind switch
        {
            ModbusOutcomeKind.Success => ModbusTransactionOutcome.Success(decoded.Value!, transportOutcome.Diagnostics),
            ModbusOutcomeKind.ModbusException => ModbusTransactionOutcome.ModbusException<bool[]>(decoded.ExceptionCode!.Value, transportOutcome.Diagnostics, decoded.ErrorMessage),
            _ => ModbusTransactionOutcome.ProtocolError<bool[]>(transportOutcome.Diagnostics, decoded.ErrorMessage!),
        };
    }

    private async Task<ModbusTransactionOutcome<ushort[]>> ReadRegistersAsync(
        ModbusFunctionCode functionCode,
        byte unitId,
        ushort startAddress,
        ushort quantity,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var requestPdu = ModbusPduCodec.EncodeReadRequest(functionCode, startAddress, quantity);
        var transportOutcome = await _transport.TransactAsync(unitId, requestPdu, timeout, cancellationToken).ConfigureAwait(false);
        if (!transportOutcome.IsSuccess)
        {
            return ModbusTransactionOutcome.FromFailure<ushort[]>(transportOutcome);
        }

        var decoded = ModbusPduCodec.DecodeReadRegistersResponse(functionCode, quantity, transportOutcome.ResponsePdu.Span);
        return decoded.Kind switch
        {
            ModbusOutcomeKind.Success => ModbusTransactionOutcome.Success(decoded.Value!, transportOutcome.Diagnostics),
            ModbusOutcomeKind.ModbusException => ModbusTransactionOutcome.ModbusException<ushort[]>(decoded.ExceptionCode!.Value, transportOutcome.Diagnostics, decoded.ErrorMessage),
            _ => ModbusTransactionOutcome.ProtocolError<ushort[]>(transportOutcome.Diagnostics, decoded.ErrorMessage!),
        };
    }
}
