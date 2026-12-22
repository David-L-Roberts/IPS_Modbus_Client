using Ips.Modbus.Protocol;

namespace Ips.Modbus.TestSupport;

/// <summary>
/// Routes <see cref="ITcpStreamConnector.ConnectAsync"/> calls by normalized <c>(host, port)</c>
/// to registered in-memory <see cref="ITcpStreamConnector"/> instances.
/// </summary>
public sealed class RoutingTcpStreamConnector : ITcpStreamConnector
{
    private readonly Dictionary<(string Host, int Port), ITcpStreamConnector> _routes = [];
    private readonly ITcpStreamConnector? _defaultConnector;

    public RoutingTcpStreamConnector(ITcpStreamConnector? defaultConnector = null)
    {
        _defaultConnector = defaultConnector;
    }

    public void Register(string host, int port, ITcpStreamConnector connector)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentNullException.ThrowIfNull(connector);
        _routes[(NormalizeHost(host), port)] = connector;
    }

    public Task<ITcpConnection> ConnectAsync(TcpConnectionOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var key = (NormalizeHost(options.Host), options.Port);
        if (_routes.TryGetValue(key, out var target))
        {
            return target.ConnectAsync(options, cancellationToken);
        }

        if (_defaultConnector is not null)
        {
            return _defaultConnector.ConnectAsync(options, cancellationToken);
        }

        throw new InvalidOperationException($"No connector registered for endpoint '{options.Host}:{options.Port}'.");
    }

    private static string NormalizeHost(string host) => host.Trim().ToLowerInvariant();
}
