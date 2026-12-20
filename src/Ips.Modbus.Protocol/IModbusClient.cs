namespace Ips.Modbus.Protocol;

/// <summary>
/// Typed application-facing Modbus client seam returning discriminated transaction outcomes.
/// </summary>
public interface IModbusClient : IAsyncDisposable
{
    Task<ModbusTransactionOutcome<bool[]>> ReadCoilsAsync(
        byte unitId,
        ushort startAddress,
        ushort quantity,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    Task<ModbusTransactionOutcome<bool[]>> ReadDiscreteInputsAsync(
        byte unitId,
        ushort startAddress,
        ushort quantity,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    Task<ModbusTransactionOutcome<ushort[]>> ReadHoldingRegistersAsync(
        byte unitId,
        ushort startAddress,
        ushort quantity,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    Task<ModbusTransactionOutcome<ushort[]>> ReadInputRegistersAsync(
        byte unitId,
        ushort startAddress,
        ushort quantity,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}
