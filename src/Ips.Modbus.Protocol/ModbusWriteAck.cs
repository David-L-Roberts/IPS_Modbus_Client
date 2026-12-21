namespace Ips.Modbus.Protocol;

/// <summary>
/// Confirmation metadata returned by a successful Modbus write transaction.
/// </summary>
public sealed record ModbusWriteAck(
    ModbusFunctionCode FunctionCode,
    ushort StartAddress,
    ushort Quantity);
