namespace Ips.Modbus.Protocol;

/// <summary>
/// Typed Modbus client built over <see cref="IModbusTransport"/> and <see cref="ModbusPduCodec"/>.
/// </summary>
public sealed class ModbusClient : IModbusClient
{
    private readonly IModbusTransport _transport;

    public ModbusClient(IModbusTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
    }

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

    public ValueTask DisposeAsync() => _transport.DisposeAsync();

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
