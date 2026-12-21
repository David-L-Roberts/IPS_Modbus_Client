namespace Ips.Modbus.Protocol;

/// <summary>
/// Typed application-facing Modbus client seam returning discriminated transaction outcomes.
/// </summary>
public interface IModbusClient : IAsyncDisposable
{
    bool IsReadOnly { get; }

    bool ForceMultipleWrites { get; }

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

    Task<ModbusTransactionOutcome<ModbusWriteAck>> WriteSingleCoilAsync(
        byte unitId,
        ushort address,
        bool value,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    Task<ModbusTransactionOutcome<ModbusWriteAck>> WriteSingleRegisterAsync(
        byte unitId,
        ushort address,
        ushort value,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    Task<ModbusTransactionOutcome<ModbusWriteAck>> WriteMultipleCoilsAsync(
        byte unitId,
        ushort startAddress,
        ReadOnlyMemory<bool> values,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    Task<ModbusTransactionOutcome<ModbusWriteAck>> WriteMultipleRegistersAsync(
        byte unitId,
        ushort startAddress,
        ReadOnlyMemory<ushort> values,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    Task<ModbusTransactionOutcome<ModbusWriteAck>> MaskWriteRegisterAsync(
        byte unitId,
        ushort referenceAddress,
        ushort andMask,
        ushort orMask,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Policy-aware single-coil write: uses FC <c>0x0F</c> when <see cref="ForceMultipleWrites"/> is enabled,
    /// otherwise FC <c>0x05</c>.
    /// </summary>
    Task<ModbusTransactionOutcome<ModbusWriteAck>> WriteCoilAsync(
        byte unitId,
        ushort address,
        bool value,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Policy-aware single-register write: uses FC <c>0x10</c> when <see cref="ForceMultipleWrites"/> is enabled,
    /// otherwise FC <c>0x06</c>.
    /// </summary>
    Task<ModbusTransactionOutcome<ModbusWriteAck>> WriteRegisterAsync(
        byte unitId,
        ushort address,
        ushort value,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}
