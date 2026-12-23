using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.Channels;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.Client.Core.Polling;
using Ips.Modbus.Protocol;
using Microsoft.Extensions.Logging;

namespace Ips.Modbus.Client.Cli.Interactive;

/// <summary>
/// Modal <c>run --interactive</c> (<c>-i</c>) implementation of <see cref="IInteractiveHost"/>.
/// Wraps the active <see cref="SessionRunner"/>, optional <see cref="ITagHistoryWriter"/>, and
/// <see cref="InteractiveNoticeQueue"/> with immutable Connections, mapped-Tag-only writes,
/// zero-extra-poll <c>watch</c> subscriptions, and <c>tag_writes</c> auditing (spec §8.1, §8.3–§8.4).
/// </summary>
public sealed class InteractiveRunHost : IInteractiveHost
{
    private const int WatchChannelCapacity = 256;

    private readonly SessionManifest _manifest;
    private readonly Guid _sessionGuid;
    private readonly string _sessionId;
    private readonly ITagHistoryWriter? _historyWriter;
    private readonly SessionTagCatalog? _tagCatalog;
    private readonly InteractiveNoticeQueue _noticeQueue;
    private readonly IpsTelemetry _telemetry;
    private readonly ILogger _logger;
    private readonly SecretRedactor _redactor;
    private readonly TimeProvider _timeProvider;
    private readonly bool _globalReadOnly;

    private readonly List<TargetState> _targets = [];
    private readonly Dictionary<string, TargetState> _targetByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, InteractiveTagEntry> _tagByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ReadSampleItem> _latestSamplesByTag = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _watchLock = new();
    private readonly List<Channel<SessionPollEvent>> _watchSubscribers = [];

    private TargetState? _activeTarget;
    private bool _disposed;

    public InteractiveRunHost(
        SessionManifest manifest,
        Guid sessionGuid,
        SessionRunner runner,
        ITagHistoryWriter? historyWriter,
        SessionTagCatalog? tagCatalog,
        InteractiveNoticeQueue noticeQueue,
        IpsTelemetry telemetry,
        ILogger logger,
        SecretRedactor redactor,
        TimeProvider timeProvider,
        bool globalReadOnly)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(noticeQueue);
        ArgumentNullException.ThrowIfNull(telemetry);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(redactor);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _manifest = manifest;
        _sessionGuid = sessionGuid;
        _sessionId = sessionGuid.ToString("D");
        _historyWriter = historyWriter;
        _tagCatalog = tagCatalog;
        _noticeQueue = noticeQueue;
        _telemetry = telemetry;
        _logger = logger;
        _redactor = redactor;
        _timeProvider = timeProvider;
        _globalReadOnly = globalReadOnly;

        foreach (var server in manifest.EnabledTargetServers)
        {
            var connection = runner.GetConnection(server.Name);
            var options = server.ToTcpConnectionOptions();
            var timeout = TimeSpan.FromMilliseconds(server.PollTimeoutMs);
            var state = new TargetState(
                server.Name,
                options,
                server.UnitId,
                server.ReadOnly,
                server.ForceMultipleWrites,
                timeout,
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
                    timeout,
                    options);
                state.Tags.Add(entry);
                _tagByName[resolvedTag.TagName] = entry;
            }

            _targets.Add(state);
            _targetByName[server.Name] = state;
        }

        _activeTarget = _targets.Count > 0 ? _targets[0] : null;
    }

    public bool AllowConnectionMutation => false;

    public bool AllowRawWrites => false;

    public bool AllowWatchIntervalOverride => false;

    public bool IsGlobalReadOnly => _globalReadOnly;

    public InteractiveTargetInfo? ActiveTarget => _activeTarget?.ToInfo(_redactor);

    public string BuildPrompt()
    {
        var roSuffix = (_globalReadOnly || (_activeTarget?.ReadOnly == true)) ? "[RO]" : string.Empty;
        var dbSuffix = _historyWriter?.State == DbWriterState.Degraded ? "[DB:Degraded]" : string.Empty;
        return $"ips[{_manifest.SessionName}]{roSuffix}{dbSuffix}> ";
    }

    public void OnPollEvent(SessionPollEvent ev)
    {
        ArgumentNullException.ThrowIfNull(ev);

        foreach (var sample in ev.Cycle.Samples)
        {
            if (!string.IsNullOrEmpty(sample.Tag))
            {
                _latestSamplesByTag[sample.Tag] = sample;
            }
        }

        lock (_watchLock)
        {
            foreach (var subscriber in _watchSubscribers)
            {
                subscriber.Writer.TryWrite(ev);
            }
        }
    }

    public void OnDiagnostics(ModbusTransactionDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);

        foreach (var target in _targets)
        {
            if (target.UnitId == diagnostics.UnitId
                && string.Equals(target.ConnectionOptions.TargetDisplay, diagnostics.Target, StringComparison.OrdinalIgnoreCase))
            {
                UpdateTargetTelemetry(target, diagnostics, diagnostics.ErrorMessage);
            }
        }
    }

    public IReadOnlyList<InteractiveTargetInfo> GetTargets() =>
        _targets.Select(t => t.ToInfo(_redactor)).ToList();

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
        selected = state.ToInfo(_redactor);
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
            target = state.ToInfo(_redactor);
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

        if (_tagByName.TryGetValue(tagName.Trim(), out var entry))
        {
            tag = WithLatestSample(entry);
            return true;
        }

        tag = null;
        return false;
    }

    public IReadOnlyList<InteractiveTagEntry> GetAllTags() =>
        _targets.SelectMany(static t => t.Tags).Select(WithLatestSample).ToList();

    public IReadOnlyList<string> GetCompletionTagNames() =>
        _tagByName.Keys.ToList();

    public IReadOnlyList<string> GetCompletionTargetNames() =>
        _targets.Select(static t => t.Name).ToList();

    public IReadOnlyList<(string Key, string Value)> GetExtraStatus()
    {
        if (_historyWriter is not null)
        {
            return
            [
                ("session_id", _sessionId),
                ("session_name", _manifest.SessionName),
                ("db_state", _historyWriter.State.ToString()),
                ("db_buffered_samples", _historyWriter.BufferedSampleCount.ToString(CultureInfo.InvariantCulture)),
                ("db_buffered_writes", _historyWriter.BufferedWriteCount.ToString(CultureInfo.InvariantCulture)),
                ("db_spool_bytes", _historyWriter.SpoolBytes.ToString(CultureInfo.InvariantCulture)),
            ];
        }

        return
        [
            ("session_id", _sessionId),
            ("session_name", _manifest.SessionName),
            ("db_state", "Disabled"),
            ("db_buffered_samples", "0"),
            ("db_buffered_writes", "0"),
            ("db_spool_bytes", "0"),
        ];
    }

    public void FlushPendingNotices(TextWriter errorWriter) =>
        _noticeQueue.Flush(errorWriter);

    public Task<(bool Succeeded, string? Error)> ConnectAsync(InteractiveConnectRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<(bool, string?)>((false, "Command 'connect' is not available in run -i mode because Connections are immutable."));

    public Task DisconnectAsync() => Task.CompletedTask;

    public (bool Succeeded, int TagCount, string? Error) LoadTags(IReadOnlyList<TagDefinition> tags) =>
        (false, 0, "Command 'load-tags' is not available in run -i mode because the Session Manifest is immutable.");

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
            _sessionId,
            state.Name,
            cancellationToken).ConfigureAwait(false);

        UpdateTargetTelemetry(state, result.Diagnostics, result.ErrorMessage);
        if (result.IsSuccess && request.Tag is not null && result.Items.Count == 1)
        {
            _latestSamplesByTag[request.Tag] = result.Items[0];
        }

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
            _sessionId,
            cancellationToken).ConfigureAwait(false);

        UpdateTargetTelemetry(state, result.WriteDiagnostics, result.ErrorMessage);

        // Spec §8.4: record every dispatched write in tag_writes whenever DB Session is active
        // (including enable_tag_history: false Target Servers and Access=WO Tags).
        if (_historyWriter is not null
            && _tagCatalog is not null
            && result.OutcomeKind != RawWriteOutcomeKind.PolicyBlocked
            && request.Tag is not null
            && _tagCatalog.ByTagName.TryGetValue(request.Tag, out var binding))
        {
            var requestedValue = request.RequestedValues is { Count: > 0 }
                ? CliOutputFormatting.FormatValueList(request.RequestedValues)
                : request.RequestedMaskText ?? request.RawHex;
            var timestamp = result.Timestamp != default
                ? result.Timestamp.ToUniversalTime()
                : _timeProvider.GetUtcNow();
            var errorDetail = result.ErrorMessage is null ? null : _redactor.Redact(result.ErrorMessage);

            var audit = new WriteAuditRecord(
                UuidV7.NewGuid(_timeProvider),
                timestamp,
                _sessionGuid,
                binding.Record.TagId,
                requestedValue,
                (short)(byte)result.FunctionCode,
                result.Verified,
                result.Succeeded,
                errorDetail);
            _historyWriter.TryEnqueueWriteAudit(audit);
        }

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

        var watchedByTarget = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (target, tags) in targets)
        {
            if (tags.Count == 0)
            {
                continue;
            }

            if (!watchedByTarget.TryGetValue(target.Name, out var tagSet))
            {
                tagSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                watchedByTarget[target.Name] = tagSet;
            }

            foreach (var tag in tags)
            {
                if (!string.IsNullOrEmpty(tag.TagName))
                {
                    tagSet.Add(tag.TagName);
                }
            }
        }

        if (watchedByTarget.Count == 0)
        {
            return;
        }

        var channel = Channel.CreateBounded<SessionPollEvent>(new BoundedChannelOptions(WatchChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

        lock (_watchLock)
        {
            if (_disposed)
            {
                return;
            }

            _watchSubscribers.Add(channel);
        }

        var filter = onChangeOnly ? new PollSampleFilter(onChangeOnly: true) : null;

        try
        {
            await foreach (var ev in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!watchedByTarget.TryGetValue(ev.TargetServerName, out var tagSet))
                {
                    continue;
                }

                var matched = new List<ReadSampleItem>();
                foreach (var sample in ev.Cycle.Samples)
                {
                    if (!string.IsNullOrEmpty(sample.Tag) && tagSet.Contains(sample.Tag))
                    {
                        matched.Add(sample);
                    }
                }

                if (matched.Count == 0)
                {
                    continue;
                }

                var emitted = filter is not null ? filter.Filter(matched) : matched;
                if (emitted.Count > 0)
                {
                    await onCycle(new PollCycleEvent(ev.Cycle.TickIndex, ev.Cycle.Timestamp, emitted, ev.Cycle.IsOfflineTransition))
                        .ConfigureAwait(false);
                }
            }
        }
        finally
        {
            lock (_watchLock)
            {
                _watchSubscribers.Remove(channel);
            }

            channel.Writer.TryComplete();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_watchLock)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            foreach (var subscriber in _watchSubscribers)
            {
                subscriber.Writer.TryComplete();
            }

            _watchSubscribers.Clear();
        }

        return ValueTask.CompletedTask;
    }

    private InteractiveTagEntry WithLatestSample(InteractiveTagEntry entry) =>
        _latestSamplesByTag.TryGetValue(entry.TagName, out var sample)
            ? entry with { LatestSample = sample }
            : entry;

    private void UpdateTargetTelemetry(TargetState state, ModbusTransactionDiagnostics? diagnostics, string? errorMessage)
    {
        if (diagnostics is null)
        {
            state.SetError(_redactor.Redact(errorMessage));
            return;
        }

        TimeSpan? rtt = diagnostics.Rtt > TimeSpan.Zero ? diagnostics.Rtt : null;
        string? error = diagnostics.Outcome switch
        {
            ModbusOutcomeKind.Success => null,
            ModbusOutcomeKind.ModbusException when diagnostics.ExceptionCode is { } code =>
                _redactor.Redact(errorMessage ?? ModbusExceptionCodes.Format(code)),
            _ => _redactor.Redact(errorMessage ?? diagnostics.Outcome.ToString()),
        };
        state.UpdateTelemetry(rtt, error);
    }

    private sealed class TargetState(
        string name,
        TcpConnectionOptions connectionOptions,
        byte unitId,
        bool readOnly,
        bool forceMultipleWrites,
        TimeSpan timeout,
        ManagedModbusConnection connection)
    {
        private readonly object _sync = new();
        private TimeSpan? _lastRtt;
        private string? _lastError;

        public string Name { get; } = name;
        public TcpConnectionOptions ConnectionOptions { get; } = connectionOptions;
        public byte UnitId { get; } = unitId;
        public bool ReadOnly { get; } = readOnly;
        public bool ForceMultipleWrites { get; } = forceMultipleWrites;
        public TimeSpan Timeout { get; } = timeout;
        public ManagedModbusConnection Connection { get; } = connection;
        public List<InteractiveTagEntry> Tags { get; } = [];

        public void SetError(string? error)
        {
            lock (_sync)
            {
                _lastError = error;
            }
        }

        public void UpdateTelemetry(TimeSpan? rtt, string? error)
        {
            lock (_sync)
            {
                if (rtt is not null)
                {
                    _lastRtt = rtt;
                }

                _lastError = error;
            }
        }

        public InteractiveTargetInfo ToInfo(SecretRedactor redactor)
        {
            TimeSpan? lastRtt;
            string? lastError;
            lock (_sync)
            {
                lastRtt = _lastRtt;
                lastError = _lastError;
            }

            if (lastError is null && Connection.TryGetOfflineEvent(out var offline) && offline is not null)
            {
                lastError = redactor.Redact(offline.Reason);
            }

            return new InteractiveTargetInfo(
                Name,
                ConnectionOptions.TargetDisplay,
                UnitId,
                ReadOnly,
                ForceMultipleWrites,
                Timeout,
                ConnectionOptions,
                Connection.IsOnline,
                lastRtt,
                lastError);
        }
    }
}
