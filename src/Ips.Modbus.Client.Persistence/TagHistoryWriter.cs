using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ips.Modbus.Client.Persistence;

/// <summary>
/// Single dedicated background database writer batching <c>tag_samples</c> by <c>batch_size</c>
/// or <c>flush_interval_ms</c> and persisting <c>tag_writes</c> promptly with zero disk I/O while
/// <see cref="DbWriterState.Healthy"/> (spec §6.1, §6.5, §10.2).
/// </summary>
public sealed class TagHistoryWriter : ITagHistoryWriter
{
    private readonly ITagHistoryRepository _repository;
    private readonly DatabaseOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly IpsTelemetry? _telemetry;
    private readonly ILogger _logger;
    private readonly SecretRedactor _redactor;

    private readonly object _queueLock = new();
    private readonly Queue<TagSampleRecord> _sampleQueue = new();
    private readonly Queue<WriteAuditRecord> _writeQueue = new();
    private readonly SemaphoreSlim _wakeSignal = new(0);
    private readonly CancellationTokenSource _disposeCts = new();

    private PeriodicTimer? _flushTimer;
    private Task? _workerTask;
    private SessionRecord? _session;
    private int _state = (int)DbWriterState.Healthy;
    private bool _accepting = true;
    private bool _completed;
    private bool _disposed;
    private long _samplesWritten;
    private long _writesAudited;

    public TagHistoryWriter(
        ITagHistoryRepository repository,
        DatabaseOptions options,
        TimeProvider timeProvider,
        IpsTelemetry? telemetry = null,
        ILogger? logger = null,
        SecretRedactor? redactor = null)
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
                return _sampleQueue.Count;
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

        await _repository.RegisterSessionAsync(session, tags, cancellationToken).ConfigureAwait(false);
        _session = session;
        if (_logger.IsEnabled(LogLevel.Information))
        {
            var sessionIdText = session.SessionId.ToString("D");
            IpsLogMessages.DbSessionRegistered(_logger, sessionIdText, session.SessionName, tags.Count);
        }

        _telemetry?.SetDbSamplesBufferedObserver(() => BufferedSampleCount);

        _flushTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(_options.FlushIntervalMs), _timeProvider);
        var loopReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _workerTask = Task.Run(() => WorkerLoopAsync(loopReady, _disposeCts.Token), CancellationToken.None);
        await loopReady.Task.ConfigureAwait(false);
    }

    public bool TryEnqueueSample(TagSampleRecord sample)
    {
        ArgumentNullException.ThrowIfNull(sample);

        var shouldWake = false;
        lock (_queueLock)
        {
            if (!_accepting || _sampleQueue.Count >= _options.MemoryBufferCapacity)
            {
                return false;
            }

            _sampleQueue.Enqueue(sample);
            shouldWake = _sampleQueue.Count >= _options.BatchSize;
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

        lock (_queueLock)
        {
            if (!_accepting || _writeQueue.Count >= _options.WriteBufferCapacity)
            {
                return false;
            }

            _writeQueue.Enqueue(writeAudit);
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
        SignalWorker();

        if (_workerTask is not null)
        {
            await _workerTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_session is not null)
        {
            await _repository.UpdateSessionCompletionAsync(
                _session.SessionId,
                _timeProvider.GetUtcNow(),
                finalStatus,
                cancellationToken).ConfigureAwait(false);

            if (_logger.IsEnabled(LogLevel.Information))
            {
                var sessionIdText = _session.SessionId.ToString("D");
                IpsLogMessages.DbSessionCompleted(
                    _logger,
                    sessionIdText,
                    finalStatus,
                    SamplesWritten,
                    WritesAudited);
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
        lock (_queueLock)
        {
            _accepting = false;
        }

        await _disposeCts.CancelAsync().ConfigureAwait(false);
        SignalWorker();

        if (_workerTask is not null)
        {
            try
            {
                await _workerTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception)
            {
                // Faulted worker already transitioned State to Failed and logged; exceptions surface via CompleteAsync.
            }
        }

        _flushTimer?.Dispose();
        _wakeSignal.Dispose();
        _disposeCts.Dispose();
    }

    private async Task WorkerLoopAsync(TaskCompletionSource loopReady, CancellationToken ct)
    {
        var timer = _flushTimer!;
        var timerTask = timer.WaitForNextTickAsync(ct).AsTask();
        var wakeTask = _wakeSignal.WaitAsync(ct);
        loopReady.TrySetResult();

        try
        {
            while (true)
            {
                var finished = await Task.WhenAny(timerTask, wakeTask).ConfigureAwait(false);
                var timerFired = ReferenceEquals(finished, timerTask);

                if (ct.IsCancellationRequested)
                {
                    break;
                }

                if (timerFired)
                {
                    _ = await timerTask.ConfigureAwait(false);
                    timerTask = timer.WaitForNextTickAsync(ct).AsTask();
                }
                else
                {
                    await wakeTask.ConfigureAwait(false);
                    wakeTask = _wakeSignal.WaitAsync(ct);
                }

                var draining = !IsAccepting();
                await FlushWritesAsync(ct).ConfigureAwait(false);
                await FlushSamplesAsync(flushPartial: timerFired || draining, ct).ConfigureAwait(false);

                if (draining && !HasPendingWork())
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            lock (_queueLock)
            {
                _accepting = false;
            }

            Volatile.Write(ref _state, (int)DbWriterState.Failed);
            var msg = _redactor.Redact(ex.Message);
            IpsLogMessages.DbStateChanged(_logger, nameof(DbWriterState.Failed), msg);
            IpsLogMessages.DbOperationFailed(_logger, "writer_loop", msg);
            throw;
        }
    }

    private async Task FlushWritesAsync(CancellationToken ct)
    {
        while (true)
        {
            WriteAuditRecord[] batch;
            lock (_queueLock)
            {
                if (_writeQueue.Count == 0)
                {
                    return;
                }

                batch = new WriteAuditRecord[_writeQueue.Count];
                for (var i = 0; i < batch.Length; i++)
                {
                    batch[i] = _writeQueue.Dequeue();
                }
            }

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
                Interlocked.Add(ref _writesAudited, batch.Length);
                _telemetry?.RecordDbWritesAudited(batch.Length, "succeeded");
                _telemetry?.CompleteDbFlushBatchActivity(activity, succeeded: true, batch.Length);
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    var sessionIdText = session.SessionId.ToString("D");
                    IpsLogMessages.DbBatchFlushed(_logger, sessionIdText, dbState, "writes", batch.Length);
                }
            }
            catch (Exception ex)
            {
                _telemetry?.RecordDbWritesAudited(batch.Length, "failed");
                _telemetry?.CompleteDbFlushBatchActivity(activity, succeeded: false, 0, ex.Message);
                throw;
            }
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
                batch = new TagSampleRecord[take];
                for (var i = 0; i < take; i++)
                {
                    batch[i] = _sampleQueue.Dequeue();
                }
            }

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
                Interlocked.Add(ref _samplesWritten, batch.Length);
                _telemetry?.RecordDbSamplesWritten(batch.Length, dbState);
                _telemetry?.CompleteDbFlushBatchActivity(activity, succeeded: true, batch.Length);
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    var sessionIdText = session.SessionId.ToString("D");
                    IpsLogMessages.DbBatchFlushed(_logger, sessionIdText, dbState, "samples", batch.Length);
                }
            }
            catch (Exception ex)
            {
                _telemetry?.CompleteDbFlushBatchActivity(activity, succeeded: false, 0, ex.Message);
                throw;
            }
        }
    }

    private bool IsAccepting()
    {
        lock (_queueLock)
        {
            return _accepting;
        }
    }

    private bool HasPendingWork()
    {
        lock (_queueLock)
        {
            return _sampleQueue.Count > 0 || _writeQueue.Count > 0;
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
}
