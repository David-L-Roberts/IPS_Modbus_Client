namespace Ips.Modbus.Client.Core;

/// <summary>
/// Supported protocol kinds (only <see cref="ModbusTcp"/> is implemented in v1).
/// </summary>
public enum ProtocolKind
{
    ModbusTcp,
    ModbusRtu,
    ModbusUdp,
}
