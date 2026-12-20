namespace Ips.Modbus.Client.Core.Observability;

/// <summary>
/// Thread-safe runtime switch for <c>--hex-dump</c> wire tracing, enabling dynamic <c>hex [on|off]</c>
/// toggling without restarting the host (spec §10.3–§10.4).
/// </summary>
public sealed class HexDumpSwitch(bool initialEnabled = false)
{
    private int _enabled = initialEnabled ? 1 : 0;

    public bool IsEnabled => Volatile.Read(ref _enabled) != 0;

    public void SetEnabled(bool enabled) => Volatile.Write(ref _enabled, enabled ? 1 : 0);
}
