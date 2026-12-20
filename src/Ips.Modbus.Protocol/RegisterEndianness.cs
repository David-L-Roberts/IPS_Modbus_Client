namespace Ips.Modbus.Protocol;

/// <summary>
/// Word and byte ordering for multi-byte Modbus register values.
/// </summary>
public enum RegisterEndianness
{
    Abcd,
    Cdab,
    Badc,
    Dcba,
}
