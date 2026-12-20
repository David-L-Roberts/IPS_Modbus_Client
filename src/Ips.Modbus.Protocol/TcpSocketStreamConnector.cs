using System.Net;
using System.Net.Sockets;

namespace Ips.Modbus.Protocol;

/// <summary>
/// Production <see cref="ITcpStreamConnector"/> supporting all four <c>client_ip</c>/<c>client_port</c>
/// binding combinations, <c>NoDelay</c>, pinned-port <c>SO_REUSEADDR</c>, RST-on-fault linger hygiene,
/// IPv4-first DNS resolution, address-family filtering, and a shared <see cref="TimeProvider"/> connect budget.
/// </summary>
public sealed class TcpSocketStreamConnector : ITcpStreamConnector
{
    private readonly IDnsResolver _dnsResolver;
    private readonly ITcpSocketFactory _socketFactory;
    private readonly TimeProvider _timeProvider;

    public TcpSocketStreamConnector(
        IDnsResolver? dnsResolver = null,
        ITcpSocketFactory? socketFactory = null,
        TimeProvider? timeProvider = null)
    {
        _dnsResolver = dnsResolver ?? SystemDnsResolver.Instance;
        _socketFactory = socketFactory ?? SystemTcpSocketFactory.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<ITcpConnection> ConnectAsync(
        TcpConnectionOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Host))
        {
            throw new ArgumentException("Target host cannot be empty.", nameof(options));
        }

        var connectTimeout = options.EffectiveConnectTimeout;
        if (connectTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), connectTimeout, "Connect timeout must be positive.");
        }

        using var timeoutCts = new CancellationTokenSource(connectTimeout, _timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var ct = linkedCts.Token;

        try
        {
            var candidates = await ResolveCandidateAddressesAsync(options.Host, options.ClientIp, ct).ConfigureAwait(false);
            Exception? lastError = null;
            var isPinnedPort = options.ClientPort is not null;

            foreach (var remoteAddress in candidates)
            {
                ct.ThrowIfCancellationRequested();
                var socket = _socketFactory.CreateTcpSocket(remoteAddress.AddressFamily);
                var ownershipTransferred = false;
                try
                {
                    socket.NoDelay = true;
                    if (isPinnedPort)
                    {
                        socket.ReuseAddress = true;
                    }

                    var localEndpoint = BuildLocalEndpoint(options.ClientIp, options.ClientPort, remoteAddress.AddressFamily);
                    if (localEndpoint is not null)
                    {
                        socket.Bind(localEndpoint);
                    }

                    var remoteEndpoint = new IPEndPoint(remoteAddress, options.Port);
                    await socket.ConnectAsync(remoteEndpoint, ct).ConfigureAwait(false);

                    var stream = socket.CreateNetworkStream(ownsSocket: true);
                    ownershipTransferred = true;
                    return new TcpSocketConnection(socket, stream, isPinnedPort);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (SocketException ex)
                {
                    lastError = ex;
                }
                finally
                {
                    if (!ownershipTransferred)
                    {
                        socket.Dispose();
                    }
                }
            }

            throw lastError ?? new SocketException((int)SocketError.HostNotFound);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out connecting to {options.TargetDisplay} after {connectTimeout.TotalMilliseconds:F0} ms.");
        }
    }

    private async Task<IPAddress[]> ResolveCandidateAddressesAsync(
        string host,
        IPAddress? clientIp,
        CancellationToken cancellationToken)
    {
        var hostText = host.Trim();
        if (hostText.StartsWith('[') && hostText.EndsWith(']'))
        {
            hostText = hostText[1..^1];
        }

        IPAddress[] resolved;
        if (IPAddress.TryParse(hostText, out var literalAddress))
        {
            resolved = [literalAddress];
        }
        else
        {
            resolved = await _dnsResolver.GetHostAddressesAsync(hostText, cancellationToken).ConfigureAwait(false);
            if (resolved.Length == 0)
            {
                throw new InvalidOperationException($"DNS resolution returned no addresses for host '{host}'.");
            }
        }

        if (clientIp is not null)
        {
            var filtered = resolved.Where(a => a.AddressFamily == clientIp.AddressFamily).ToArray();
            if (filtered.Length == 0)
            {
                throw new InvalidOperationException(
                    $"No resolved addresses for '{host}' match local client_ip '{clientIp}' address family ({clientIp.AddressFamily}).");
            }

            return filtered;
        }

        // Prefer IPv4 first sequentially within the shared connect timeout budget.
        return resolved
            .OrderBy(static a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .ToArray();
    }

    private static IPEndPoint? BuildLocalEndpoint(IPAddress? clientIp, int? clientPort, AddressFamily remoteFamily)
    {
        if (clientIp is null && clientPort is null)
        {
            return null;
        }

        if (clientIp is not null)
        {
            return new IPEndPoint(clientIp, clientPort ?? 0);
        }

        var wildcard = remoteFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
        return new IPEndPoint(wildcard, clientPort!.Value);
    }
}
