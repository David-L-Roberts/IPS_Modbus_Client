using System.Net;

namespace Ips.Modbus.Protocol;

/// <summary>
/// Options controlling how a Modbus TCP <c>Connection</c> is established and paced.
/// </summary>
public sealed record TcpConnectionOptions(
    string Host,
    int Port = 502,
    IPAddress? ClientIp = null,
    int? ClientPort = null,
    TimeSpan? ConnectTimeout = null,
    TimeSpan? InterFrameDelay = null)
{
    public TimeSpan EffectiveConnectTimeout => ConnectTimeout ?? TimeSpan.FromMilliseconds(3000);
    public TimeSpan EffectiveInterFrameDelay => InterFrameDelay ?? TimeSpan.Zero;

    public string TargetDisplay =>
        Host.Contains(':', StringComparison.Ordinal) && !Host.StartsWith('[')
            ? $"[{Host}]:{Port}"
            : $"{Host}:{Port}";
}
