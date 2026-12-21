namespace Ips.Modbus.Protocol;

/// <summary>
/// Policy options enforced inside <see cref="ModbusClient"/>.
/// </summary>
public sealed record ModbusClientOptions(
    bool ReadOnly = false,
    bool ForceMultipleWrites = false);
