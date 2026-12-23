using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.Client.Core.Polling;
using Ips.Modbus.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ips.Modbus.Client.Core.Batch;

/// <summary>
/// Sequential declarative Batch Script execution engine sharing persistent reused
/// <see cref="ManagedModbusConnection"/>s, two-priority (<c>High</c>/<c>Normal</c>) gate multiplexing
/// with background <see cref="TargetPoller"/>s, checkpoint <c>tag_samples</c>, <c>tag_writes</c>
/// auditing, immediate reconnect under <c>continue</c>, and <c>batch.run</c>/<c>batch.step</c>
/// <see cref="Activity"/> spans (spec §9.2–§9.4, §10.2).
/// </summary>
public sealed class BatchRunner : IAsyncDisposable
{
    private const int ExitSuccess = 0;
    private const int ExitTransportError = 3;
    private const int ExitProtocolError = 4;
    private const int ExitAssertionMismatch = 5;
    private const int ExitInterrupted = 130;
    private const int DefaultWaitIntervalMs = 250;
    private const int SubscriberChannelCapacity = 128;

    private readonly BatchScript _batch;
    private readonly string? _sessionId;
    private readonly Guid? _sessionGuid;
    private readonly TimeProvider _timeProvider;
    private readonly ITagHistoryWriter? _historyWriter;
    private readonly SessionTagCatalog? _tagCatalog;
    private readonly TagHistoryFilter? _historyFilter;
    private readonly IpsTelemetry? _telemetry;
    private readonly ILogger _logger;
    private readonly SecretRedactor _redactor;

    private readonly List<ManagedModbusConnection> _connections = [];
    private readonly Dictionary<string, ManagedModbusConnection> _connectionByTarget = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TargetPoller> _pollerByTarget = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ActivePollerState> _activePollers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ReadSampleItem> _latestPolledSamplesByTag = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _subscriberLock = new();
    private readonly List<Channel<SessionPollEvent>> _waitSubscribers = [];
    private bool _disposed;

    public BatchRunner(
        BatchScript batch,
        string? sessionId,
        Guid? sessionGuid,
        ITcpStreamConnector connector,
        TimeProvider timeProvider,
        IModbusDiagnosticsSink diagnosticsSink,
        ITagHistoryWriter? historyWriter = null,
        SessionTagCatalog? tagCatalog = null,
        TagHistoryFilter? historyFilter = null,
        IpsTelemetry? telemetry = null,
        ILogger? logger = null,
        SecretRedactor? redactor = null)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(diagnosticsSink);

        _batch = batch;
        _sessionId = sessionId;
        _sessionGuid = sessionGuid;
        _timeProvider = timeProvider;
        _historyWriter = historyWriter;
        _tagCatalog = tagCatalog;
        _historyFilter = historyFilter;
        _telemetry = telemetry;
        _logger = logger ?? NullLogger.Instance;
        _redactor = redactor ?? SecretRedactor.Default;

        var sharedByEndpoint = new Dictionary<ConnectionEndpointKey, ManagedModbusConnection>();
        foreach (var server in batch.Manifest.EnabledTargetServers)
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
                    _logger);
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
                SessionName: batch.Manifest.SessionName,
                TargetName: server.Name,
                ProbeInitialConnect: true);
            _pollerByTarget[server.Name] = new TargetPoller(pollTags, pollerOptions, connection, telemetry, _logger);
        }

        telemetry?.SetConnectionsOnlineObserver(() => _connections.Count(static c => c.IsOnline));
    }

    public bool IsTargetPolling(string targetServerName) =>
        _activePollers.ContainsKey(targetServerName);

    private bool IsConnectionActivelyPolled(ManagedModbusConnection connection)
    {
        foreach (var (targetName, boundConnection) in _connectionByTarget)
        {
            if (ReferenceEquals(boundConnection, connection) && _activePollers.ContainsKey(targetName))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<BatchRunResult> ExecuteAsync(
        Func<BatchStepResult, Task>? onStepCompleted = null,
        Func<SessionPollEvent, Task>? onPollCycle = null,
        Func<(string ErrorCategory, string ErrorMessage, int ExitCode)?>? cancellationReasonProvider = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var startedAt = _timeProvider.GetUtcNow();
        var startedTicks = _timeProvider.GetTimestamp();
        var effectiveOnErrorToken = BatchTokens.ToPolicyToken(_batch.EffectiveOnError);
        var stepResults = new List<BatchStepResult>(_batch.Steps.Count);
        int? firstFailureExitCode = null;
        int? externalAbortExitCode = null;
        var interrupted = false;

        using var batchRunActivity = _telemetry?.StartBatchRunActivity(
            _batch.Name,
            _batch.ManifestPath,
            effectiveOnErrorToken,
            dryRun: false,
            _batch.Steps.Count,
            _sessionId,
            _batch.Manifest.SessionName);

        IpsLogMessages.BatchStarted(_logger, _batch.Name, _batch.Steps.Count, effectiveOnErrorToken, _sessionId ?? string.Empty);

        try
        {
            if (_batch.PollOnStart)
            {
                await StartPollingTargetsAsync(
                    _batch.Manifest.EnabledTargetServers,
                    batchRunActivity,
                    onPollCycle,
                    cancellationToken).ConfigureAwait(false);
            }

            for (var i = 0; i < _batch.Steps.Count; i++)
            {
                var step = _batch.Steps[i];
                if (cancellationToken.IsCancellationRequested)
                {
                    interrupted = true;
                    await AppendSkippedStepsAsync(i, stepResults, onStepCompleted).ConfigureAwait(false);
                    break;
                }

                var opToken = BatchTokens.ToOpToken(step.Op);
                var (stepTarget, stepTag) = GetStepTelemetryLabels(step);
                using var stepActivity = _telemetry?.StartBatchStepActivity(
                    step.Index,
                    step.Name,
                    opToken,
                    stepTarget,
                    stepTag,
                    _sessionId);

                var stepStartTicks = _timeProvider.GetTimestamp();
                BatchStepResult result;
                try
                {
                    result = await ExecuteStepAsync(step, stepStartTicks, batchRunActivity, onPollCycle, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    interrupted = true;
                    var extReason = cancellationReasonProvider?.Invoke();
                    var errorCategory = extReason?.ErrorCategory ?? "Interrupted";
                    var errorMessage = extReason?.ErrorMessage ?? "Cancelled by SIGINT/SIGTERM.";
                    var cancelExitCode = extReason?.ExitCode ?? ExitInterrupted;
                    externalAbortExitCode = cancelExitCode;
                    var elapsedMs = RoundMs(_timeProvider.GetElapsedTime(stepStartTicks));
                    result = new BatchStepResult(
                        step.Index,
                        step.Name,
                        opToken,
                        stepTarget,
                        stepTag,
                        Address: null,
                        FunctionCode: null,
                        BatchStepStatus.Skipped,
                        elapsedMs,
                        Value: null,
                        RawHex: null,
                        Units: null,
                        Expected: null,
                        Verified: null,
                        ErrorCategory: errorCategory,
                        Error: errorMessage,
                        Detail: extReason is not null ? errorMessage : "cancelled",
                        Items: null,
                        ExitCode: cancelExitCode);
                    stepResults.Add(result);
                    _telemetry?.CompleteBatchStepActivity(stepActivity, succeeded: false, "skipped", elapsedMs, errorCategory, result.Error);
                    if (onStepCompleted is not null)
                    {
                        await onStepCompleted(result).ConfigureAwait(false);
                    }

                    await AppendSkippedStepsAsync(i + 1, stepResults, onStepCompleted).ConfigureAwait(false);
                    break;
                }

                stepResults.Add(result);
                var succeeded = result.Status == BatchStepStatus.Passed;
                var statusToken = BatchTokens.ToStatusToken(result.Status);
                _telemetry?.CompleteBatchStepActivity(
                    stepActivity,
                    succeeded,
                    statusToken,
                    result.DurationMs,
                    result.ErrorCategory,
                    result.Error);

                if (succeeded)
                {
                    IpsLogMessages.BatchStepCompleted(_logger, result.StepIndex, result.StepName, result.Op, statusToken, result.DurationMs);
                }
                else if (_logger.IsEnabled(LogLevel.Warning))
                {
                    IpsLogMessages.BatchStepFailed(_logger, result.StepIndex, result.StepName, result.Op, result.ErrorCategory ?? "Error", _redactor.Redact(result.Error ?? string.Empty));
                }

                if (onStepCompleted is not null)
                {
                    await onStepCompleted(result).ConfigureAwait(false);
                }

                if (!succeeded)
                {
                    firstFailureExitCode ??= result.ExitCode;
                    var stepPolicy = step.OnError ?? _batch.EffectiveOnError;
                    if (stepPolicy == BatchErrorPolicy.Stop)
                    {
                        await AppendSkippedStepsAsync(i + 1, stepResults, onStepCompleted).ConfigureAwait(false);
                        break;
                    }
                }
            }
        }
        finally
        {
            // Always stop running background pollers before emitting final summary and flushing DB (spec §9.2, §9.3).
            await StopPollingTargetsAsync(_batch.Manifest.EnabledTargetServers).ConfigureAwait(false);
        }

        var endedAt = _timeProvider.GetUtcNow();
        var totalDurationMs = RoundMs(_timeProvider.GetElapsedTime(startedTicks));
        var passed = stepResults.Count(static s => s.Status == BatchStepStatus.Passed);
        var failed = stepResults.Count(static s => s.Status == BatchStepStatus.Failed);
        var skipped = stepResults.Count(static s => s.Status == BatchStepStatus.Skipped);
        var exitCode = interrupted ? (externalAbortExitCode ?? ExitInterrupted) : (firstFailureExitCode ?? ExitSuccess);
        var runSucceeded = exitCode == ExitSuccess;

        _telemetry?.CompleteBatchRunActivity(batchRunActivity, runSucceeded, passed, failed, skipped, exitCode);
        IpsLogMessages.BatchCompleted(_logger, _batch.Name, passed, failed, skipped, exitCode, totalDurationMs);

        return new BatchRunResult(
            _batch.SchemaVersion,
            _batch.Name,
            _batch.ManifestPath,
            _sessionId,
            DryRun: false,
            startedAt,
            endedAt,
            totalDurationMs,
            effectiveOnErrorToken,
            runSucceeded,
            exitCode,
            new BatchRunCounts(_batch.Steps.Count, passed, failed, skipped),
            stepResults);
    }

    public static BatchRunResult BuildDryRunPlan(BatchScript batch, DateTimeOffset timestamp)
    {
        ArgumentNullException.ThrowIfNull(batch);

        var steps = new List<BatchStepResult>(batch.Steps.Count);
        foreach (var step in batch.Steps)
        {
            steps.Add(DescribePlannedStep(step));
        }

        return new BatchRunResult(
            batch.SchemaVersion,
            batch.Name,
            batch.ManifestPath,
            SessionId: null,
            DryRun: true,
            timestamp,
            timestamp,
            DurationMs: 0.0,
            BatchTokens.ToPolicyToken(batch.EffectiveOnError),
            Succeeded: true,
            ExitCode: ExitSuccess,
            new BatchRunCounts(steps.Count, Passed: 0, Failed: 0, Skipped: 0),
            steps);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopPollingTargetsAsync(_batch.Manifest.EnabledTargetServers).ConfigureAwait(false);

        lock (_subscriberLock)
        {
            foreach (var sub in _waitSubscribers)
            {
                sub.Writer.TryComplete();
            }

            _waitSubscribers.Clear();
        }

        foreach (var poller in _pollerByTarget.Values)
        {
            await poller.DisposeAsync().ConfigureAwait(false);
        }

        foreach (var connection in _connections)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<BatchStepResult> ExecuteStepAsync(
        BatchStep step,
        long startTicks,
        Activity? batchRunActivity,
        Func<SessionPollEvent, Task>? onPollCycle,
        CancellationToken cancellationToken)
    {
        return step switch
        {
            BatchReadStep read => await ExecuteReadStepAsync(read, startTicks, cancellationToken).ConfigureAwait(false),
            BatchWriteStep write => await ExecuteWriteStepAsync(write, startTicks, cancellationToken).ConfigureAwait(false),
            BatchAssertStep assert => await ExecuteAssertStepAsync(assert, startTicks, cancellationToken).ConfigureAwait(false),
            BatchWaitUntilStep wait => await ExecuteWaitUntilStepAsync(wait, startTicks, cancellationToken).ConfigureAwait(false),
            BatchDelayStep delay => await ExecuteDelayStepAsync(delay, startTicks, cancellationToken).ConfigureAwait(false),
            BatchStartPollingStep start => await ExecuteStartPollingStepAsync(start, startTicks, batchRunActivity, onPollCycle, cancellationToken).ConfigureAwait(false),
            BatchStopPollingStep stop => await ExecuteStopPollingStepAsync(stop, startTicks).ConfigureAwait(false),
            _ => throw new InvalidOperationException($"Unsupported batch step type '{step.GetType().Name}'."),
        };
    }

    private async Task<BatchStepResult> ExecuteReadStepAsync(
        BatchReadStep step,
        long startTicks,
        CancellationToken cancellationToken)
    {
        if (step.ReadKind == BatchReadKind.SingleTag)
        {
            var resolved = step.SingleTag!;
            var server = resolved.TargetServer;
            var def = resolved.Definition;
            var req = BuildTagReadRequest(resolved);
            var outcome = await ExecuteReadWithRetriesAsync(server, req, cancellationToken).ConfigureAwait(false);
            var durationMs = RoundMs(_timeProvider.GetElapsedTime(startTicks));

            if (!outcome.IsSuccess)
            {
                var badItem = BuildBadSampleItem(server, resolved, req, outcome.Quality, outcome.ErrorMessage);
                TryEnqueueCheckpointSample(resolved, badItem);
                return new BatchStepResult(
                    step.Index, step.Name, "read", server.Name, resolved.TagName, def.Address.ToString(),
                    FormatFc(def.Address.ReadFunctionCode), BatchStepStatus.Failed, durationMs,
                    Value: null, RawHex: null, def.Units, Expected: null, Verified: null,
                    outcome.ErrorCategory, outcome.ErrorMessage, outcome.ErrorMessage, [badItem], outcome.ExitCode);
            }

            var item = outcome.Items[0];
            TryEnqueueCheckpointSample(resolved, item);
            var valText = item.Value?.ToInvariantString();
            return new BatchStepResult(
                step.Index, step.Name, "read", server.Name, resolved.TagName, item.Address,
                FormatFc(def.Address.ReadFunctionCode), BatchStepStatus.Passed, durationMs,
                valText, item.RawHex, item.Units, Expected: null, Verified: null,
                ErrorCategory: null, Error: null, FormatValueWithUnits(valText, item.Units), outcome.Items, ExitSuccess);
        }

        if (step.ReadKind == BatchReadKind.Raw)
        {
            var server = step.RawTarget!;
            var req = step.RawRequest!;
            var outcome = await ExecuteReadWithRetriesAsync(server, req, cancellationToken).ConfigureAwait(false);
            var durationMs = RoundMs(_timeProvider.GetElapsedTime(startTicks));

            if (!outcome.IsSuccess)
            {
                return new BatchStepResult(
                    step.Index, step.Name, "read", server.Name, Tag: null, req.StartAddress.ToString(),
                    FormatFc(req.StartAddress.ReadFunctionCode), BatchStepStatus.Failed, durationMs,
                    Value: null, RawHex: null, Units: null, Expected: null, Verified: null,
                    outcome.ErrorCategory, outcome.ErrorMessage, outcome.ErrorMessage, Items: null, outcome.ExitCode);
            }

            var summaryVal = outcome.Items.Count == 1
                ? outcome.Items[0].Value?.ToInvariantString()
                : string.Join(", ", outcome.Items.Select(static i => i.Value?.ToInvariantString() ?? string.Empty));
            var summaryHex = outcome.Items.Count == 1
                ? outcome.Items[0].RawHex
                : string.Join(" | ", outcome.Items.Select(static i => i.RawHex ?? string.Empty));
            return new BatchStepResult(
                step.Index, step.Name, "read", server.Name, Tag: null, req.StartAddress.ToString(),
                FormatFc(req.StartAddress.ReadFunctionCode), BatchStepStatus.Passed, durationMs,
                summaryVal, summaryHex, Units: null, Expected: null, Verified: null,
                ErrorCategory: null, Error: null,
                outcome.Items.Count == 1 ? summaryVal : $"{outcome.Items.Count} item(s)",
                outcome.Items, ExitSuccess);
        }

        // Bulk read: TagList or AllTags (coalesced per Target Server, skipping WO Tags).
        var targetTags = step.ReadKind == BatchReadKind.TagList
            ? step.TagList!
            : (step.TargetFilter is not null
                ? step.TargetFilter.Tags
                : _batch.Manifest.EnabledTags)
                .Where(static t => t.Definition.Access != TagAccess.Wo)
                .ToList();

        var orderedTagNames = targetTags.Select(static t => t.TagName).ToList();
        var itemsByTag = new Dictionary<string, ReadSampleItem>(StringComparer.OrdinalIgnoreCase);
        var resolvedByTag = targetTags.GroupBy(static t => t.TagName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);

        string? firstErrorCategory = null;
        string? firstErrorMessage = null;
        var firstErrorExitCode = ExitSuccess;

        foreach (var group in targetTags.GroupBy(static t => t.TargetServer.Name, StringComparer.OrdinalIgnoreCase))
        {
            var server = group.First().TargetServer;
            var groupTags = group.GroupBy(static t => t.TagName, StringComparer.OrdinalIgnoreCase)
                .Select(static g => g.First())
                .ToList();
            var connection = _connectionByTarget[server.Name];

            var pollSpecs = groupTags.Select(static t => PollTagSpec.FromTagDefinition(t.Definition, t.TagName)).ToList();
            var plan = new PollReadPlan(
                pollSpecs,
                new CoalescingOptions(server.CoalesceMaxGap, server.MaxRegistersPerRead, server.MaxCoilsPerRead));

            if (!IsConnectionActivelyPolled(connection) && !connection.IsOnline)
            {
                var offline = await connection.ReconnectImmediateAsync(cancellationToken).ConfigureAwait(false);
                if (offline is not null)
                {
                    firstErrorCategory ??= "TransportError";
                    firstErrorMessage ??= offline.Reason;
                    if (firstErrorExitCode == ExitSuccess)
                    {
                        firstErrorExitCode = ExitTransportError;
                    }

                    foreach (var rt in groupTags)
                    {
                        var bad = BuildBadSampleItem(server, rt, BuildTagReadRequest(rt), offline.Quality, offline.Reason);
                        itemsByTag[rt.TagName] = bad;
                        TryEnqueueCheckpointSample(rt, bad);
                    }

                    continue;
                }
            }

            var blockList = plan.Blocks.ToList();
            var failedOffline = false;
            ModbusConnectionOfflineEvent? offlineEvent = null;

            foreach (var block in blockList)
            {
                if (failedOffline && offlineEvent is not null)
                {
                    foreach (var spec in block.Tags)
                    {
                        var rt = resolvedByTag[spec.TagName!];
                        var bad = BuildBadSampleItem(server, rt, BuildTagReadRequest(rt), offlineEvent.Quality, offlineEvent.Reason);
                        itemsByTag[rt.TagName] = bad;
                        TryEnqueueCheckpointSample(rt, bad);
                    }

                    continue;
                }

                var blockOutcome = await ExecuteCoalescedBlockWithFallbackAsync(server, connection, plan, block, cancellationToken)
                    .ConfigureAwait(false);

                foreach (var item in blockOutcome.Items)
                {
                    if (item.Tag is not null)
                    {
                        itemsByTag[item.Tag] = item;
                        if (resolvedByTag.TryGetValue(item.Tag, out var rt))
                        {
                            TryEnqueueCheckpointSample(rt, item);
                        }
                    }
                }

                if (blockOutcome.FirstErrorExitCode != ExitSuccess)
                {
                    firstErrorCategory ??= blockOutcome.FirstErrorCategory;
                    firstErrorMessage ??= blockOutcome.FirstErrorMessage;
                    if (firstErrorExitCode == ExitSuccess)
                    {
                        firstErrorExitCode = blockOutcome.FirstErrorExitCode;
                    }

                    if (blockOutcome.WentOffline)
                    {
                        failedOffline = true;
                        offlineEvent = blockOutcome.OfflineEvent;
                    }
                }
            }
        }

        var orderedItems = new List<ReadSampleItem>(orderedTagNames.Count);
        foreach (var name in orderedTagNames)
        {
            if (itemsByTag.TryGetValue(name, out var item))
            {
                orderedItems.Add(item);
            }
        }

        var bulkDurationMs = RoundMs(_timeProvider.GetElapsedTime(startTicks));
        var targetSummary = step.TargetFilter?.Name
            ?? (targetTags.Select(static t => t.TargetServer.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
                ? targetTags[0].TargetServer.Name
                : "multi");

        if (firstErrorExitCode != ExitSuccess)
        {
            return new BatchStepResult(
                step.Index, step.Name, "read", targetSummary, Tag: null, Address: null, FunctionCode: null,
                BatchStepStatus.Failed, bulkDurationMs, Value: null, RawHex: null, Units: null,
                Expected: null, Verified: null, firstErrorCategory, firstErrorMessage,
                firstErrorMessage, orderedItems, firstErrorExitCode);
        }

        return new BatchStepResult(
            step.Index, step.Name, "read", targetSummary, Tag: null, Address: null, FunctionCode: null,
            BatchStepStatus.Passed, bulkDurationMs, Value: null, RawHex: null, Units: null,
            Expected: null, Verified: null, ErrorCategory: null, Error: null,
            $"{orderedItems.Count} tag(s) read", orderedItems, ExitSuccess);
    }

    private async Task<BatchStepResult> ExecuteWriteStepAsync(
        BatchWriteStep step,
        long startTicks,
        CancellationToken cancellationToken)
    {
        var server = step.TargetServer;
        var connection = _connectionByTarget[server.Name];
        var req = step.WriteRequest;
        var fcText = FormatFc(req.EffectiveFunctionCode);
        var valDisplay = req.RequestedValues is { Count: > 0 }
            ? string.Join(' ', req.RequestedValues.Select(static v => v.ToInvariantString()))
            : req.RequestedMaskText;

        if (!IsConnectionActivelyPolled(connection) && !connection.IsOnline)
        {
            var offline = await connection.ReconnectImmediateAsync(cancellationToken).ConfigureAwait(false);
            if (offline is not null)
            {
                if (step.ResolvedTag is not null)
                {
                    TryEnqueueWriteAudit(
                        step.ResolvedTag,
                        req,
                        req.EffectiveFunctionCode,
                        offline.Timestamp,
                        verified: null,
                        succeeded: false,
                        offline.Reason);
                }

                var offlineDuration = RoundMs(_timeProvider.GetElapsedTime(startTicks));
                return new BatchStepResult(
                    step.Index, step.Name, "write", server.Name, step.ResolvedTag?.TagName, req.Address.ToString(),
                    fcText, BatchStepStatus.Failed, offlineDuration, valDisplay, req.RawHex, req.Units,
                    Expected: null, Verified: null, "Offline", offline.Reason, offline.Reason, Items: null, ExitTransportError);
            }
        }

        var result = await RawWriteService.ExecuteOnConnectionAsync(
            req,
            connection,
            _telemetry,
            _logger,
            _redactor,
            _sessionId,
            cancellationToken).ConfigureAwait(false);

        if (result.Succeeded || result.OutcomeKind is RawWriteOutcomeKind.ModbusException or RawWriteOutcomeKind.VerifyMismatch)
        {
            connection.MarkOnline();
        }
        else if (result.OutcomeKind is RawWriteOutcomeKind.Timeout or RawWriteOutcomeKind.TransportError or RawWriteOutcomeKind.ProtocolError
            && !IsConnectionActivelyPolled(connection))
        {
            var dropQuality = result.OutcomeKind == RawWriteOutcomeKind.Timeout
                ? SampleQuality.BadTimeout
                : SampleQuality.BadDisconnected;
            await connection.DisconnectAndMarkOfflineAsync(
                dropQuality,
                result.ErrorMessage ?? result.OutcomeKind.ToString(),
                result.WriteDiagnostics?.SocketErrorCode,
                cancellationToken).ConfigureAwait(false);
        }

        if (step.ResolvedTag is not null)
        {
            TryEnqueueWriteAudit(step.ResolvedTag, req, result);
        }

        var durationMs = RoundMs(_timeProvider.GetElapsedTime(startTicks));
        var actualFcText = FormatFc(result.FunctionCode);
        if (result.Succeeded)
        {
            var detail = result.Verified == true
                ? $"{FormatValueWithUnits(valDisplay, req.Units)} (verified)"
                : FormatValueWithUnits(valDisplay, req.Units);
            return new BatchStepResult(
                step.Index, step.Name, "write", server.Name, step.ResolvedTag?.TagName, req.Address.ToString(),
                actualFcText, BatchStepStatus.Passed, durationMs, valDisplay, req.RawHex, req.Units,
                Expected: null, result.Verified, ErrorCategory: null, Error: null, detail, Items: null, ExitSuccess);
        }

        var exitCode = result.OutcomeKind switch
        {
            RawWriteOutcomeKind.VerifyMismatch => ExitAssertionMismatch,
            RawWriteOutcomeKind.ModbusException or RawWriteOutcomeKind.ProtocolError => ExitProtocolError,
            _ => ExitTransportError,
        };
        var errMsg = result.ErrorMessage is null ? result.OutcomeKind.ToString() : _redactor.Redact(result.ErrorMessage);
        return new BatchStepResult(
            step.Index, step.Name, "write", server.Name, step.ResolvedTag?.TagName, req.Address.ToString(),
            actualFcText, BatchStepStatus.Failed, durationMs, valDisplay, req.RawHex, req.Units,
            Expected: null, result.Verified, result.OutcomeKind.ToString(), errMsg, errMsg, Items: null, exitCode);
    }

    private async Task<BatchStepResult> ExecuteAssertStepAsync(
        BatchAssertStep step,
        long startTicks,
        CancellationToken cancellationToken)
    {
        var server = step.TargetServer;
        var req = step.ReadRequest;
        var fcText = FormatFc(req.StartAddress.ReadFunctionCode);
        var outcome = await ExecuteReadWithRetriesAsync(server, req, cancellationToken).ConfigureAwait(false);
        var durationMs = RoundMs(_timeProvider.GetElapsedTime(startTicks));

        if (!outcome.IsSuccess)
        {
            if (step.ResolvedTag is not null)
            {
                var bad = BuildBadSampleItem(server, step.ResolvedTag, req, outcome.Quality, outcome.ErrorMessage);
                TryEnqueueCheckpointSample(step.ResolvedTag, bad);
            }

            return new BatchStepResult(
                step.Index, step.Name, "assert", server.Name, step.ResolvedTag?.TagName, req.StartAddress.ToString(),
                fcText, BatchStepStatus.Failed, durationMs, Value: null, RawHex: null, req.Units,
                step.Condition.DisplayText, Verified: null, outcome.ErrorCategory, outcome.ErrorMessage,
                outcome.ErrorMessage, Items: null, outcome.ExitCode);
        }

        var item = outcome.Items[0];
        if (step.ResolvedTag is not null)
        {
            TryEnqueueCheckpointSample(step.ResolvedTag, item);
        }

        var eval = BatchConditionEvaluator.Evaluate(item.Value!.Value, step.Condition);
        if (eval.Matched)
        {
            return new BatchStepResult(
                step.Index, step.Name, "assert", server.Name, step.ResolvedTag?.TagName, item.Address,
                fcText, BatchStepStatus.Passed, durationMs, eval.ActualDisplay, item.RawHex, item.Units,
                step.Condition.DisplayText, Verified: null, ErrorCategory: null, Error: null,
                $"{eval.ActualDisplay} ({step.Condition.DisplayText})", Items: null, ExitSuccess);
        }

        return new BatchStepResult(
            step.Index, step.Name, "assert", server.Name, step.ResolvedTag?.TagName, item.Address,
            fcText, BatchStepStatus.Failed, durationMs, eval.ActualDisplay, item.RawHex, item.Units,
            step.Condition.DisplayText, Verified: null, "AssertionMismatch", eval.MismatchDetail,
            eval.MismatchDetail, Items: null, ExitAssertionMismatch);
    }

    private async Task<BatchStepResult> ExecuteWaitUntilStepAsync(
        BatchWaitUntilStep step,
        long startTicks,
        CancellationToken cancellationToken)
    {
        var server = step.TargetServer;
        var req = step.ReadRequest;
        var fcText = FormatFc(req.StartAddress.ReadFunctionCode);
        var useSubscriber = step.ResolvedTag is not null
            && step.IntervalMs is null
            && IsTargetPolling(server.Name);

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(step.TimeoutMs), _timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        if (useSubscriber)
        {
            return await ExecuteWaitUntilSubscriberAsync(step, startTicks, fcText, timeoutCts, linkedCts.Token, cancellationToken)
                .ConfigureAwait(false);
        }

        var interval = TimeSpan.FromMilliseconds(step.IntervalMs ?? DefaultWaitIntervalMs);
        ReadSampleItem? lastGoodItem = null;
        string? lastMismatch = null;

        while (true)
        {
            if (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                break;
            }

            SingleReadOutcome outcome;
            try
            {
                outcome = await ExecuteReadWithRetriesAsync(server, req, linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (!outcome.IsSuccess)
            {
                // On-demand comms failure / retry exhaustion / non-retryable Modbus exception fails immediately (spec §9.3).
                var failDuration = RoundMs(_timeProvider.GetElapsedTime(startTicks));
                if (step.ResolvedTag is not null)
                {
                    var bad = BuildBadSampleItem(server, step.ResolvedTag, req, outcome.Quality, outcome.ErrorMessage);
                    TryEnqueueCheckpointSample(step.ResolvedTag, bad);
                }

                return new BatchStepResult(
                    step.Index, step.Name, "wait_until", server.Name, step.ResolvedTag?.TagName, req.StartAddress.ToString(),
                    fcText, BatchStepStatus.Failed, failDuration, Value: null, RawHex: null, req.Units,
                    step.Condition.DisplayText, Verified: null, outcome.ErrorCategory, outcome.ErrorMessage,
                    outcome.ErrorMessage, Items: null, outcome.ExitCode);
            }

            var item = outcome.Items[0];
            lastGoodItem = item;
            var eval = BatchConditionEvaluator.Evaluate(item.Value!.Value, step.Condition);
            if (eval.Matched)
            {
                var passDuration = RoundMs(_timeProvider.GetElapsedTime(startTicks));
                if (step.ResolvedTag is not null)
                {
                    TryEnqueueCheckpointSample(step.ResolvedTag, item);
                }

                return new BatchStepResult(
                    step.Index, step.Name, "wait_until", server.Name, step.ResolvedTag?.TagName, item.Address,
                    fcText, BatchStepStatus.Passed, passDuration, eval.ActualDisplay, item.RawHex, item.Units,
                    step.Condition.DisplayText, Verified: null, ErrorCategory: null, Error: null,
                    $"{eval.ActualDisplay} ({step.Condition.DisplayText})", Items: null, ExitSuccess);
            }

            lastMismatch = eval.MismatchDetail;

            try
            {
                await Task.Delay(interval, _timeProvider, linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        // Timed out waiting for condition to become true (exit 5).
        var timeoutDuration = RoundMs(_timeProvider.GetElapsedTime(startTicks));
        if (step.ResolvedTag is not null && lastGoodItem is not null)
        {
            TryEnqueueCheckpointSample(step.ResolvedTag, lastGoodItem);
        }

        var lastVal = lastGoodItem?.Value?.ToInvariantString();
        var errText = lastMismatch is not null
            ? $"wait_until timed out after {step.TimeoutMs} ms. Last: {lastMismatch}"
            : $"wait_until timed out after {step.TimeoutMs} ms waiting for {step.Condition.DisplayText}.";
        return new BatchStepResult(
            step.Index, step.Name, "wait_until", server.Name, step.ResolvedTag?.TagName, req.StartAddress.ToString(),
            fcText, BatchStepStatus.Failed, timeoutDuration, lastVal, lastGoodItem?.RawHex, req.Units,
            step.Condition.DisplayText, Verified: null, "WaitTimeout", errText, errText, Items: null, ExitAssertionMismatch);
    }

    private async Task<BatchStepResult> ExecuteWaitUntilSubscriberAsync(
        BatchWaitUntilStep step,
        long startTicks,
        string fcText,
        CancellationTokenSource timeoutCts,
        CancellationToken linkedCt,
        CancellationToken outerCt)
    {
        var tagName = step.ResolvedTag!.TagName;
        var channel = Channel.CreateBounded<SessionPollEvent>(new BoundedChannelOptions(SubscriberChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

        // Register BEFORE reading cache so no poll update can race between check and subscribe.
        lock (_subscriberLock)
        {
            _waitSubscribers.Add(channel);
        }

        ReadSampleItem? lastGoodItem = null;
        string? lastMismatch = null;

        try
        {
            if (_latestPolledSamplesByTag.TryGetValue(tagName, out var cached)
                && cached.Quality == SampleQuality.Good
                && cached.Value is not null)
            {
                lastGoodItem = cached;
                var cachedEval = BatchConditionEvaluator.Evaluate(cached.Value.Value, step.Condition);
                if (cachedEval.Matched)
                {
                    var passMs = RoundMs(_timeProvider.GetElapsedTime(startTicks));
                    // Subscriber mode relies on the poller's tag_samples row (no duplicate insert).
                    return new BatchStepResult(
                        step.Index, step.Name, "wait_until", step.TargetServer.Name, tagName, cached.Address,
                        fcText, BatchStepStatus.Passed, passMs, cachedEval.ActualDisplay, cached.RawHex, cached.Units,
                        step.Condition.DisplayText, Verified: null, ErrorCategory: null, Error: null,
                        $"{cachedEval.ActualDisplay} (subscribed)", Items: null, ExitSuccess);
                }

                lastMismatch = cachedEval.MismatchDetail;
            }

            try
            {
                await foreach (var ev in channel.Reader.ReadAllAsync(linkedCt).ConfigureAwait(false))
                {
                    if (!string.Equals(ev.TargetServerName, step.TargetServer.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    foreach (var sample in ev.Cycle.Samples)
                    {
                        if (!string.Equals(sample.Tag, tagName, StringComparison.OrdinalIgnoreCase)
                            || sample.Quality != SampleQuality.Good
                            || sample.Value is null)
                        {
                            continue;
                        }

                        lastGoodItem = sample;
                        var eval = BatchConditionEvaluator.Evaluate(sample.Value.Value, step.Condition);
                        if (eval.Matched)
                        {
                            var passMs = RoundMs(_timeProvider.GetElapsedTime(startTicks));
                            return new BatchStepResult(
                                step.Index, step.Name, "wait_until", step.TargetServer.Name, tagName, sample.Address,
                                fcText, BatchStepStatus.Passed, passMs, eval.ActualDisplay, sample.RawHex, sample.Units,
                                step.Condition.DisplayText, Verified: null, ErrorCategory: null, Error: null,
                                $"{eval.ActualDisplay} (subscribed)", Items: null, ExitSuccess);
                        }

                        lastMismatch = eval.MismatchDetail;
                    }
                }
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !outerCt.IsCancellationRequested)
            {
            }
        }
        finally
        {
            lock (_subscriberLock)
            {
                _waitSubscribers.Remove(channel);
            }

            channel.Writer.TryComplete();
        }

        var timeoutMs = RoundMs(_timeProvider.GetElapsedTime(startTicks));
        var errText = lastMismatch is not null
            ? $"wait_until timed out after {step.TimeoutMs} ms. Last: {lastMismatch}"
            : $"wait_until timed out after {step.TimeoutMs} ms waiting for {step.Condition.DisplayText}.";
        return new BatchStepResult(
            step.Index, step.Name, "wait_until", step.TargetServer.Name, tagName, step.ReadRequest.StartAddress.ToString(),
            fcText, BatchStepStatus.Failed, timeoutMs, lastGoodItem?.Value?.ToInvariantString(), lastGoodItem?.RawHex,
            step.ReadRequest.Units, step.Condition.DisplayText, Verified: null, "WaitTimeout", errText, errText,
            Items: null, ExitAssertionMismatch);
    }

    private async Task<BatchStepResult> ExecuteDelayStepAsync(
        BatchDelayStep step,
        long startTicks,
        CancellationToken cancellationToken)
    {
        if (step.DurationMs > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(step.DurationMs), _timeProvider, cancellationToken).ConfigureAwait(false);
        }

        var durationMs = RoundMs(_timeProvider.GetElapsedTime(startTicks));
        return new BatchStepResult(
            step.Index, step.Name, "delay", Target: null, Tag: null, Address: null, FunctionCode: null,
            BatchStepStatus.Passed, durationMs, Value: null, RawHex: null, Units: null,
            Expected: null, Verified: null, ErrorCategory: null, Error: null,
            $"{step.DurationMs.ToString(CultureInfo.InvariantCulture)} ms", Items: null, ExitSuccess);
    }

    private async Task<BatchStepResult> ExecuteStartPollingStepAsync(
        BatchStartPollingStep step,
        long startTicks,
        Activity? batchRunActivity,
        Func<SessionPollEvent, Task>? onPollCycle,
        CancellationToken cancellationToken)
    {
        var targets = step.Targets.Count > 0 ? step.Targets : _batch.Manifest.EnabledTargetServers;
        var started = await StartPollingTargetsAsync(targets, batchRunActivity, onPollCycle, cancellationToken).ConfigureAwait(false);
        var durationMs = RoundMs(_timeProvider.GetElapsedTime(startTicks));
        var targetLabel = step.Targets.Count == 1 ? step.Targets[0].Name : (step.Targets.Count == 0 ? "all" : string.Join(',', step.Targets.Select(static t => t.Name)));
        return new BatchStepResult(
            step.Index, step.Name, "start_polling", targetLabel, Tag: null, Address: null, FunctionCode: null,
            BatchStepStatus.Passed, durationMs, Value: null, RawHex: null, Units: null,
            Expected: null, Verified: null, ErrorCategory: null, Error: null,
            $"started {started} poller(s)", Items: null, ExitSuccess);
    }

    private async Task<BatchStepResult> ExecuteStopPollingStepAsync(
        BatchStopPollingStep step,
        long startTicks)
    {
        var targets = step.Targets.Count > 0 ? step.Targets : _batch.Manifest.EnabledTargetServers;
        var stopped = await StopPollingTargetsAsync(targets).ConfigureAwait(false);
        var durationMs = RoundMs(_timeProvider.GetElapsedTime(startTicks));
        var targetLabel = step.Targets.Count == 1 ? step.Targets[0].Name : (step.Targets.Count == 0 ? "all" : string.Join(',', step.Targets.Select(static t => t.Name)));
        return new BatchStepResult(
            step.Index, step.Name, "stop_polling", targetLabel, Tag: null, Address: null, FunctionCode: null,
            BatchStepStatus.Passed, durationMs, Value: null, RawHex: null, Units: null,
            Expected: null, Verified: null, ErrorCategory: null, Error: null,
            $"stopped {stopped} poller(s)", Items: null, ExitSuccess);
    }

    private Task<int> StartPollingTargetsAsync(
        IReadOnlyList<TargetServerConfig> targets,
        Activity? batchRunActivity,
        Func<SessionPollEvent, Task>? onPollCycle,
        CancellationToken outerCancellationToken)
    {
        var startedCount = 0;
        var previousActivity = Activity.Current;
        try
        {
            // Ensure background modbus.poll_cycle spans parent under batch.run rather than batch.step (spec §10.2).
            Activity.Current = batchRunActivity;

            foreach (var server in targets)
            {
                if (_activePollers.ContainsKey(server.Name))
                {
                    IpsLogMessages.BatchPollingAlreadyActive(_logger, server.Name);
                    continue;
                }

                var poller = _pollerByTarget[server.Name];
                if (poller.Plan.AllMonitoredTags.Count == 0)
                {
                    IpsLogMessages.BatchPollingSkippedNoReadableTags(_logger, server.Name);
                    continue;
                }

                var pollerCts = CancellationTokenSource.CreateLinkedTokenSource(outerCancellationToken);
                var task = Task.Run(async () =>
                {
                    try
                    {
                        await poller.RunAsync(
                            cycle => HandleBackgroundPollCycleAsync(server.Name, cycle, onPollCycle),
                            pollerCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (pollerCts.IsCancellationRequested)
                    {
                    }
                }, CancellationToken.None);

                _activePollers[server.Name] = new ActivePollerState(pollerCts, task);
                startedCount++;
            }
        }
        finally
        {
            Activity.Current = previousActivity;
        }

        return Task.FromResult(startedCount);
    }

    private async Task<int> StopPollingTargetsAsync(IReadOnlyList<TargetServerConfig> targets)
    {
        var toStop = new List<ActivePollerState>();
        foreach (var server in targets)
        {
            if (_activePollers.Remove(server.Name, out var state))
            {
                toStop.Add(state);
            }
        }

        foreach (var state in toStop)
        {
            await state.Cts.CancelAsync().ConfigureAwait(false);
        }

        foreach (var state in toStop)
        {
            try
            {
                await state.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                state.Cts.Dispose();
            }
        }

        return toStop.Count;
    }

    private async Task HandleBackgroundPollCycleAsync(
        string targetServerName,
        PollCycleEvent cycle,
        Func<SessionPollEvent, Task>? onPollCycle)
    {
        var ev = new SessionPollEvent(targetServerName, cycle);
        foreach (var sample in cycle.Samples)
        {
            if (!string.IsNullOrEmpty(sample.Tag))
            {
                _latestPolledSamplesByTag[sample.Tag] = sample;
            }
        }

        lock (_subscriberLock)
        {
            foreach (var sub in _waitSubscribers)
            {
                sub.Writer.TryWrite(ev);
            }
        }

        if (_historyWriter is not null && _historyFilter is not null)
        {
            var records = _historyFilter.Filter(cycle.Samples);
            for (var i = 0; i < records.Count; i++)
            {
                _historyWriter.TryEnqueueSample(records[i]);
            }
        }

        if (onPollCycle is not null)
        {
            await onPollCycle(ev).ConfigureAwait(false);
        }
    }

    private async Task<SingleReadOutcome> ExecuteReadWithRetriesAsync(
        TargetServerConfig server,
        RawReadRequest req,
        CancellationToken cancellationToken)
    {
        var connection = _connectionByTarget[server.Name];
        if (!IsConnectionActivelyPolled(connection) && !connection.IsOnline)
        {
            var offline = await connection.ReconnectImmediateAsync(cancellationToken).ConfigureAwait(false);
            if (offline is not null)
            {
                return SingleReadOutcome.Fail(offline.Quality, "Offline", offline.Reason, ExitTransportError);
            }
        }

        var maxAttempts = 1 + server.PollRetries;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var result = await RawReadService.ExecuteOnConnectionAsync(
                req,
                connection,
                _sessionId,
                server.Name,
                cancellationToken).ConfigureAwait(false);

            if (result.IsSuccess)
            {
                connection.MarkOnline();
                return SingleReadOutcome.Success(result.Items);
            }

            if (result.OutcomeKind == ModbusOutcomeKind.ModbusException && result.Diagnostics.ExceptionCode is { } exCode)
            {
                connection.MarkOnline();
                if (IsTransientModbusException(exCode) && attempt < maxAttempts)
                {
                    _telemetry?.RecordRetry(server.ToTcpConnectionOptions().TargetDisplay, server.UnitId, req.StartAddress.ReadFunctionCode);
                    continue;
                }

                return SingleReadOutcome.Fail(
                    SampleQuality.BadModbusException,
                    "ModbusException",
                    ModbusExceptionCodes.Format(exCode),
                    ExitProtocolError);
            }

            if (attempt < maxAttempts)
            {
                _telemetry?.RecordRetry(server.ToTcpConnectionOptions().TargetDisplay, server.UnitId, req.StartAddress.ReadFunctionCode);
                if (!IsConnectionActivelyPolled(connection))
                {
                    await connection.DisconnectAndMarkOfflineAsync(
                        result.OutcomeKind == ModbusOutcomeKind.Timeout ? SampleQuality.BadTimeout : SampleQuality.BadDisconnected,
                        result.ErrorMessage ?? result.OutcomeKind.ToString(),
                        result.Diagnostics.SocketErrorCode,
                        cancellationToken).ConfigureAwait(false);
                    var retryOffline = await connection.ReconnectImmediateAsync(cancellationToken).ConfigureAwait(false);
                    if (retryOffline is null)
                    {
                        continue;
                    }

                    return SingleReadOutcome.Fail(retryOffline.Quality, "Offline", retryOffline.Reason, ExitTransportError);
                }

                if (connection.TryGetOfflineEvent(out var offlineEvt) && offlineEvt is not null)
                {
                    return SingleReadOutcome.Fail(offlineEvt.Quality, "Offline", offlineEvt.Reason, ExitTransportError);
                }

                continue;
            }

            var quality = result.OutcomeKind == ModbusOutcomeKind.Timeout
                ? SampleQuality.BadTimeout
                : SampleQuality.BadDisconnected;
            var exitCode = result.OutcomeKind == ModbusOutcomeKind.ProtocolError
                ? ExitProtocolError
                : ExitTransportError;
            var errorMsg = result.ErrorMessage ?? result.OutcomeKind.ToString();

            if (!IsConnectionActivelyPolled(connection))
            {
                await connection.DisconnectAndMarkOfflineAsync(quality, errorMsg, result.Diagnostics.SocketErrorCode, cancellationToken)
                    .ConfigureAwait(false);
            }

            return SingleReadOutcome.Fail(quality, result.OutcomeKind.ToString(), errorMsg, exitCode);
        }

        throw new InvalidOperationException("Unreachable retry termination.");
    }

    private async Task<BlockReadOutcome> ExecuteCoalescedBlockWithFallbackAsync(
        TargetServerConfig server,
        ManagedModbusConnection connection,
        PollReadPlan plan,
        PollReadBlock block,
        CancellationToken cancellationToken)
    {
        var items = new List<ReadSampleItem>();
        var attemptOutcome = await ExecuteCoalescedBlockWithRetriesAsync(server, connection, block, items, cancellationToken)
            .ConfigureAwait(false);

        if (attemptOutcome.NeedsSplit)
        {
            var splitBlocks = plan.SplitBlockOnIllegalDataAddress(block);
            var tagList = string.Join(", ", block.Tags.Select(static t => t.DisplayName));
            IpsLogMessages.ModbusPollFallback(_logger, server.Name, block.BlockId, block.AddressRangeDisplay, tagList);

            string? firstCat = null;
            string? firstMsg = null;
            var firstExit = ExitSuccess;
            ModbusConnectionOfflineEvent? offlineEvt = null;

            foreach (var splitBlock in splitBlocks)
            {
                if (offlineEvt is not null)
                {
                    foreach (var spec in splitBlock.Tags)
                    {
                        items.Add(BuildBadSpecItem(server, spec, _timeProvider.GetUtcNow(), offlineEvt.Quality, offlineEvt.Reason));
                    }

                    continue;
                }

                var splitRes = await ExecuteCoalescedBlockWithRetriesAsync(server, connection, splitBlock, items, cancellationToken)
                    .ConfigureAwait(false);
                if (splitRes.FirstErrorExitCode != ExitSuccess)
                {
                    firstCat ??= splitRes.FirstErrorCategory;
                    firstMsg ??= splitRes.FirstErrorMessage;
                    if (firstExit == ExitSuccess)
                    {
                        firstExit = splitRes.FirstErrorExitCode;
                    }

                    if (splitRes.WentOffline)
                    {
                        offlineEvt = splitRes.OfflineEvent;
                    }
                }
            }

            return new BlockReadOutcome(items, NeedsSplit: false, offlineEvt is not null, offlineEvt, firstCat, firstMsg, firstExit);
        }

        return new BlockReadOutcome(
            items,
            NeedsSplit: false,
            attemptOutcome.WentOffline,
            attemptOutcome.OfflineEvent,
            attemptOutcome.FirstErrorCategory,
            attemptOutcome.FirstErrorMessage,
            attemptOutcome.FirstErrorExitCode);
    }

    private async Task<BlockReadOutcome> ExecuteCoalescedBlockWithRetriesAsync(
        TargetServerConfig server,
        ManagedModbusConnection connection,
        PollReadBlock block,
        List<ReadSampleItem> output,
        CancellationToken cancellationToken)
    {
        var maxAttempts = 1 + server.PollRetries;
        var timeout = TimeSpan.FromMilliseconds(server.PollTimeoutMs);
        var fc = block.ReadFunctionCode;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var isBitArea = block.Area is ModbusArea.Coil or ModbusArea.DiscreteInput;
            var txOutcome = await connection.ExecuteHighPriorityAsync(
                async (rawTransport, ct) =>
                {
                    var client = new ModbusClient(rawTransport, new ModbusClientOptions(ReadOnly: true), _timeProvider);
                    if (isBitArea)
                    {
                        var bitsRes = block.Area == ModbusArea.Coil
                            ? await client.ReadCoilsAsync(server.UnitId, block.StartOffset, block.Quantity, timeout, ct).ConfigureAwait(false)
                            : await client.ReadDiscreteInputsAsync(server.UnitId, block.StartOffset, block.Quantity, timeout, ct).ConfigureAwait(false);
                        return (bitsRes.Kind, bitsRes.ExceptionCode, bitsRes.ErrorMessage, bitsRes.Diagnostics, Bits: bitsRes.Value, Regs: (ushort[]?)null);
                    }

                    var regsRes = block.Area == ModbusArea.HoldingRegister
                        ? await client.ReadHoldingRegistersAsync(server.UnitId, block.StartOffset, block.Quantity, timeout, ct).ConfigureAwait(false)
                        : await client.ReadInputRegistersAsync(server.UnitId, block.StartOffset, block.Quantity, timeout, ct).ConfigureAwait(false);
                    return (regsRes.Kind, regsRes.ExceptionCode, regsRes.ErrorMessage, regsRes.Diagnostics, Bits: (bool[]?)null, Regs: regsRes.Value);
                },
                cancellationToken).ConfigureAwait(false);

            if (txOutcome.Kind == ModbusOutcomeKind.Success)
            {
                connection.MarkOnline();
                if (isBitArea)
                {
                    DecodeBitBlock(server, block, txOutcome.Bits!, txOutcome.Diagnostics.RxTimestamp, output);
                }
                else
                {
                    DecodeRegisterBlock(server, block, txOutcome.Regs!, txOutcome.Diagnostics.RxTimestamp, output);
                }

                return BlockReadOutcome.Ok();
            }

            if (txOutcome.Kind == ModbusOutcomeKind.ModbusException && txOutcome.ExceptionCode is { } exCode)
            {
                connection.MarkOnline();
                if (exCode == ModbusExceptionCode.IllegalDataAddress && block.CanSplitOnIllegalDataAddress)
                {
                    return new BlockReadOutcome([], NeedsSplit: true, WentOffline: false, null, null, null, ExitSuccess);
                }

                if (IsTransientModbusException(exCode) && attempt < maxAttempts)
                {
                    _telemetry?.RecordRetry(server.ToTcpConnectionOptions().TargetDisplay, server.UnitId, fc);
                    continue;
                }

                var detail = ModbusExceptionCodes.Format(exCode);
                foreach (var spec in block.Tags)
                {
                    output.Add(BuildBadSpecItem(server, spec, txOutcome.Diagnostics.RxTimestamp, SampleQuality.BadModbusException, detail));
                }

                return new BlockReadOutcome([], NeedsSplit: false, WentOffline: false, null, "ModbusException", detail, ExitProtocolError);
            }

            if (attempt < maxAttempts)
            {
                _telemetry?.RecordRetry(server.ToTcpConnectionOptions().TargetDisplay, server.UnitId, fc);
                continue;
            }

            var quality = txOutcome.Kind == ModbusOutcomeKind.Timeout
                ? SampleQuality.BadTimeout
                : SampleQuality.BadDisconnected;
            var reason = txOutcome.ErrorMessage ?? txOutcome.Kind.ToString();
            var exitCode = txOutcome.Kind == ModbusOutcomeKind.ProtocolError ? ExitProtocolError : ExitTransportError;
            ModbusConnectionOfflineEvent? offlineEvt = null;
            if (!IsConnectionActivelyPolled(connection))
            {
                offlineEvt = await connection.DisconnectAndMarkOfflineAsync(quality, reason, txOutcome.Diagnostics.SocketErrorCode, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                offlineEvt = connection.MarkOffline(quality, reason, txOutcome.Diagnostics.SocketErrorCode);
            }

            foreach (var spec in block.Tags)
            {
                output.Add(BuildBadSpecItem(server, spec, txOutcome.Diagnostics.RxTimestamp, quality, reason));
            }

            return new BlockReadOutcome([], NeedsSplit: false, WentOffline: true, offlineEvt, txOutcome.Kind.ToString(), reason, exitCode);
        }

        throw new InvalidOperationException("Unreachable retry termination.");
    }

    private void DecodeBitBlock(
        TargetServerConfig server,
        PollReadBlock block,
        bool[] bits,
        DateTimeOffset timestamp,
        List<ReadSampleItem> output)
    {
        foreach (var tag in block.Tags)
        {
            var rel = tag.Address.Offset - block.StartOffset;
            var bit = bits[rel];
            output.Add(new ReadSampleItem(
                timestamp, _sessionId, server.Name, server.UnitId, tag.TagName, tag.Address.ToString(),
                RawReadService.ToCanonicalDataTypeToken(tag.DataType), RegisterWireCodec.FormatCoilRawHex(bit),
                ModbusValueDecoder.DecodeBit(bit), tag.Units, SampleQuality.Good, QualityDetail: null));
        }
    }

    private void DecodeRegisterBlock(
        TargetServerConfig server,
        PollReadBlock block,
        ushort[] registers,
        DateTimeOffset timestamp,
        List<ReadSampleItem> output)
    {
        foreach (var tag in block.Tags)
        {
            var rel = tag.Address.Offset - block.StartOffset;
            var slice = registers.AsSpan(rel, tag.ElementWidth);
            try
            {
                var decoded = ModbusValueDecoder.DecodeRegisters(slice, tag.DataType, tag.Endianness, tag.Scale, tag.Address.BitIndex);
                output.Add(new ReadSampleItem(
                    timestamp, _sessionId, server.Name, server.UnitId, tag.TagName, tag.Address.ToString(),
                    RawReadService.ToCanonicalDataTypeToken(tag.DataType), RegisterWireCodec.FormatRawHex(slice),
                    decoded, tag.Units, SampleQuality.Good, QualityDetail: null));
            }
            catch (Exception ex) when (ex is ArgumentException or OverflowException or FormatException or InvalidOperationException)
            {
                output.Add(BuildBadSpecItem(server, tag, timestamp, SampleQuality.BadDecodeError, ex.Message));
            }
        }
    }

    private void TryEnqueueCheckpointSample(ResolvedTag resolvedTag, ReadSampleItem item)
    {
        if (_historyWriter is null || _sessionGuid is null || _tagCatalog is null)
        {
            return;
        }

        if (!resolvedTag.TargetServer.EnableTagHistory || resolvedTag.Definition.HistoryMode == HistoryMode.None)
        {
            return;
        }

        if (!_tagCatalog.ByTagName.TryGetValue(resolvedTag.TagName, out var binding))
        {
            return;
        }

        var (valDouble, valInt, valNumeric, valBool) = TagSampleValueMapper.Map(
            resolvedTag.Definition.DataType,
            item.Quality,
            item.Value);
        var record = new TagSampleRecord(
            item.Timestamp.ToUniversalTime(),
            _sessionGuid.Value,
            binding.Record.TagId,
            item.Quality,
            item.QualityDetail,
            valDouble,
            valInt,
            valNumeric,
            valBool);
        _historyWriter.TryEnqueueSample(record);
    }

    private void TryEnqueueWriteAudit(ResolvedTag resolvedTag, RawWriteRequest request, RawWriteResult result)
    {
        if (result.OutcomeKind == RawWriteOutcomeKind.PolicyBlocked)
        {
            return;
        }

        TryEnqueueWriteAudit(
            resolvedTag,
            request,
            result.FunctionCode,
            result.Timestamp != default ? result.Timestamp : _timeProvider.GetUtcNow(),
            result.Verified,
            result.Succeeded,
            result.ErrorMessage);
    }

    private void TryEnqueueWriteAudit(
        ResolvedTag resolvedTag,
        RawWriteRequest request,
        ModbusFunctionCode functionCode,
        DateTimeOffset timestamp,
        bool? verified,
        bool succeeded,
        string? errorMessage)
    {
        if (_historyWriter is null || _sessionGuid is null || _tagCatalog is null)
        {
            return;
        }

        if (!_tagCatalog.ByTagName.TryGetValue(resolvedTag.TagName, out var binding))
        {
            return;
        }

        var requestedValue = request.RequestedValues is { Count: > 0 }
            ? string.Join(' ', request.RequestedValues.Select(static v => v.ToInvariantString()))
            : request.RequestedMaskText ?? request.RawHex;
        var errorDetail = errorMessage is null ? null : _redactor.Redact(errorMessage);

        _historyWriter.TryEnqueueWriteAudit(new WriteAuditRecord(
            UuidV7.NewGuid(_timeProvider),
            timestamp.ToUniversalTime(),
            _sessionGuid.Value,
            binding.Record.TagId,
            requestedValue,
            (short)(byte)functionCode,
            verified,
            succeeded,
            errorDetail));
    }

    private async Task AppendSkippedStepsAsync(
        int startIndex,
        List<BatchStepResult> stepResults,
        Func<BatchStepResult, Task>? onStepCompleted)
    {
        for (var j = startIndex; j < _batch.Steps.Count; j++)
        {
            var remaining = _batch.Steps[j];
            var (target, tag) = GetStepTelemetryLabels(remaining);
            var skipped = new BatchStepResult(
                remaining.Index,
                remaining.Name,
                BatchTokens.ToOpToken(remaining.Op),
                target,
                tag,
                Address: null,
                FunctionCode: null,
                BatchStepStatus.Skipped,
                DurationMs: 0.0,
                Value: null,
                RawHex: null,
                Units: null,
                Expected: null,
                Verified: null,
                ErrorCategory: null,
                Error: null,
                Detail: "skipped",
                Items: null,
                ExitCode: ExitSuccess);
            stepResults.Add(skipped);
            if (onStepCompleted is not null)
            {
                await onStepCompleted(skipped).ConfigureAwait(false);
            }
        }
    }

    private static RawReadRequest BuildTagReadRequest(ResolvedTag resolved)
    {
        var server = resolved.TargetServer;
        var def = resolved.Definition;
        var quantity = def.Address.Area is ModbusArea.Coil or ModbusArea.DiscreteInput || def.Address.BitIndex is not null
            ? (ushort)1
            : RegisterWireCodec.GetRegisterWidth(def.DataType);
        return new RawReadRequest(
            server.ToTcpConnectionOptions(),
            server.UnitId,
            def.Address,
            quantity,
            def.DataType,
            def.Endianness,
            def.Scale,
            TimeSpan.FromMilliseconds(server.PollTimeoutMs),
            Tag: resolved.TagName,
            Units: def.Units);
    }

    private ReadSampleItem BuildBadSampleItem(
        TargetServerConfig server,
        ResolvedTag resolved,
        RawReadRequest req,
        SampleQuality quality,
        string? detail) =>
        new(
            _timeProvider.GetUtcNow(),
            _sessionId,
            server.Name,
            server.UnitId,
            resolved.TagName,
            req.StartAddress.ToString(),
            RawReadService.ToCanonicalDataTypeToken(req.DataType),
            RawHex: null,
            Value: null,
            req.Units,
            quality,
            detail);

    private ReadSampleItem BuildBadSpecItem(
        TargetServerConfig server,
        PollTagSpec spec,
        DateTimeOffset timestamp,
        SampleQuality quality,
        string? detail) =>
        new(
            timestamp,
            _sessionId,
            server.Name,
            server.UnitId,
            spec.TagName,
            spec.Address.ToString(),
            RawReadService.ToCanonicalDataTypeToken(spec.DataType),
            RawHex: null,
            Value: null,
            spec.Units,
            quality,
            detail);

    private static (string? Target, string? Tag) GetStepTelemetryLabels(BatchStep step) => step switch
    {
        BatchReadStep r => r.ReadKind switch
        {
            BatchReadKind.SingleTag => (r.SingleTag!.TargetServer.Name, r.SingleTag.TagName),
            BatchReadKind.Raw => (r.RawTarget!.Name, null),
            BatchReadKind.AllTags => (r.TargetFilter?.Name ?? "all", null),
            _ => ("multi", null),
        },
        BatchWriteStep w => (w.TargetServer.Name, w.ResolvedTag?.TagName),
        BatchAssertStep a => (a.TargetServer.Name, a.ResolvedTag?.TagName),
        BatchWaitUntilStep w => (w.TargetServer.Name, w.ResolvedTag?.TagName),
        BatchStartPollingStep sp => (sp.Targets.Count == 1 ? sp.Targets[0].Name : "all", null),
        BatchStopPollingStep st => (st.Targets.Count == 1 ? st.Targets[0].Name : "all", null),
        _ => (null, null),
    };

    private static BatchStepResult DescribePlannedStep(BatchStep step) => step switch
    {
        BatchReadStep r => r.ReadKind switch
        {
            BatchReadKind.SingleTag => new BatchStepResult(
                r.Index, r.Name, "read", r.SingleTag!.TargetServer.Name, r.SingleTag.TagName,
                r.SingleTag.Definition.Address.ToString(), FormatFc(r.SingleTag.Definition.Address.ReadFunctionCode),
                BatchStepStatus.Planned, 0, null, null, r.SingleTag.Definition.Units, null, null, null, null,
                r.SingleTag.TagName, null, ExitSuccess),
            BatchReadKind.TagList => new BatchStepResult(
                r.Index, r.Name, "read", "multi", null, null, null,
                BatchStepStatus.Planned, 0, null, null, null, null, null, null, null,
                $"{r.TagList!.Count} tag(s): {string.Join(", ", r.TagList.Select(static t => t.TagName))}", null, ExitSuccess),
            BatchReadKind.AllTags => new BatchStepResult(
                r.Index, r.Name, "read", r.TargetFilter?.Name ?? "all", null, null, null,
                BatchStepStatus.Planned, 0, null, null, null, null, null, null, null,
                r.TargetFilter is not null ? $"all readable tags on {r.TargetFilter.Name}" : "all readable tags", null, ExitSuccess),
            _ => new BatchStepResult(
                r.Index, r.Name, "read", r.RawTarget!.Name, null, r.RawRequest!.StartAddress.ToString(),
                FormatFc(r.RawRequest.StartAddress.ReadFunctionCode), BatchStepStatus.Planned, 0, null, null, null,
                null, null, null, null, $"{r.RawRequest.StartAddress} x{r.RawRequest.Quantity}", null, ExitSuccess),
        },
        BatchWriteStep w => new BatchStepResult(
            w.Index, w.Name, "write", w.TargetServer.Name, w.ResolvedTag?.TagName, w.WriteRequest.Address.ToString(),
            FormatFc(w.WriteRequest.EffectiveFunctionCode), BatchStepStatus.Planned, 0,
            w.WriteRequest.RequestedValues is { Count: > 0 }
                ? string.Join(' ', w.WriteRequest.RequestedValues.Select(static v => v.ToInvariantString()))
                : w.WriteRequest.RequestedMaskText,
            w.WriteRequest.RawHex, w.WriteRequest.Units, null, w.WriteRequest.Verify ? true : null, null, null,
            $"{w.WriteRequest.RawHex}{(w.WriteRequest.Verify ? " (verify)" : string.Empty)}", null, ExitSuccess),
        BatchAssertStep a => new BatchStepResult(
            a.Index, a.Name, "assert", a.TargetServer.Name, a.ResolvedTag?.TagName, a.ReadRequest.StartAddress.ToString(),
            FormatFc(a.ReadRequest.StartAddress.ReadFunctionCode), BatchStepStatus.Planned, 0, null, null, a.ReadRequest.Units,
            a.Condition.DisplayText, null, null, null, a.Condition.DisplayText, null, ExitSuccess),
        BatchWaitUntilStep w => new BatchStepResult(
            w.Index, w.Name, "wait_until", w.TargetServer.Name, w.ResolvedTag?.TagName, w.ReadRequest.StartAddress.ToString(),
            FormatFc(w.ReadRequest.StartAddress.ReadFunctionCode), BatchStepStatus.Planned, 0, null, null, w.ReadRequest.Units,
            w.Condition.DisplayText, null, null, null,
            $"{w.Condition.DisplayText} (timeout {w.TimeoutMs}ms{(w.IntervalMs is { } iv ? $", interval {iv}ms" : ", auto")})", null, ExitSuccess),
        BatchDelayStep d => new BatchStepResult(
            d.Index, d.Name, "delay", null, null, null, null,
            BatchStepStatus.Planned, 0, null, null, null, null, null, null, null,
            $"{d.DurationMs} ms", null, ExitSuccess),
        BatchStartPollingStep sp => new BatchStepResult(
            sp.Index, sp.Name, "start_polling", sp.Targets.Count == 1 ? sp.Targets[0].Name : "all", null, null, null,
            BatchStepStatus.Planned, 0, null, null, null, null, null, null, null,
            sp.Targets.Count == 0 ? "all enabled targets" : string.Join(", ", sp.Targets.Select(static t => t.Name)), null, ExitSuccess),
        BatchStopPollingStep st => new BatchStepResult(
            st.Index, st.Name, "stop_polling", st.Targets.Count == 1 ? st.Targets[0].Name : "all", null, null, null,
            BatchStepStatus.Planned, 0, null, null, null, null, null, null, null,
            st.Targets.Count == 0 ? "all active pollers" : string.Join(", ", st.Targets.Select(static t => t.Name)), null, ExitSuccess),
        _ => throw new InvalidOperationException($"Unsupported batch step type '{step.GetType().Name}'."),
    };

    private static string FormatFc(ModbusFunctionCode fc) =>
        $"0x{((byte)fc).ToString("X2", CultureInfo.InvariantCulture)}";

    private static string? FormatValueWithUnits(string? value, string? units) =>
        value is null ? null : (string.IsNullOrEmpty(units) ? value : $"{value} {units}");

    private static double RoundMs(TimeSpan elapsed) => Math.Round(Math.Max(0.0, elapsed.TotalMilliseconds), 3);

    private static bool IsTransientModbusException(ModbusExceptionCode code) =>
        code is ModbusExceptionCode.ServerDeviceBusy or ModbusExceptionCode.GatewayTargetDeviceFailedToRespond;

    private sealed record ActivePollerState(CancellationTokenSource Cts, Task Task);

    private readonly record struct SingleReadOutcome(
        bool IsSuccess,
        IReadOnlyList<ReadSampleItem> Items,
        SampleQuality Quality,
        string? ErrorCategory,
        string? ErrorMessage,
        int ExitCode)
    {
        public static SingleReadOutcome Success(IReadOnlyList<ReadSampleItem> items) =>
            new(true, items, SampleQuality.Good, null, null, ExitSuccess);

        public static SingleReadOutcome Fail(SampleQuality quality, string errorCategory, string errorMessage, int exitCode) =>
            new(false, [], quality, errorCategory, errorMessage, exitCode);
    }

    private readonly record struct BlockReadOutcome(
        IReadOnlyList<ReadSampleItem> Items,
        bool NeedsSplit,
        bool WentOffline,
        ModbusConnectionOfflineEvent? OfflineEvent,
        string? FirstErrorCategory,
        string? FirstErrorMessage,
        int FirstErrorExitCode)
    {
        public static BlockReadOutcome Ok() =>
            new([], NeedsSplit: false, WentOffline: false, null, null, null, ExitSuccess);
    }
}
