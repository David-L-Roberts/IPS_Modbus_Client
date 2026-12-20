namespace Ips.Modbus.Protocol;

/// <summary>
/// Modbus register or bit memory area.
/// </summary>
public enum ModbusArea
{
    Coil,
    DiscreteInput,
    HoldingRegister,
    InputRegister,
}
