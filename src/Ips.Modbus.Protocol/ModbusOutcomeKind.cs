namespace Ips.Modbus.Protocol;

/// <summary>
/// Discriminator for Modbus transaction outcomes.
/// </summary>
public enum ModbusOutcomeKind
{
    Success,
    ModbusException,
    Timeout,
    TransportError,
    ProtocolError,
    PolicyError,
}
