using System.Net;

namespace Ips.Modbus.Protocol;

/// <summary>
/// Boundary adapter for DNS hostname resolution.
/// </summary>
public interface IDnsResolver
{
    Task<IPAddress[]> GetHostAddressesAsync(string hostNameOrAddress, CancellationToken cancellationToken);
}

/// <summary>
/// Default system DNS resolver using <see cref="Dns.GetHostAddressesAsync(string, CancellationToken)"/>.
/// </summary>
public sealed class SystemDnsResolver : IDnsResolver
{
    public static SystemDnsResolver Instance { get; } = new();

    private SystemDnsResolver()
    {
    }

    public Task<IPAddress[]> GetHostAddressesAsync(string hostNameOrAddress, CancellationToken cancellationToken) =>
        Dns.GetHostAddressesAsync(hostNameOrAddress, cancellationToken);
}
