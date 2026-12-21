namespace Ips.Modbus.Client.Core;

/// <summary>
/// Per-Tag TimescaleDB history recording mode from a Tag Mapping CSV (spec §2.1, §4.2, §4.6).
/// </summary>
public enum HistoryMode
{
    OnChange,
    EveryPoll,
    None,
}
