using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ips.Modbus.Client.Core.Polling;

/// <summary>
/// Concurrent multi-Target-Server Session collector owning dedicated or <c>share_connection: true</c>
/// <see cref="ManagedModbusConnection"/>s and independent <see cref="TargetPoller"/> loops (spec §5.4–§5.5).
/// </summary>
public sealed class SessionRunner : IAsyncDisposable
{
    private readonly SessionManifest _manifest;
    private readonly bool _globalReadOnly;
    private readonly List<ManagedModbusConnection> _connections = [];
    private readonly Dictionary<string, ManagedModbusConnection> _connectionByTarget = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TargetServerConfig> _serverByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(TargetServerConfig Server, TargetPoller Poller)> _pollers = [];
    private bool _disposed;

    public SessionRunner(
        SessionManifest manifest,
        string sessionId,
        ITcpStreamConnector connector,
        TimeProvider timeProvider,
        IModbusDiagnosticsSink diagnosticsSink,
        IpsTelemetry? telemetry = null,
        ILogger? logger = null,
        bool globalReadOnly = false)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(diagnosticsSink);

        _manifest = manifest;
        _globalReadOnly = globalReadOnly;
        SessionId = sessionId;
        SessionName = manifest.SessionName;

        var log = logger ?? NullLogger.Instance;
        var sharedByEndpoint = new Dictionary<ConnectionEndpointKey, ManagedModbusConnection>();

        foreach (var server in manifest.EnabledTargetServers)
        {
            ManagedModbusConnection CreateConnection()
            {
                var created = new ManagedModbusConnection(
                    server.ToTcpConnectionOptions(),
                    TimeSpan.FromMilliseconds(server.ReconnectDelayMs),
                    connector,
                    timeProvider,
                    diagnosticsSink,
                    telemetry,
                    log);
                _connections.Add(created);
                return created;
            }

            ManagedModbusConnection connection;
            if (server.ShareConnection)
            {
                var key = server.GetConnectionEndpointKey();
                if (!sharedByEndpoint.TryGetValue(key, out connection!))
                {
                    connection = CreateConnection();
                    sharedByEndpoint[key] = connection;
                }
            }
            else
            {
                connection = CreateConnection();
            }

            _connectionByTarget[server.Name] = connection;
            _serverByName[server.Name] = server;

            var pollTags = server.Tags
                .Select(static t => PollTagSpec.FromTagDefinition(t.Definition, t.TagName))
                .ToList();

            var pollerOptions = new TargetPollerOptions(
                server.ToTcpConnectionOptions(),
                server.UnitId,
                TimeSpan.FromMilliseconds(server.PollPeriodMs),
                TimeSpan.FromMilliseconds(server.PollTimeoutMs),
                server.PollRetries,
                TimeSpan.FromMilliseconds(server.ReconnectDelayMs),
                new CoalescingOptions(
                    server.CoalesceMaxGap,
                    server.MaxRegistersPerRead,
                    server.MaxCoilsPerRead),
                OnChangeOnly: false,
                MaxCycles: null,
                Duration: null,
                SessionId: sessionId,
                SessionName: manifest.SessionName,
                TargetName: server.Name,
                ProbeInitialConnect: true);

            var poller = new TargetPoller(pollTags, pollerOptions, connection, telemetry, log);
            _pollers.Add((server, poller));
        }

        telemetry?.SetConnectionsOnlineObserver(() => OnlineConnectionCount);
    }

    public string SessionId { get; }

    public string SessionName { get; }

    public SessionManifest Manifest => _manifest;

    public IReadOnlyList<ManagedModbusConnection> Connections => _connections;

    public int OnlineConnectionCount => _connections.Count(static c => c.IsOnline);

    public ManagedModbusConnection GetConnection(string targetServerName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetServerName);
        if (_connectionByTarget.TryGetValue(targetServerName.Trim(), out var connection))
        {
            return connection;
        }

        throw new KeyNotFoundException($"Enabled Target Server '{targetServerName}' was not found in Session '{SessionName}'.");
    }

    public bool IsTargetReadOnly(string targetServerName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetServerName);
        if (_serverByName.TryGetValue(targetServerName.Trim(), out var server))
        {
            return _globalReadOnly || server.ReadOnly;
        }

        throw new KeyNotFoundException($"Enabled Target Server '{targetServerName}' was not found in Session '{SessionName}'.");
    }

    public async Task<SessionRunSummary> RunAsync(
        Func<SessionPollEvent, Task> onCycle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onCycle);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var activePollers = _pollers.Where(static p => p.Poller.Plan.AllMonitoredTags.Count > 0).ToList();
        if (activePollers.Count == 0)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }

            return new SessionRunSummary(SessionId, SessionName, 0, 0, 0);
        }

        long totalCycles = 0;
        long totalSamples = 0;

        var tasks = activePollers.Select(entry => Task.Run(async () =>
        {
            try
            {
                await entry.Poller.RunAsync(
                    async cycle =>
                    {
                        Interlocked.Increment(ref totalCycles);
                        Interlocked.Add(ref totalSamples, cycle.Samples.Count);
                        await onCycle(new SessionPollEvent(entry.Server.Name, cycle)).ConfigureAwait(false);
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }, CancellationToken.None)).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);
        var totalOverruns = activePollers.Sum(static entry => entry.Poller.OverrunCount);
        return new SessionRunSummary(SessionId, SessionName, totalCycles, totalSamples, totalOverruns);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var (_, poller) in _pollers)
        {
            await poller.DisposeAsync().ConfigureAwait(false);
        }

        foreach (var connection in _connections)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}
