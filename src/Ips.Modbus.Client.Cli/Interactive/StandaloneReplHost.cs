using System.Globalization;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Polling;
using Ips.Modbus.Protocol;
using Microsoft.Extensions.Logging;

namespace Ips.Modbus.Client.Cli.Interactive;

/// <summary>
/// Standalone <c>repl</c> implementation of <see cref="IInteractiveHost"/> with no database Session
/// and no automatic background polling (spec §8.1, §8.3–§8.4).
/// </summary>
public sealed class StandaloneReplHost : IInteractiveHost
{
    private readonly ITcpStreamConnector _connector;
    private readonly TimeProvider _timeProvider;
    private readonly IModbusDiagnosticsSink _diagnosticsSink;
    private readonly IpsTelemetry _telemetry;
    private readonly ILogger _logger;
    private readonly SecretRedactor _redactor;
    private readonly bool _globalReadOnly;

    private readonly List<ManagedModbusConnection> _connections = [];
    private readonly List<TargetState> _targets = [];
    private readonly Dictionary<string, TargetState> _targetByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, InteractiveTagEntry> _tagByName = new(StringComparer.OrdinalIgnoreCase);
    private List<TagDefinition>? _detachedTags;
    private TargetState? _activeTarget;
    private bool _disposed;

    public StandaloneReplHost(
        ITcpStreamConnector connector,
        TimeProvider timeProvider,
        IModbusDiagnosticsSink diagnosticsSink,
        IpsTelemetry telemetry,
        ILogger logger,
        SecretRedactor redactor,
        bool globalReadOnly)
    {
        _connector = connector ?? throw new ArgumentNullException(nameof(connector));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _diagnosticsSink = diagnosticsSink ?? throw new ArgumentNullException(nameof(diagnosticsSink));
        _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
        _globalReadOnly = globalReadOnly;

        _telemetry.SetConnectionsOnlineObserver(() => _connections.Count(static c => c.IsOnline));
    }

    public bool AllowConnectionMutation => true;

    public bool AllowRawWrites => true;

    public bool AllowWatchIntervalOverride => true;

    public bool IsGlobalReadOnly => _globalReadOnly;

    public InteractiveTargetInfo? ActiveTarget => _activeTarget?.ToInfo();

    public string BuildPrompt()
    {
        var active = _activeTarget;
        var isReadOnly = _globalReadOnly || (active?.ReadOnly == true);
        var roSuffix = isReadOnly ? "[RO]" : string.Empty;

        if (active is null)
        {
            return $"ips{roSuffix}> ";
        }

        return $"ips[{active.PromptLabel}]{roSuffix}> ";
    }

    public async Task<(bool Succeeded, string? Error)> LoadManifestAsync(
        SessionManifest manifest,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        await DisconnectAsync().ConfigureAwait(false);

        var sharedByEndpoint = new Dictionary<ConnectionEndpointKey, ManagedModbusConnection>();
        foreach (var server in manifest.EnabledTargetServers)
        {
            ManagedModbusConnection connection;
            if (server.ShareConnection)
            {
                var key = server.GetConnectionEndpointKey();
                if (!sharedByEndpoint.TryGetValue(key, out connection!))
                {
                    connection = CreateConnection(server.ToTcpConnectionOptions(), TimeSpan.FromMilliseconds(server.ReconnectDelayMs));
                    sharedByEndpoint[key] = connection;
                }
            }
            else
            {
                connection = CreateConnection(server.ToTcpConnectionOptions(), TimeSpan.FromMilliseconds(server.ReconnectDelayMs));
            }

            var state = new TargetState(
                server.Name,
                server.Name,
                server.ToTcpConnectionOptions(),
                server.UnitId,
                server.ReadOnly,
                server.ForceMultipleWrites,
                TimeSpan.FromMilliseconds(server.PollTimeoutMs),
                server.PollRetries,
                TimeSpan.FromMilliseconds(server.ReconnectDelayMs),
                new CoalescingOptions(server.CoalesceMaxGap, server.MaxRegistersPerRead, server.MaxCoilsPerRead),
                connection);

            foreach (var resolvedTag in server.Tags)
            {
                var entry = new InteractiveTagEntry(
                    resolvedTag.TagName,
                    server.Name,
                    resolvedTag.Definition,
                    server.ReadOnly,
                    server.ForceMultipleWrites,
                    server.UnitId,
                    TimeSpan.FromMilliseconds(server.PollTimeoutMs),
                    server.ToTcpConnectionOptions());
                state.Tags.Add(entry);
            }

            RegisterTarget(state);
        }

        RebuildTagIndex();
        _activeTarget = _targets.Count > 0 ? _targets[0] : null;

        // Probe unique connections once (non-fatal if unreachable; keeps Offline state).
        List<string> errors = [];
        foreach (var conn in _connections)
        {
            var offline = await conn.EnsureInitialConnectAsync(cancellationToken).ConfigureAwait(false);
            if (offline is not null)
            {
                var safeReason = _redactor.Redact(offline.Reason);
                errors.Add($"{conn.TargetDisplay}: {safeReason}");
                foreach (var t in _targets.Where(x => ReferenceEquals(x.Connection, conn)))
                {
                    t.LastError = safeReason;
                }
            }
        }

        return errors.Count == 0
            ? (true, null)
            : (false, string.Join("; ", errors));
    }

    public async Task<(bool Succeeded, string? Error)> ConnectAsync(
        InteractiveConnectRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        await DisconnectAsync().ConfigureAwait(false);

        var conn = CreateConnection(request.ConnectionOptions, TimeSpan.FromMilliseconds(TargetServerDefaults.ReconnectDelayMs));
        var endpoint = request.ConnectionOptions.TargetDisplay;
        var label = $"{endpoint} uid={request.UnitId.ToString(CultureInfo.InvariantCulture)}";
        var state = new TargetState(
            Name: endpoint,
            PromptLabel: label,
            request.ConnectionOptions,
            request.UnitId,
            request.ReadOnly,
            ForceMultipleWrites: false,
            request.Timeout,
            TargetServerDefaults.PollRetries,
            TimeSpan.FromMilliseconds(TargetServerDefaults.ReconnectDelayMs),
            new CoalescingOptions(),
            conn);

        var tagsToAttach = request.Tags ?? _detachedTags;
        if (tagsToAttach is { Count: > 0 })
        {
            AttachStandaloneTags(state, tagsToAttach);
            _detachedTags = null;
        }

        RegisterTarget(state);
        _activeTarget = state;
        RebuildTagIndex();

        var offline = await conn.EnsureInitialConnectAsync(cancellationToken).ConfigureAwait(false);
        if (offline is not null)
        {
            var safeReason = _redactor.Redact(offline.Reason);
            state.LastError = safeReason;
            return (false, safeReason);
        }

        state.LastError = null;
        return (true, null);
    }

    public async Task DisconnectAsync()
    {
        _activeTarget = null;
        _targets.Clear();
        _targetByName.Clear();
        _tagByName.Clear();

        foreach (var conn in _connections)
        {
            await conn.DisposeAsync().ConfigureAwait(false);
        }

        _connections.Clear();
    }

    public (bool Succeeded, int TagCount, string? Error) LoadTags(IReadOnlyList<TagDefinition> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);

        if (_activeTarget is null)
        {
            _detachedTags = [.. tags];
            return (true, tags.Count, null);
        }

        _activeTarget.Tags.Clear();
        AttachStandaloneTags(_activeTarget, tags);
        RebuildTagIndex();
        return (true, tags.Count, null);
    }

    public IReadOnlyList<InteractiveTargetInfo> GetTargets() =>
        _targets.Select(static t => t.ToInfo()).ToList();

    public bool TrySelectTarget(string name, out InteractiveTargetInfo? selected, out string? errorMessage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var trimmed = name.Trim();
        if (!_targetByName.TryGetValue(trimmed, out var state))
        {
            selected = null;
            errorMessage = $"Target Server '{trimmed}' not found.";
            return false;
        }

        _activeTarget = state;
        selected = state.ToInfo();
        errorMessage = null;
        return true;
    }

    public bool TryFindTarget(string name, out InteractiveTargetInfo? target)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            target = null;
            return false;
        }

        if (_targetByName.TryGetValue(name.Trim(), out var state))
        {
            target = state.ToInfo();
            return true;
        }

        target = null;
        return false;
    }

    public bool TryFindTag(string tagName, out InteractiveTagEntry? tag)
    {
        if (string.IsNullOrWhiteSpace(tagName))
        {
            tag = null;
            return false;
        }

        return _tagByName.TryGetValue(tagName.Trim(), out tag);
    }

    public IReadOnlyList<InteractiveTagEntry> GetAllTags() =>
        _targets.SelectMany(static t => t.Tags).ToList();

    public IReadOnlyList<string> GetCompletionTagNames() =>
        _tagByName.Keys.ToList();

    public IReadOnlyList<string> GetCompletionTargetNames() =>
        _targets.Select(static t => t.Name).ToList();

    public IReadOnlyList<(string Key, string Value)> GetExtraStatus() => [];

    public void FlushPendingNotices(TextWriter errorWriter)
    {
    }

    public async Task<RawReadResult> ExecuteReadAsync(
        RawReadRequest request,
        string targetName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var state = _targetByName[targetName];

        var result = await RawReadService.ExecuteOnConnectionAsync(
            request,
            state.Connection,
            sessionId: null,
            targetName: state.Name,
            cancellationToken).ConfigureAwait(false);

        UpdateTargetTelemetry(state, result.Diagnostics, result.ErrorMessage);
        return result;
    }

    public async Task<RawWriteResult> ExecuteWriteAsync(
        RawWriteRequest request,
        string targetName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var state = _targetByName[targetName];

        var result = await RawWriteService.ExecuteOnConnectionAsync(
            request,
            state.Connection,
            _telemetry,
            _logger,
            _redactor,
            sessionId: null,
            cancellationToken).ConfigureAwait(false);

        UpdateTargetTelemetry(state, result.WriteDiagnostics, result.ErrorMessage);
        return result;
    }

    public async Task RunWatchAsync(
        IReadOnlyList<(InteractiveTargetInfo Target, IReadOnlyList<PollTagSpec> Tags)> targets,
        TimeSpan? intervalOverride,
        bool onChangeOnly,
        Func<PollCycleEvent, Task> onCycle,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(onCycle);

        var interval = intervalOverride ?? TimeSpan.FromMilliseconds(1000);
        var pollers = new List<TargetPoller>(targets.Count);
        try
        {
            foreach (var (targetInfo, tags) in targets)
            {
                if (tags.Count == 0 || !_targetByName.TryGetValue(targetInfo.Name, out var state))
                {
                    continue;
                }

                var options = new TargetPollerOptions(
                    state.ConnectionOptions,
                    state.UnitId,
                    interval,
                    state.Timeout,
                    state.PollRetries,
                    state.ReconnectDelay,
                    state.Coalescing,
                    onChangeOnly,
                    MaxCycles: null,
                    Duration: null,
                    SessionId: null,
                    SessionName: null,
                    TargetName: state.Name,
                    ProbeInitialConnect: false);

                pollers.Add(new TargetPoller(tags, options, state.Connection, _telemetry, _logger));
            }

            if (pollers.Count == 0)
            {
                return;
            }

            var tasks = pollers.Select(poller => Task.Run(async () =>
            {
                try
                {
                    await poller.RunAsync(onCycle, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                }
            }, CancellationToken.None)).ToArray();

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            foreach (var poller in pollers)
            {
                // TargetPoller was constructed with an external connection (ownsConnection: false),
                // so disposing it leaves ManagedModbusConnection open for subsequent commands.
                await poller.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await DisconnectAsync().ConfigureAwait(false);
    }

    private ManagedModbusConnection CreateConnection(TcpConnectionOptions options, TimeSpan reconnectDelay)
    {
        var conn = new ManagedModbusConnection(
            options,
            reconnectDelay,
            _connector,
            _timeProvider,
            _diagnosticsSink,
            _telemetry,
            _logger);
        _connections.Add(conn);
        return conn;
    }

    private void RegisterTarget(TargetState state)
    {
        _targets.Add(state);
        _targetByName[state.Name] = state;
    }

    private void RebuildTagIndex()
    {
        _tagByName.Clear();
        foreach (var target in _targets)
        {
            foreach (var tag in target.Tags)
            {
                _tagByName[tag.TagName] = tag;
            }
        }
    }

    private static void AttachStandaloneTags(TargetState state, IReadOnlyList<TagDefinition> tags)
    {
        foreach (var tag in tags)
        {
            state.Tags.Add(new InteractiveTagEntry(
                tag.BaseTagName,
                state.Name,
                tag,
                state.ReadOnly,
                state.ForceMultipleWrites,
                state.UnitId,
                state.Timeout,
                state.ConnectionOptions));
        }
    }

    private void UpdateTargetTelemetry(TargetState state, ModbusTransactionDiagnostics? diagnostics, string? errorMessage)
    {
        if (diagnostics is null)
        {
            state.LastError = _redactor.Redact(errorMessage);
            return;
        }

        state.LastRtt = diagnostics.Rtt > TimeSpan.Zero ? diagnostics.Rtt : state.LastRtt;

        switch (diagnostics.Outcome)
        {
            case ModbusOutcomeKind.Success:
            case ModbusOutcomeKind.ModbusException:
                state.Connection.MarkOnline();
                state.LastError = diagnostics.Outcome == ModbusOutcomeKind.ModbusException
                    ? _redactor.Redact(errorMessage)
                    : null;
                break;

            case ModbusOutcomeKind.Timeout:
                state.LastError = _redactor.Redact(errorMessage ?? "Timeout");
                state.Connection.MarkOffline(SampleQuality.BadTimeout, state.LastError);
                break;

            case ModbusOutcomeKind.TransportError:
            case ModbusOutcomeKind.ProtocolError:
                state.LastError = _redactor.Redact(errorMessage ?? diagnostics.Outcome.ToString());
                state.Connection.MarkOffline(SampleQuality.BadDisconnected, state.LastError);
                break;

            case ModbusOutcomeKind.PolicyError:
                state.LastError = _redactor.Redact(errorMessage);
                break;
        }
    }

    private sealed class TargetState(
        string Name,
        string PromptLabel,
        TcpConnectionOptions ConnectionOptions,
        byte UnitId,
        bool ReadOnly,
        bool ForceMultipleWrites,
        TimeSpan Timeout,
        int PollRetries,
        TimeSpan ReconnectDelay,
        CoalescingOptions Coalescing,
        ManagedModbusConnection Connection)
    {
        public string Name { get; } = Name;
        public string PromptLabel { get; } = PromptLabel;
        public TcpConnectionOptions ConnectionOptions { get; } = ConnectionOptions;
        public byte UnitId { get; } = UnitId;
        public bool ReadOnly { get; } = ReadOnly;
        public bool ForceMultipleWrites { get; } = ForceMultipleWrites;
        public TimeSpan Timeout { get; } = Timeout;
        public int PollRetries { get; } = PollRetries;
        public TimeSpan ReconnectDelay { get; } = ReconnectDelay;
        public CoalescingOptions Coalescing { get; } = Coalescing;
        public ManagedModbusConnection Connection { get; } = Connection;
        public List<InteractiveTagEntry> Tags { get; } = [];
        public TimeSpan? LastRtt { get; set; }
        public string? LastError { get; set; }

        public InteractiveTargetInfo ToInfo() => new(
            Name,
            ConnectionOptions.TargetDisplay,
            UnitId,
            ReadOnly,
            ForceMultipleWrites,
            Timeout,
            ConnectionOptions,
            Connection.IsOnline,
            LastRtt,
            LastError);
    }
}
