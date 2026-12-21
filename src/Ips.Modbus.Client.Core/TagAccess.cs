namespace Ips.Modbus.Client.Core;

/// <summary>
/// Tag read/write access permissions from a Tag Mapping CSV (spec §2.1, §4.2).
/// </summary>
public enum TagAccess
{
    Ro,
    Rw,
    Wo,
}
