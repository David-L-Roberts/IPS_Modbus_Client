using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ips.Modbus.Client.Persistence;

/// <summary>
/// Single dedicated background database writer managing the explicit <see cref="DbWriterState"/>
/// state machine (<c>Healthy</c>, <c>Degraded</c>, <c>Replaying</c>, <c>Failed</c>), bounded
/// in-memory queues with protected Write Audit Records, lazy NDJSON Outage Spool overflow,
/// 3-way error classification, <see cref="TimeProvider"/>-backed exponential reconnect backoff
/// with ±20% jitter, chronological throttled replay, offline start bootstrap, and graceful
/// shutdown dumping (spec §6.1, §6.5, §10.2, ADR 0003).
/// </summary>
public sealed class TagHistoryWriter : ITagHistoryWriter
{
    private static readonly TimeSpan OutageSummaryInterval = TimeSpan.FromSeconds(30);

    private readonly ITagHistoryRepository _repository;
    private readonly DatabaseOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly IpsTelemetry? _telemetry;
    private readonly ILogger _logger;
    private readonly SecretRedactor _redactor;
    private readonly ISampleSpool? _spool;
    private readonly ISchemaMigrator? _schemaMigrator;
    private readonly Func<double> _jitterRandom;

    private readonly object _queueLock = new();
    private readonly LinkedList<TagSampleRecord> _sampleQueue = new();
    private readonly LinkedList<WriteAuditRecord> _writeQueue = new();
    private readonly Queue<TagSampleRecord> _pendingSpillSamples = new();
    private readonly Queue<WriteAuditRecord> _pendingSpillWrites = new();
    private readonly SemaphoreSlim _wakeSignal = new(0);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationTokenSource _abortFlushCts = new();
    private readonly CancellationTokenSource _drainingCts = new();

    private PeriodicTimer? _flushTimer;
    private Task? _workerTask;
    private SessionRecord? _session;
    private IReadOnlyList<SessionTagRecord> _tags = [];

    private int _state = (int)DbWriterState.Healthy;
    private bool _accepting = true;
    private bool _completed;
    private bool _disposed;
    private bool _needsBootstrap;
    private bool _spoolMetadataSaved;
    private bool _spoolDisabledDueToError;
    private bool _hasPendingSpoolData;
    private bool _forceDumpRequested;
    private Exception? _fatalException;

    private double _currentBackoffMs;
    private DateTimeOffset? _nextReconnectAt;
    private DateTimeOffset? _nextStatusSummaryAt;

    private long _samplesWritten;
    private long _writesAudited;
    private long _samplesSpooled;
    private long _writesSpooled;
    private long _samplesDroppedOverflow;
    private long _samplesDroppedPermanent;
    private long _writesDroppedOverflow;
    private long _writesDroppedPermanent;
    private long _cachedSpoolBytes;

    public TagHistoryWriter(
        ITagHistoryRepository repository,
        DatabaseOptions options,
        TimeProvider timeProvider,
        IpsTelemetry? telemetry = null,
        ILogger? logger = null,
        SecretRedactor? redactor = null,
        ISampleSpool? spool = null,
        ISchemaMigrator? schemaMigrator = null,
        Func<double>? jitterRandom = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _repository = repository;
        _options = options;
        _timeProvider = timeProvider;
        _telemetry = telemetry;
        _logger = logger ?? NullLogger.Instance;
        _redactor = redactor ?? SecretRedactor.Default;
        _spool = spool;
        _schemaMigrator = schemaMigrator;
        _jitterRandom = jitterRandom ?? (static () => Random.Shared.NextDouble());
        _currentBackoffMs = Math.Max(1, options.ReconnectMinDelayMs);
    }

    public DbWriterState State => (DbWriterState)Volatile.Read(ref _state);

    public long SamplesWritten => Interlocked.Read(ref _samplesWritten);

    public long WritesAudited => Interlocked.Read(ref _writesAudited);

    public long BufferedSampleCount
    {
        get
        {
            lock (_queueLock)
            {
                return _sampleQueue.Count + _pendingSpillSamples.Count;
            }
        }
    }

    public long BufferedWriteCount
    {
        get
        {
            lock (_queueLock)
            {
                return _writeQueue.Count + _pendingSpillWrites.Count;
            }
        }
    }

    public long SpoolBytes => Interlocked.Read(ref _cachedSpoolBytes);

    public DbShutdownSummary? LastShutdownSummary { get; private set; }

    public event Action<Exception>? FatalFailure;

    internal DateTimeOffset? NextReconnectAt
    {
        get
        {
            lock (_queueLock)
            {
                return _nextReconnectAt;
            }
        }
    }

    public async Task StartAsync(
        SessionRecord session,
        IReadOnlyList<SessionTagRecord> tags,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(tags);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_workerTask is not null)
        {
            throw new InvalidOperationException("TagHistoryWriter has already been started.");
        }

        _session = session;
        _tags = tags;

        try
        {
            await BootstrapDatabaseAsync(session, tags, cancellationToken).ConfigureAwait(false);
            _needsBootstrap = false;
            SetState(DbWriterState.Healthy, "session registered");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var classification = DbErrorClassifier.Classify(ex);
            if (classification.Category == DbErrorCategory.Transient && _options.AllowOfflineStart)
            {
                _needsBootstrap = true;
                if (classification.IsResourcePressure)
                {
                    IpsLogMessages.DbResourcePressureAlert(
                        _logger,
                        classification.SqlState ?? string.Empty,
                        _redactor.Redact(classification.Reason));
                }

                TransitionToDegraded(_redactor.Redact($"offline start: {classification.Reason}"));
            }
            else
            {
                SetState(DbWriterState.Failed, _redactor.Redact(ex.Message));
                throw;
            }
        }

        RegisterTelemetryObservers();

        _flushTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(_options.FlushIntervalMs), _timeProvider);
        var loopReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _workerTask = Task.Run(() => WorkerLoopAsync(loopReady, _disposeCts.Token, _abortFlushCts.Token), CancellationToken.None);
        await loopReady.Task.ConfigureAwait(false);
    }

    public bool TryEnqueueSample(TagSampleRecord sample)
    {
        ArgumentNullException.ThrowIfNull(sample);

        var shouldWake = false;
        var droppedOverflow = 0L;

        lock (_queueLock)
        {
            if (!_accepting)
            {
                return false;
            }

            if (_sampleQueue.Count >= _options.MemoryBufferCapacity)
            {
                var currentState = State;
                if ((currentState is DbWriterState.Degraded or DbWriterState.Replaying) && CanSpoolToDisk())
                {
                    // Shift oldest sample to pending spill list so live polling never stalls and order stays chronological.
                    var oldest = _sampleQueue.First!.Value;
                    _sampleQueue.RemoveFirst();
                    _pendingSpillSamples.Enqueue(oldest);
                    _sampleQueue.AddLast(sample);
                    shouldWake = true;
                }
                else
                {
                    // Drop-oldest ring buffer fallback when spooling is disabled or unavailable.
                    _sampleQueue.RemoveFirst();
                    _sampleQueue.AddLast(sample);
                    droppedOverflow = 1;
                }
            }
            else
            {
                _sampleQueue.AddLast(sample);
                shouldWake = _sampleQueue.Count >= _options.BatchSize && State == DbWriterState.Healthy;
            }
        }

        if (droppedOverflow > 0)
        {
            Interlocked.Add(ref _samplesDroppedOverflow, droppedOverflow);
            _telemetry?.RecordDbSamplesDropped(droppedOverflow, "overflow");
        }

        if (shouldWake)
        {
            SignalWorker();
        }

        return true;
    }

    public bool TryEnqueueWriteAudit(WriteAuditRecord writeAudit)
    {
        ArgumentNullException.ThrowIfNull(writeAudit);

        var droppedOverflow = 0L;

        lock (_queueLock)
        {
            if (!_accepting)
            {
                return false;
            }

            if (_writeQueue.Count >= _options.WriteBufferCapacity)
            {
                var currentState = State;
                if ((currentState is DbWriterState.Degraded or DbWriterState.Replaying) && CanSpoolToDisk())
                {
                    var oldest = _writeQueue.First!.Value;
                    _writeQueue.RemoveFirst();
                    _pendingSpillWrites.Enqueue(oldest);
                    _writeQueue.AddLast(writeAudit);
                }
                else
                {
                    _writeQueue.RemoveFirst();
                    _writeQueue.AddLast(writeAudit);
                    droppedOverflow = 1;
                }
            }
            else
            {
                _writeQueue.AddLast(writeAudit);
            }
        }

        if (droppedOverflow > 0)
        {
            Interlocked.Add(ref _writesDroppedOverflow, droppedOverflow);
            _telemetry?.RecordDbSamplesDropped(droppedOverflow, "overflow");
        }

        SignalWorker();
        return true;
    }

    public async Task CompleteAsync(string finalStatus, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(finalStatus);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_completed)
        {
            return;
        }

        lock (_queueLock)
        {
            _accepting = false;
        }

        _completed = true;
        await _drainingCts.CancelAsync().ConfigureAwait(false);

        var session = _session;
        var currentState = State;

        if (currentState == DbWriterState.Failed)
        {
            await _abortFlushCts.CancelAsync().ConfigureAwait(false);
            SignalWorker();
            if (_workerTask is not null)
            {
                await AwaitWorkerExitQuietlyAsync(_workerTask).ConfigureAwait(false);
            }

            if (_fatalException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(_fatalException).Throw();
            }

            throw new InvalidOperationException("Database writer entered Failed state.");
        }

        var abortedOrTimedOut = false;
        if (currentState == DbWriterState.Degraded)
        {
            // While Degraded, do not stall shutdown waiting on reconnect backoff; dump immediately to Outage Spool.
            Volatile.Write(ref _forceDumpRequested, true);
            await _abortFlushCts.CancelAsync().ConfigureAwait(false);
            SignalWorker();
            if (_workerTask is not null)
            {
                await AwaitWorkerExitQuietlyAsync(_workerTask).ConfigureAwait(false);
            }
        }
        else if (_workerTask is not null)
        {
            SignalWorker();
            try
            {
                await _workerTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                abortedOrTimedOut = true;
                Volatile.Write(ref _forceDumpRequested, true);
                await _abortFlushCts.CancelAsync().ConfigureAwait(false);
                SignalWorker();
                await AwaitWorkerExitQuietlyAsync(_workerTask).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (State == DbWriterState.Failed)
                {
                    if (session is not null)
                    {
                        RecordShutdownSummary(session, hasPendingSpool: false, spoolPath: null);
                    }

                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(_fatalException ?? ex).Throw();
                }

                abortedOrTimedOut = true;
            }
        }

        if (session is null)
        {
            return;
        }

        var endedAt = _timeProvider.GetUtcNow();
        var completedSession = session with { EndedAt = endedAt, Status = finalStatus };
        var shouldDumpToSpool = abortedOrTimedOut
            || State == DbWriterState.Degraded
            || HasPendingSpoolOrMemoryWork()
            || _hasPendingSpoolData;

        if (shouldDumpToSpool)
        {
            var spoolPath = await DumpRemainingToSpoolAsync(completedSession).ConfigureAwait(false);
            RecordShutdownSummary(session, hasPendingSpool: _hasPendingSpoolData || spoolPath is not null, spoolPath);
            return;
        }

        try
        {
            await _repository.UpdateSessionCompletionAsync(
                session.SessionId,
                endedAt,
                finalStatus,
                cancellationToken).ConfigureAwait(false);

            if (_logger.IsEnabled(LogLevel.Information))
            {
                var sessionIdText = session.SessionId.ToString("D");
                IpsLogMessages.DbSessionCompleted(
                    _logger,
                    sessionIdText,
                    finalStatus,
                    SamplesWritten,
                    WritesAudited);
            }

            RecordShutdownSummary(session, hasPendingSpool: false, spoolPath: null);
        }
        catch (OperationCanceledException)
        {
            var spoolPath = await DumpRemainingToSpoolAsync(completedSession).ConfigureAwait(false);
            RecordShutdownSummary(session, hasPendingSpool: _hasPendingSpoolData || spoolPath is not null, spoolPath);
        }
        catch (Exception ex)
        {
            var classification = DbErrorClassifier.Classify(ex);
            if (classification.Category == DbErrorCategory.Transient)
            {
                TransitionToDegraded(_redactor.Redact($"completion failed: {classification.Reason}"));
                var spoolPath = await DumpRemainingToSpoolAsync(completedSession).ConfigureAwait(false);
                RecordShutdownSummary(session, hasPendingSpool: _hasPendingSpoolData || spoolPath is not null, spoolPath);
                return;
            }

            SetState(DbWriterState.Failed, _redactor.Redact(ex.Message));
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_queueLock)
        {
            _accepting = false;
        }

        await _disposeCts.CancelAsync().ConfigureAwait(false);
        await _abortFlushCts.CancelAsync().ConfigureAwait(false);
        await _drainingCts.CancelAsync().ConfigureAwait(false);
        SignalWorker();

        if (_workerTask is not null)
        {
            await AwaitWorkerExitQuietlyAsync(_workerTask).ConfigureAwait(false);
        }

        _flushTimer?.Dispose();
        _wakeSignal.Dispose();
        _drainingCts.Dispose();
        _abortFlushCts.Dispose();
        _disposeCts.Dispose();
    }

    private async Task BootstrapDatabaseAsync(
        SessionRecord session,
        IReadOnlyList<SessionTagRecord> tags,
        CancellationToken ct)
    {
        if (!_options.NoAutoMigrate && _schemaMigrator is not null)
        {
            var migration = await _schemaMigrator.MigrateAsync(_options, ct).ConfigureAwait(false);
            if (!migration.Succeeded)
            {
                if (migration.Exception is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(migration.Exception).Throw();
                }

                throw new InvalidOperationException(migration.ErrorMessage ?? "Database migration failed.");
            }
        }

        await _repository.RegisterSessionAsync(session, tags, ct).ConfigureAwait(false);
        if (_logger.IsEnabled(LogLevel.Information))
        {
            var sessionIdText = session.SessionId.ToString("D");
            IpsLogMessages.DbSessionRegistered(_logger, sessionIdText, session.SessionName, tags.Count);
        }
    }

    private async Task WorkerLoopAsync(TaskCompletionSource loopReady, CancellationToken disposeCt, CancellationToken abortCt)
    {
        var timer = _flushTimer!;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(disposeCt, abortCt);
        var ct = linkedCts.Token;

        var timerTask = timer.WaitForNextTickAsync(ct).AsTask();
        var wakeTask = _wakeSignal.WaitAsync(ct);
        loopReady.TrySetResult();

        try
        {
            while (true)
            {
                if (Volatile.Read(ref _forceDumpRequested) || ct.IsCancellationRequested || State == DbWriterState.Failed)
                {
                    break;
                }

                if (!IsAccepting() && State == DbWriterState.Degraded)
                {
                    break;
                }

                var now = _timeProvider.GetUtcNow();
                TimeSpan? delayTimeout = null;
                if (State == DbWriterState.Degraded)
                {
                    delayTimeout = ComputeNextWakeDelay(now);
                }

                Task? delayTask = null;
                CancellationTokenSource? delayCts = null;
                if (delayTimeout is { } dt && dt > TimeSpan.Zero)
                {
                    delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    delayTask = DelayWithTimeProviderAsync(dt, delayCts.Token);
                }

                Task finished;
                if (delayTask is not null)
                {
                    finished = await Task.WhenAny(timerTask, wakeTask, delayTask).ConfigureAwait(false);
                }
                else if (State == DbWriterState.Degraded && delayTimeout == TimeSpan.Zero)
                {
                    finished = Task.CompletedTask;
                }
                else
                {
                    finished = await Task.WhenAny(timerTask, wakeTask).ConfigureAwait(false);
                }

                if (delayCts is not null)
                {
                    await delayCts.CancelAsync().ConfigureAwait(false);
                    delayCts.Dispose();
                }

                if (Volatile.Read(ref _forceDumpRequested) || ct.IsCancellationRequested || State == DbWriterState.Failed)
                {
                    break;
                }

                if (!IsAccepting() && State == DbWriterState.Degraded)
                {
                    break;
                }

                var timerFired = ReferenceEquals(finished, timerTask);
                if (timerFired)
                {
                    _ = await timerTask.ConfigureAwait(false);
                    timerTask = timer.WaitForNextTickAsync(ct).AsTask();
                }
                else if (ReferenceEquals(finished, wakeTask))
                {
                    await wakeTask.ConfigureAwait(false);
                    wakeTask = _wakeSignal.WaitAsync(ct);
                }

                var draining = !IsAccepting();

                if (State == DbWriterState.Degraded)
                {
                    await FlushPendingSpillToDiskAsync(ct).ConfigureAwait(false);
                    EmitOutageSummaryIfDue(_timeProvider.GetUtcNow());

                    if (_nextReconnectAt is { } reconnectAt && _timeProvider.GetUtcNow() >= reconnectAt)
                    {
                        await AttemptReconnectAndReplayAsync(ct).ConfigureAwait(false);
                    }

                    if (draining && State == DbWriterState.Degraded)
                    {
                        break;
                    }

                    continue;
                }

                if (State == DbWriterState.Healthy)
                {
                    var wroteWrites = await FlushWritesAsync(ct).ConfigureAwait(false);
                    if (State != DbWriterState.Healthy)
                    {
                        continue;
                    }

                    await FlushSamplesAsync(flushPartial: timerFired || draining || wroteWrites, ct).ConfigureAwait(false);
                    if (State != DbWriterState.Healthy)
                    {
                        continue;
                    }

                    if (draining && !HasPendingWork())
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || Volatile.Read(ref _forceDumpRequested))
        {
        }
        catch (Exception ex)
        {
            if (State != DbWriterState.Failed)
            {
                EnterFatalState(ex);
            }

            throw;
        }
    }

    private TimeSpan? ComputeNextWakeDelay(DateTimeOffset now)
    {
        DateTimeOffset? earliest = null;
        if (_nextReconnectAt is { } r)
        {
            earliest = r;
        }

        if (_nextStatusSummaryAt is { } s && (earliest is null || s < earliest))
        {
            earliest = s;
        }

        if (earliest is null)
        {
            return null;
        }

        var remaining = earliest.Value - now;
        return remaining <= TimeSpan.Zero ? TimeSpan.Zero : remaining;
    }

    private async Task DelayWithTimeProviderAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, _timeProvider, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task DelayReplayBatchAsync(TimeSpan replayDelay, CancellationToken ct)
    {
        if (replayDelay <= TimeSpan.Zero || !IsAccepting())
        {
            return;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _drainingCts.Token);
        try
        {
            await Task.Delay(replayDelay, _timeProvider, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && _drainingCts.IsCancellationRequested)
        {
            // Shutdown draining started: skip remaining replay throttle delay so backlog flushes promptly.
        }
    }

    private async Task<bool> FlushWritesAsync(CancellationToken ct)
    {
        var anyFlushed = false;
        while (true)
        {
            WriteAuditRecord[] batch;
            lock (_queueLock)
            {
                if (_writeQueue.Count == 0)
                {
                    return anyFlushed;
                }

                batch = DrainWriteQueueLocked(int.MaxValue);
            }

            var outcome = await ExecuteWriteBatchAsync(batch, isReplay: false, ct).ConfigureAwait(false);
            if (outcome == BatchOutcome.Succeeded)
            {
                anyFlushed = true;
                continue;
            }

            if (outcome == BatchOutcome.PermanentDataDropped)
            {
                continue;
            }

            return anyFlushed;
        }
    }

    private async Task FlushSamplesAsync(bool flushPartial, CancellationToken ct)
    {
        while (true)
        {
            TagSampleRecord[] batch;
            lock (_queueLock)
            {
                var count = _sampleQueue.Count;
                if (count == 0 || (!flushPartial && count < _options.BatchSize))
                {
                    return;
                }

                var take = Math.Min(count, _options.BatchSize);
                batch = DrainSampleQueueLocked(take);
            }

            var outcome = await ExecuteSampleBatchAsync(batch, isReplay: false, ct).ConfigureAwait(false);
            if (outcome == BatchOutcome.TransientFailed || outcome == BatchOutcome.FatalFailed)
            {
                return;
            }
        }
    }

    private async Task AttemptReconnectAndReplayAsync(CancellationToken ct)
    {
        var session = _session!;
        _telemetry?.RecordDbReconnectAttempt(nameof(DbWriterState.Degraded));

        // 1) Bootstrap migrations + session/tags if started offline (stay Degraded until confirmed reachable).
        if (_needsBootstrap)
        {
            try
            {
                await BootstrapDatabaseAsync(session, _tags, ct).ConfigureAwait(false);
                _needsBootstrap = false;
                ResetBackoff();
                SetState(DbWriterState.Replaying, "database reachable; replaying backlog");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                HandleDatabaseException(ex, "bootstrap", recordCount: 0, isReplay: true);
                return;
            }
        }

        // Probe reachability while Degraded if there is no spooled or buffered work to drive the first write.
        if (!_hasPendingSpoolData && !HasPendingWork())
        {
            try
            {
                await _repository.RegisterSessionAsync(session, _tags, ct).ConfigureAwait(false);
                ResetBackoff();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                HandleDatabaseException(ex, "reconnect_probe", recordCount: 0, isReplay: true);
                return;
            }
        }

        var replayBatchSize = Math.Max(1, _options.ReplayBatchSize);
        var replayDelay = TimeSpan.FromMilliseconds(Math.Max(0, _options.ReplayBatchDelayMs));
        var firstBatch = true;

        while (true)
        {
            // 2) Flush any newly spilled overflow items and replay spool segments chronologically
            //    (whole-segment commit-then-delete) before draining memory backlog so live overflow
            //    during replay is never stranded when returning to Healthy.
            if (_spool is not null && !_spoolDisabledDueToError && (_hasPendingSpoolData || HasPendingSpill()))
            {
                try
                {
                    await FlushPendingSpillToDiskAsync(ct).ConfigureAwait(false);

                    while (_hasPendingSpoolData)
                    {
                        var segments = await _spool.ListSegmentsAsync(session.SessionId, ct).ConfigureAwait(false);
                        if (segments.Count == 0)
                        {
                            // Check for overflow spilled while listing/replaying before cleaning up folder.
                            if (HasPendingSpill())
                            {
                                await FlushPendingSpillToDiskAsync(ct).ConfigureAwait(false);
                                continue;
                            }

                            break;
                        }

                        foreach (var segment in segments)
                        {
                            EmitOutageSummaryIfDue(_timeProvider.GetUtcNow());
                            var replayed = await ReplaySingleSegmentAsync(session, segment, ct).ConfigureAwait(false);
                            if (!replayed)
                            {
                                return;
                            }

                            await _spool.DeleteSegmentAsync(session.SessionId, segment, ct).ConfigureAwait(false);
                            UpdateSpoolBytes(session.SessionId);
                        }

                        if (HasPendingSpill())
                        {
                            await FlushPendingSpillToDiskAsync(ct).ConfigureAwait(false);
                        }
                    }

                    if (_hasPendingSpoolData && !HasPendingSpill())
                    {
                        // Clean up session folder automatically once all segments are committed.
                        await _spool.DeleteSessionAsync(session.SessionId, ct).ConfigureAwait(false);
                        _spoolMetadataSaved = false;
                        _hasPendingSpoolData = false;
                        Interlocked.Exchange(ref _cachedSpoolBytes, 0);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    DisableSpoolAfterDiskError(session.SessionId, ex);
                }
            }
            else if (HasPendingSpill())
            {
                DropPendingSpillQueuesAsOverflow();
            }

            // 3) Drain buffered memory backlog in throttled replay batches (writes first, then samples).
            while (true)
            {
                WriteAuditRecord[] writeBatch;
                lock (_queueLock)
                {
                    writeBatch = DrainWriteQueueLocked(replayBatchSize);
                }

                if (writeBatch.Length == 0)
                {
                    break;
                }

                EmitOutageSummaryIfDue(_timeProvider.GetUtcNow());
                if (!firstBatch && replayDelay > TimeSpan.Zero)
                {
                    await DelayReplayBatchAsync(replayDelay, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }

                firstBatch = false;
                var outcome = await ExecuteWriteBatchAsync(writeBatch, isReplay: true, ct).ConfigureAwait(false);
                if (outcome is BatchOutcome.TransientFailed or BatchOutcome.FatalFailed)
                {
                    return;
                }
            }

            while (true)
            {
                TagSampleRecord[] sampleBatch;
                lock (_queueLock)
                {
                    sampleBatch = DrainSampleQueueLocked(replayBatchSize);
                }

                if (sampleBatch.Length == 0)
                {
                    break;
                }

                EmitOutageSummaryIfDue(_timeProvider.GetUtcNow());
                if (!firstBatch && replayDelay > TimeSpan.Zero)
                {
                    await DelayReplayBatchAsync(replayDelay, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }

                firstBatch = false;
                var outcome = await ExecuteSampleBatchAsync(sampleBatch, isReplay: true, ct).ConfigureAwait(false);
                if (outcome is BatchOutcome.TransientFailed or BatchOutcome.FatalFailed)
                {
                    return;
                }
            }

            if (HasPendingSpill() || (_hasPendingSpoolData && CanSpoolToDisk()))
            {
                continue;
            }

            break;
        }

        ResetBackoff();
        lock (_queueLock)
        {
            _nextReconnectAt = null;
        }

        _nextStatusSummaryAt = null;
        SetState(DbWriterState.Healthy, "replay completed");
    }

    private async Task<bool> ReplaySingleSegmentAsync(
        SessionRecord session,
        SpoolSegmentInfo segment,
        CancellationToken ct)
    {
        var sessionIdText = session.SessionId.ToString("D");
        var replayBatchSize = Math.Max(1, _options.ReplayBatchSize);
        var replayDelay = TimeSpan.FromMilliseconds(Math.Max(0, _options.ReplayBatchDelayMs));
        var recordKind = segment.Kind == SpoolSegmentKind.Samples ? "samples" : "writes";

        if (segment.Kind == SpoolSegmentKind.Writes)
        {
            var writes = await _spool!.ReadWriteSegmentAsync(session.SessionId, segment, ct).ConfigureAwait(false);
            if (writes.Count == 0)
            {
                return true;
            }

            using var activity = _telemetry?.StartDbReplaySegmentActivity(
                sessionIdText,
                session.SessionName,
                segment.SegmentId,
                recordKind,
                writes.Count,
                nameof(DbWriterState.Replaying));

            var totalWritten = 0;
            for (var offset = 0; offset < writes.Count; offset += replayBatchSize)
            {
                if (offset > 0 && replayDelay > TimeSpan.Zero)
                {
                    await DelayReplayBatchAsync(replayDelay, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }

                var count = Math.Min(replayBatchSize, writes.Count - offset);
                var chunk = Slice(writes, offset, count);
                var outcome = await ExecuteWriteBatchRawAsync(chunk, ct).ConfigureAwait(false);
                if (outcome is BatchOutcome.TransientFailed or BatchOutcome.FatalFailed)
                {
                    _telemetry?.CompleteDbReplaySegmentActivity(activity, succeeded: false, totalWritten, "replay interrupted");
                    return false;
                }

                if (outcome == BatchOutcome.Succeeded)
                {
                    totalWritten += count;
                }
            }

            _telemetry?.CompleteDbReplaySegmentActivity(activity, succeeded: true, totalWritten);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                IpsLogMessages.DbReplaySegmentCompleted(_logger, sessionIdText, segment.SegmentId, recordKind, totalWritten);
            }

            return true;
        }
        else
        {
            var samples = await _spool!.ReadSampleSegmentAsync(session.SessionId, segment, ct).ConfigureAwait(false);
            if (samples.Count == 0)
            {
                return true;
            }

            using var activity = _telemetry?.StartDbReplaySegmentActivity(
                sessionIdText,
                session.SessionName,
                segment.SegmentId,
                recordKind,
                samples.Count,
                nameof(DbWriterState.Replaying));

            var totalWritten = 0;
            for (var offset = 0; offset < samples.Count; offset += replayBatchSize)
            {
                if (offset > 0 && replayDelay > TimeSpan.Zero)
                {
                    await DelayReplayBatchAsync(replayDelay, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }

                var count = Math.Min(replayBatchSize, samples.Count - offset);
                var chunk = Slice(samples, offset, count);
                var outcome = await ExecuteSampleBatchRawAsync(chunk, ct).ConfigureAwait(false);
                if (outcome is BatchOutcome.TransientFailed or BatchOutcome.FatalFailed)
                {
                    _telemetry?.CompleteDbReplaySegmentActivity(activity, succeeded: false, totalWritten, "replay interrupted");
                    return false;
                }

                if (outcome == BatchOutcome.Succeeded)
                {
                    totalWritten += count;
                }
            }

            _telemetry?.CompleteDbReplaySegmentActivity(activity, succeeded: true, totalWritten);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                IpsLogMessages.DbReplaySegmentCompleted(_logger, sessionIdText, segment.SegmentId, recordKind, totalWritten);
            }

            return true;
        }
    }

    private async Task<BatchOutcome> ExecuteSampleBatchAsync(TagSampleRecord[] batch, bool isReplay, CancellationToken ct)
    {
        var outcome = await ExecuteSampleBatchRawAsync(batch, ct).ConfigureAwait(false);
        if (outcome == BatchOutcome.TransientFailed)
        {
            RequeueSamplesAtFront(batch, isReplay);
        }

        return outcome;
    }

    private async Task<BatchOutcome> ExecuteSampleBatchRawAsync(TagSampleRecord[] batch, CancellationToken ct)
    {
        var session = _session!;
        var dbState = State.ToString();
        using var activity = _telemetry?.StartDbFlushBatchActivity(
            session.SessionId.ToString("D"),
            session.SessionName,
            batch.Length,
            dbState,
            recordKind: "samples");

        try
        {
            await _repository.InsertTagSamplesBatchAsync(batch, ct).ConfigureAwait(false);
            ResetBackoff();
            if (State == DbWriterState.Degraded)
            {
                SetState(DbWriterState.Replaying, "database reachable; replaying backlog");
            }

            Interlocked.Add(ref _samplesWritten, batch.Length);
            _telemetry?.RecordDbSamplesWritten(batch.Length, dbState);
            _telemetry?.CompleteDbFlushBatchActivity(activity, succeeded: true, batch.Length);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                var sessionIdText = session.SessionId.ToString("D");
                IpsLogMessages.DbBatchFlushed(_logger, sessionIdText, dbState, "samples", batch.Length);
            }

            return BatchOutcome.Succeeded;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            RequeueSamplesAtFront(batch, isReplay: false);
            throw;
        }
        catch (Exception ex)
        {
            _telemetry?.CompleteDbFlushBatchActivity(activity, succeeded: false, 0, ex.Message);
            return HandleDatabaseException(ex, "samples", batch.Length, isReplay: State == DbWriterState.Replaying);
        }
    }

    private async Task<BatchOutcome> ExecuteWriteBatchAsync(WriteAuditRecord[] batch, bool isReplay, CancellationToken ct)
    {
        var outcome = await ExecuteWriteBatchRawAsync(batch, ct).ConfigureAwait(false);
        if (outcome == BatchOutcome.TransientFailed)
        {
            RequeueWritesAtFront(batch, isReplay);
        }

        return outcome;
    }

    private async Task<BatchOutcome> ExecuteWriteBatchRawAsync(WriteAuditRecord[] batch, CancellationToken ct)
    {
        var session = _session!;
        var dbState = State.ToString();
        using var activity = _telemetry?.StartDbFlushBatchActivity(
            session.SessionId.ToString("D"),
            session.SessionName,
            batch.Length,
            dbState,
            recordKind: "writes");

        try
        {
            await _repository.InsertWriteAuditRecordsAsync(batch, ct).ConfigureAwait(false);
            ResetBackoff();
            if (State == DbWriterState.Degraded)
            {
                SetState(DbWriterState.Replaying, "database reachable; replaying backlog");
            }

            Interlocked.Add(ref _writesAudited, batch.Length);
            _telemetry?.RecordDbWritesAudited(batch.Length, "succeeded");
            _telemetry?.CompleteDbFlushBatchActivity(activity, succeeded: true, batch.Length);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                var sessionIdText = session.SessionId.ToString("D");
                IpsLogMessages.DbBatchFlushed(_logger, sessionIdText, dbState, "writes", batch.Length);
            }

            return BatchOutcome.Succeeded;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            RequeueWritesAtFront(batch, isReplay: false);
            throw;
        }
        catch (Exception ex)
        {
            _telemetry?.RecordDbWritesAudited(batch.Length, "failed");
            _telemetry?.CompleteDbFlushBatchActivity(activity, succeeded: false, 0, ex.Message);
            return HandleDatabaseException(ex, "writes", batch.Length, isReplay: State == DbWriterState.Replaying);
        }
    }

    private BatchOutcome HandleDatabaseException(Exception ex, string recordKind, int recordCount, bool isReplay)
    {
        var classification = DbErrorClassifier.Classify(ex);
        var redacted = _redactor.Redact(classification.Reason);

        switch (classification.Category)
        {
            case DbErrorCategory.Transient:
                if (classification.IsResourcePressure)
                {
                    IpsLogMessages.DbResourcePressureAlert(_logger, classification.SqlState ?? string.Empty, redacted);
                }

                TransitionToDegraded(isReplay ? $"replay transient error: {redacted}" : redacted);
                return BatchOutcome.TransientFailed;

            case DbErrorCategory.PermanentData:
                if (recordKind == "writes")
                {
                    Interlocked.Add(ref _writesDroppedPermanent, recordCount);
                }
                else
                {
                    Interlocked.Add(ref _samplesDroppedPermanent, recordCount);
                }

                if (recordCount > 0)
                {
                    _telemetry?.RecordDbSamplesDropped(recordCount, "permanent");
                }

                IpsLogMessages.DbPermanentDataError(_logger, classification.SqlState ?? string.Empty, recordKind, recordCount, redacted);
                return BatchOutcome.PermanentDataDropped;

            case DbErrorCategory.PermanentFatal:
            default:
                EnterFatalState(ex);
                return BatchOutcome.FatalFailed;
        }
    }

    private async Task FlushPendingSpillToDiskAsync(CancellationToken ct)
    {
        if (!CanSpoolToDisk() || _session is null)
        {
            DropPendingSpillQueuesAsOverflow();
            return;
        }

        WriteAuditRecord[] writesToSpill;
        TagSampleRecord[] samplesToSpill;
        lock (_queueLock)
        {
            writesToSpill = _pendingSpillWrites.Count > 0 ? _pendingSpillWrites.ToArray() : [];
            _pendingSpillWrites.Clear();
            samplesToSpill = _pendingSpillSamples.Count > 0 ? _pendingSpillSamples.ToArray() : [];
            _pendingSpillSamples.Clear();
        }

        if (writesToSpill.Length == 0 && samplesToSpill.Length == 0)
        {
            return;
        }

        try
        {
            if (!_spoolMetadataSaved)
            {
                await _spool!.SaveSessionMetadataAsync(new SpoolSessionMetadata(_session, _tags), ct).ConfigureAwait(false);
                _spoolMetadataSaved = true;
            }

            if (writesToSpill.Length > 0)
            {
                var res = await _spool!.AppendWritesAsync(_session.SessionId, writesToSpill, ct).ConfigureAwait(false);
                _hasPendingSpoolData = true;
                Interlocked.Add(ref _writesSpooled, res.AppendedCount);
                RecordEvictions(_session.SessionId, res);
                Interlocked.Exchange(ref _cachedSpoolBytes, res.TotalSpoolBytes);
            }

            if (samplesToSpill.Length > 0)
            {
                var res = await _spool!.AppendSamplesAsync(_session.SessionId, samplesToSpill, ct).ConfigureAwait(false);
                _hasPendingSpoolData = true;
                Interlocked.Add(ref _samplesSpooled, res.AppendedCount);
                RecordEvictions(_session.SessionId, res);
                Interlocked.Exchange(ref _cachedSpoolBytes, res.TotalSpoolBytes);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep the newest records already in _sampleQueue/_writeQueue; spilled items are oldest overflow.
            var droppedSamples = samplesToSpill.Length;
            var droppedWrites = writesToSpill.Length;
            if (droppedSamples > 0)
            {
                Interlocked.Add(ref _samplesDroppedOverflow, droppedSamples);
                _telemetry?.RecordDbSamplesDropped(droppedSamples, "overflow");
            }

            if (droppedWrites > 0)
            {
                Interlocked.Add(ref _writesDroppedOverflow, droppedWrites);
                _telemetry?.RecordDbSamplesDropped(droppedWrites, "overflow");
            }

            DisableSpoolAfterDiskError(_session.SessionId, ex);
        }
    }

    private async Task<string?> DumpRemainingToSpoolAsync(SessionRecord completedSession)
    {
        WriteAuditRecord[] remainingWrites;
        TagSampleRecord[] remainingSamples;
        lock (_queueLock)
        {
            var writes = new List<WriteAuditRecord>(_pendingSpillWrites.Count + _writeQueue.Count);
            while (_pendingSpillWrites.Count > 0)
            {
                writes.Add(_pendingSpillWrites.Dequeue());
            }

            writes.AddRange(_writeQueue);
            _writeQueue.Clear();
            remainingWrites = [.. writes];

            var samples = new List<TagSampleRecord>(_pendingSpillSamples.Count + _sampleQueue.Count);
            while (_pendingSpillSamples.Count > 0)
            {
                samples.Add(_pendingSpillSamples.Dequeue());
            }

            samples.AddRange(_sampleQueue);
            _sampleQueue.Clear();
            remainingSamples = [.. samples];
        }

        if (!CanSpoolToDisk())
        {
            if (remainingSamples.Length > 0)
            {
                Interlocked.Add(ref _samplesDroppedOverflow, remainingSamples.Length);
                _telemetry?.RecordDbSamplesDropped(remainingSamples.Length, "overflow");
            }

            if (remainingWrites.Length > 0)
            {
                Interlocked.Add(ref _writesDroppedOverflow, remainingWrites.Length);
                _telemetry?.RecordDbSamplesDropped(remainingWrites.Length, "overflow");
            }

            return null;
        }

        if (remainingWrites.Length == 0 && remainingSamples.Length == 0 && !_hasPendingSpoolData)
        {
            return null;
        }

        try
        {
            await _spool!.SaveSessionMetadataAsync(new SpoolSessionMetadata(completedSession, _tags), CancellationToken.None).ConfigureAwait(false);
            _spoolMetadataSaved = true;

            if (remainingWrites.Length > 0)
            {
                var res = await _spool.AppendWritesAsync(completedSession.SessionId, remainingWrites, CancellationToken.None).ConfigureAwait(false);
                _hasPendingSpoolData = true;
                Interlocked.Add(ref _writesSpooled, res.AppendedCount);
                RecordEvictions(completedSession.SessionId, res);
                Interlocked.Exchange(ref _cachedSpoolBytes, res.TotalSpoolBytes);
            }

            if (remainingSamples.Length > 0)
            {
                var res = await _spool.AppendSamplesAsync(completedSession.SessionId, remainingSamples, CancellationToken.None).ConfigureAwait(false);
                _hasPendingSpoolData = true;
                Interlocked.Add(ref _samplesSpooled, res.AppendedCount);
                RecordEvictions(completedSession.SessionId, res);
                Interlocked.Exchange(ref _cachedSpoolBytes, res.TotalSpoolBytes);
            }

            if (!_hasPendingSpoolData)
            {
                return null;
            }

            UpdateSpoolBytes(completedSession.SessionId);
            return Path.Combine(_options.SpoolDir, completedSession.SessionId.ToString("D"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (remainingSamples.Length > 0)
            {
                Interlocked.Add(ref _samplesDroppedOverflow, remainingSamples.Length);
                _telemetry?.RecordDbSamplesDropped(remainingSamples.Length, "overflow");
            }

            if (remainingWrites.Length > 0)
            {
                Interlocked.Add(ref _writesDroppedOverflow, remainingWrites.Length);
                _telemetry?.RecordDbSamplesDropped(remainingWrites.Length, "overflow");
            }

            DisableSpoolAfterDiskError(completedSession.SessionId, ex);
            return null;
        }
    }

    private void RecordEvictions(Guid sessionId, SpoolAppendResult result)
    {
        if (result.EvictedSegments <= 0 && result.EvictedSampleCount <= 0 && result.EvictedWriteCount <= 0)
        {
            return;
        }

        if (result.EvictedSampleCount > 0)
        {
            Interlocked.Add(ref _samplesDroppedOverflow, result.EvictedSampleCount);
            _telemetry?.RecordDbSamplesDropped(result.EvictedSampleCount, "overflow");
        }

        if (result.EvictedWriteCount > 0)
        {
            Interlocked.Add(ref _writesDroppedOverflow, result.EvictedWriteCount);
            _telemetry?.RecordDbSamplesDropped(result.EvictedWriteCount, "overflow");
        }

        IpsLogMessages.DbSpoolSegmentEvicted(
            _logger,
            sessionId.ToString("D"),
            result.EvictedSegments,
            result.EvictedSampleCount,
            result.EvictedWriteCount,
            result.TotalSpoolBytes);
    }

    private void DisableSpoolAfterDiskError(Guid sessionId, Exception ex)
    {
        _spoolDisabledDueToError = true;
        IpsLogMessages.DbSpoolDiskErrorFallback(_logger, sessionId.ToString("D"), _redactor.Redact(ex.Message));
    }

    private void DropPendingSpillQueuesAsOverflow()
    {
        long droppedSamples;
        long droppedWrites;
        lock (_queueLock)
        {
            droppedSamples = _pendingSpillSamples.Count;
            _pendingSpillSamples.Clear();
            droppedWrites = _pendingSpillWrites.Count;
            _pendingSpillWrites.Clear();
        }

        if (droppedSamples > 0)
        {
            Interlocked.Add(ref _samplesDroppedOverflow, droppedSamples);
            _telemetry?.RecordDbSamplesDropped(droppedSamples, "overflow");
        }

        if (droppedWrites > 0)
        {
            Interlocked.Add(ref _writesDroppedOverflow, droppedWrites);
            _telemetry?.RecordDbSamplesDropped(droppedWrites, "overflow");
        }
    }

    private void RequeueSamplesAtFront(TagSampleRecord[] batch, bool isReplay)
    {
        var droppedOverflow = 0L;
        lock (_queueLock)
        {
            for (var i = batch.Length - 1; i >= 0; i--)
            {
                _sampleQueue.AddFirst(batch[i]);
            }

            if (_sampleQueue.Count > _options.MemoryBufferCapacity)
            {
                var overflow = _sampleQueue.Count - _options.MemoryBufferCapacity;
                var canSpool = CanSpoolToDisk();
                for (var i = 0; i < overflow; i++)
                {
                    var oldest = _sampleQueue.First!.Value;
                    _sampleQueue.RemoveFirst();
                    if (canSpool)
                    {
                        _pendingSpillSamples.Enqueue(oldest);
                    }
                    else
                    {
                        droppedOverflow++;
                    }
                }
            }
        }

        if (droppedOverflow > 0)
        {
            Interlocked.Add(ref _samplesDroppedOverflow, droppedOverflow);
            _telemetry?.RecordDbSamplesDropped(droppedOverflow, "overflow");
        }

        if (!isReplay)
        {
            SignalWorker();
        }
    }

    private void RequeueWritesAtFront(WriteAuditRecord[] batch, bool isReplay)
    {
        var droppedOverflow = 0L;
        lock (_queueLock)
        {
            for (var i = batch.Length - 1; i >= 0; i--)
            {
                _writeQueue.AddFirst(batch[i]);
            }

            if (_writeQueue.Count > _options.WriteBufferCapacity)
            {
                var overflow = _writeQueue.Count - _options.WriteBufferCapacity;
                var canSpool = CanSpoolToDisk();
                for (var i = 0; i < overflow; i++)
                {
                    var oldest = _writeQueue.First!.Value;
                    _writeQueue.RemoveFirst();
                    if (canSpool)
                    {
                        _pendingSpillWrites.Enqueue(oldest);
                    }
                    else
                    {
                        droppedOverflow++;
                    }
                }
            }
        }

        if (droppedOverflow > 0)
        {
            Interlocked.Add(ref _writesDroppedOverflow, droppedOverflow);
            _telemetry?.RecordDbSamplesDropped(droppedOverflow, "overflow");
        }

        if (!isReplay)
        {
            SignalWorker();
        }
    }

    private void TransitionToDegraded(string reason)
    {
        var now = _timeProvider.GetUtcNow();
        var delay = ComputeJitteredBackoffDelay();
        lock (_queueLock)
        {
            _nextReconnectAt = now + delay;
        }

        _nextStatusSummaryAt ??= now + OutageSummaryInterval;
        SetState(DbWriterState.Degraded, reason);
    }

    private TimeSpan ComputeJitteredBackoffDelay()
    {
        var minMs = Math.Max(1.0, _options.ReconnectMinDelayMs);
        var maxMs = Math.Max(minMs, _options.ReconnectMaxDelayMs);
        var baseMs = Math.Clamp(_currentBackoffMs, minMs, maxMs);

        // Exponential increase for the subsequent failure, capped at maxMs.
        _currentBackoffMs = Math.Min(maxMs, baseMs * 2.0);

        // ±20% jitter: random in [0, 1] -> multiplier in [0.8, 1.2].
        var sample = Math.Clamp(_jitterRandom(), 0.0, 1.0);
        var jitterFactor = 0.8 + (sample * 0.4);
        return TimeSpan.FromMilliseconds(Math.Max(1.0, baseMs * jitterFactor));
    }

    private void ResetBackoff()
    {
        _currentBackoffMs = Math.Max(1.0, _options.ReconnectMinDelayMs);
    }

    private void EmitOutageSummaryIfDue(DateTimeOffset now)
    {
        if (State is not (DbWriterState.Degraded or DbWriterState.Replaying))
        {
            return;
        }

        if (_nextStatusSummaryAt is not { } nextAt || now < nextAt)
        {
            return;
        }

        _nextStatusSummaryAt = now + OutageSummaryInterval;
        IpsLogMessages.DbOutageStatusSummary(
            _logger,
            State.ToString(),
            BufferedSampleCount,
            BufferedWriteCount,
            SpoolBytes,
            Interlocked.Read(ref _samplesDroppedOverflow) + Interlocked.Read(ref _writesDroppedOverflow),
            Interlocked.Read(ref _samplesDroppedPermanent) + Interlocked.Read(ref _writesDroppedPermanent));
    }

    private void EnterFatalState(Exception ex)
    {
        lock (_queueLock)
        {
            _accepting = false;
        }

        _fatalException = ex;
        var msg = _redactor.Redact(ex.Message);
        SetState(DbWriterState.Failed, msg);
        IpsLogMessages.DbOperationFailed(_logger, "writer_loop", msg);
        FatalFailure?.Invoke(ex);
    }

    private void SetState(DbWriterState nextState, string reason)
    {
        var previous = (DbWriterState)Interlocked.Exchange(ref _state, (int)nextState);
        if (previous != nextState && _logger.IsEnabled(LogLevel.Information))
        {
            var nextStateText = nextState.ToString();
            IpsLogMessages.DbStateChanged(_logger, nextStateText, reason);
        }
    }

    private void RecordShutdownSummary(SessionRecord session, bool hasPendingSpool, string? spoolPath)
    {
        var summary = new DbShutdownSummary(
            session.SessionId,
            State,
            SamplesWritten,
            WritesAudited,
            Interlocked.Read(ref _samplesSpooled),
            Interlocked.Read(ref _writesSpooled),
            Interlocked.Read(ref _samplesDroppedOverflow),
            Interlocked.Read(ref _samplesDroppedPermanent),
            Interlocked.Read(ref _writesDroppedOverflow),
            Interlocked.Read(ref _writesDroppedPermanent),
            spoolPath,
            hasPendingSpool);
        LastShutdownSummary = summary;

        if (_logger.IsEnabled(LogLevel.Information))
        {
            var sessionIdText = session.SessionId.ToString("D");
            var finalStateText = summary.FinalState.ToString();
            IpsLogMessages.DbShutdownSummary(
                _logger,
                sessionIdText,
                finalStateText,
                summary.SamplesFlushed,
                summary.WritesFlushed,
                summary.SamplesSpooled,
                summary.WritesSpooled,
                summary.SamplesDroppedOverflow,
                summary.SamplesDroppedPermanent,
                summary.WritesDroppedOverflow,
                summary.WritesDroppedPermanent);
        }

        if (summary.HasPendingSpool && !string.IsNullOrWhiteSpace(summary.SpoolSessionPath) && _logger.IsEnabled(LogLevel.Warning))
        {
            var sessionIdText = session.SessionId.ToString("D");
            IpsLogMessages.DbShutdownSpooledNotice(
                _logger,
                sessionIdText,
                summary.SpoolSessionPath,
                _options.SpoolDir);
        }
    }

    private void RegisterTelemetryObservers()
    {
        if (_telemetry is null)
        {
            return;
        }

        _telemetry.SetDbSamplesBufferedObserver(() => BufferedSampleCount);
        _telemetry.SetDbSpoolBytesObserver(() => SpoolBytes);
        _telemetry.SetDbOutageActiveObserver(() => State == DbWriterState.Degraded ? 1 : 0);
        _telemetry.SetDbReplayActiveObserver(() => State == DbWriterState.Replaying ? 1 : 0);
    }

    private void UpdateSpoolBytes(Guid sessionId)
    {
        if (_spool is null)
        {
            return;
        }

        Interlocked.Exchange(ref _cachedSpoolBytes, _spool.GetSessionSizeBytes(sessionId));
    }

    private bool CanSpoolToDisk() =>
        _spool is not null && _options.SpoolMaxMb > 0 && !_spoolDisabledDueToError;

    private bool IsAccepting()
    {
        lock (_queueLock)
        {
            return _accepting;
        }
    }

    private bool HasPendingSpill()
    {
        lock (_queueLock)
        {
            return _pendingSpillSamples.Count > 0 || _pendingSpillWrites.Count > 0;
        }
    }

    private bool HasPendingWork()
    {
        lock (_queueLock)
        {
            return _sampleQueue.Count > 0 || _writeQueue.Count > 0 || _pendingSpillSamples.Count > 0 || _pendingSpillWrites.Count > 0;
        }
    }

    private bool HasPendingSpoolOrMemoryWork() =>
        HasPendingWork() || _hasPendingSpoolData;

    private TagSampleRecord[] DrainSampleQueueLocked(int maxCount)
    {
        var count = Math.Min(_sampleQueue.Count, maxCount);
        if (count == 0)
        {
            return [];
        }

        var result = new TagSampleRecord[count];
        for (var i = 0; i < count; i++)
        {
            result[i] = _sampleQueue.First!.Value;
            _sampleQueue.RemoveFirst();
        }

        return result;
    }

    private WriteAuditRecord[] DrainWriteQueueLocked(int maxCount)
    {
        var count = Math.Min(_writeQueue.Count, maxCount);
        if (count == 0)
        {
            return [];
        }

        var result = new WriteAuditRecord[count];
        for (var i = 0; i < count; i++)
        {
            result[i] = _writeQueue.First!.Value;
            _writeQueue.RemoveFirst();
        }

        return result;
    }

    private static T[] Slice<T>(IReadOnlyList<T> source, int offset, int count)
    {
        var arr = new T[count];
        for (var i = 0; i < count; i++)
        {
            arr[i] = source[offset + i];
        }

        return arr;
    }

    private static async Task AwaitWorkerExitQuietlyAsync(Task workerTask)
    {
        try
        {
            await workerTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // Faulted worker already logged and captured _fatalException.
        }
    }

    private void SignalWorker()
    {
        try
        {
            _wakeSignal.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private enum BatchOutcome
    {
        Succeeded,
        TransientFailed,
        PermanentDataDropped,
        FatalFailed,
    }
}
