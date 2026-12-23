using Ips.Modbus.Client.Core.Persistence;

namespace Ips.Modbus.TestSupport;

/// <summary>
/// Thread-safe in-memory <see cref="ITagHistoryRepository"/> mimicking PostgreSQL
/// <c>ON CONFLICT DO NOTHING</c> semantics and recording individual batch calls for test assertions.
/// </summary>
public sealed class FakeTagHistoryRepository : ITagHistoryRepository
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, SessionRecord> _sessions = [];
    private readonly Dictionary<(Guid SessionId, int TagId), SessionTagRecord> _sessionTags = [];
    private readonly List<IReadOnlyList<TagSampleRecord>> _sampleBatches = [];
    private readonly Dictionary<(Guid SessionId, int TagId, DateTimeOffset Time), TagSampleRecord> _samples = [];
    private readonly List<IReadOnlyList<WriteAuditRecord>> _writeBatches = [];
    private readonly Dictionary<Guid, WriteAuditRecord> _writes = [];
    private readonly List<(Guid SessionId, DateTimeOffset EndedAt, string Status)> _completionUpdates = [];
    private readonly List<Guid> _deletedSessionIds = [];

    public Exception? FailOnRegister { get; set; }
    public Exception? FailOnInsertSamples { get; set; }
    public Exception? FailOnInsertWrites { get; set; }
    public Exception? FailOnComplete { get; set; }
    public Exception? FailOnDelete { get; set; }
    public Func<SessionRecord, IReadOnlyList<SessionTagRecord>, CancellationToken, Task>? OnRegisterAsync { get; set; }
    public Func<IReadOnlyList<TagSampleRecord>, CancellationToken, Task>? OnInsertSamplesAsync { get; set; }
    public Func<IReadOnlyList<WriteAuditRecord>, CancellationToken, Task>? OnInsertWritesAsync { get; set; }
    public Func<Guid, DateTimeOffset, string, CancellationToken, Task>? OnCompleteAsync { get; set; }
    public Func<Guid, DeleteSessionResult>? DeleteResultFactory { get; set; }
    public bool Disposed { get; private set; }

    public IReadOnlyList<SessionRecord> Sessions
    {
        get
        {
            lock (_gate)
            {
                return _sessions.Values.ToList();
            }
        }
    }

    public IReadOnlyList<SessionTagRecord> SessionTags
    {
        get
        {
            lock (_gate)
            {
                return _sessionTags.Values.ToList();
            }
        }
    }

    public IReadOnlyList<IReadOnlyList<TagSampleRecord>> SampleBatches
    {
        get
        {
            lock (_gate)
            {
                return _sampleBatches.ToList();
            }
        }
    }

    public IReadOnlyList<TagSampleRecord> Samples
    {
        get
        {
            lock (_gate)
            {
                return _samples.Values.ToList();
            }
        }
    }

    public IReadOnlyList<IReadOnlyList<WriteAuditRecord>> WriteBatches
    {
        get
        {
            lock (_gate)
            {
                return _writeBatches.ToList();
            }
        }
    }

    public IReadOnlyList<WriteAuditRecord> Writes
    {
        get
        {
            lock (_gate)
            {
                return _writes.Values.ToList();
            }
        }
    }

    public IReadOnlyList<(Guid SessionId, DateTimeOffset EndedAt, string Status)> CompletionUpdates
    {
        get
        {
            lock (_gate)
            {
                return _completionUpdates.ToList();
            }
        }
    }

    public IReadOnlyList<Guid> DeletedSessionIds
    {
        get
        {
            lock (_gate)
            {
                return _deletedSessionIds.ToList();
            }
        }
    }

    public async Task RegisterSessionAsync(
        SessionRecord session,
        IReadOnlyList<SessionTagRecord> tags,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(tags);
        cancellationToken.ThrowIfCancellationRequested();

        if (OnRegisterAsync is not null)
        {
            await OnRegisterAsync(session, tags, cancellationToken).ConfigureAwait(false);
        }

        if (FailOnRegister is not null)
        {
            throw FailOnRegister;
        }

        lock (_gate)
        {
            _sessions.TryAdd(session.SessionId, session);
            foreach (var tag in tags)
            {
                _sessionTags.TryAdd((tag.SessionId, tag.TagId), tag);
            }
        }
    }

    public async Task UpdateSessionCompletionAsync(
        Guid sessionId,
        DateTimeOffset endedAt,
        string status,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (OnCompleteAsync is not null)
        {
            await OnCompleteAsync(sessionId, endedAt, status, cancellationToken).ConfigureAwait(false);
        }

        if (FailOnComplete is not null)
        {
            throw FailOnComplete;
        }

        lock (_gate)
        {
            _completionUpdates.Add((sessionId, endedAt, status));
            if (_sessions.TryGetValue(sessionId, out var existing))
            {
                _sessions[sessionId] = existing with { EndedAt = endedAt, Status = status };
            }
        }
    }

    public async Task<int> InsertTagSamplesBatchAsync(
        IReadOnlyList<TagSampleRecord> samples,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(samples);
        cancellationToken.ThrowIfCancellationRequested();

        if (OnInsertSamplesAsync is not null)
        {
            await OnInsertSamplesAsync(samples, cancellationToken).ConfigureAwait(false);
        }

        if (FailOnInsertSamples is not null)
        {
            throw FailOnInsertSamples;
        }

        var inserted = 0;
        var snapshot = samples.ToArray();
        lock (_gate)
        {
            _sampleBatches.Add(snapshot);
            foreach (var sample in snapshot)
            {
                if (_samples.TryAdd((sample.SessionId, sample.TagId, sample.Time.ToUniversalTime()), sample))
                {
                    inserted++;
                }
            }
        }

        return inserted;
    }

    public async Task<int> InsertWriteAuditRecordsAsync(
        IReadOnlyList<WriteAuditRecord> writes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writes);
        cancellationToken.ThrowIfCancellationRequested();

        if (OnInsertWritesAsync is not null)
        {
            await OnInsertWritesAsync(writes, cancellationToken).ConfigureAwait(false);
        }

        if (FailOnInsertWrites is not null)
        {
            throw FailOnInsertWrites;
        }

        var inserted = 0;
        var snapshot = writes.ToArray();
        lock (_gate)
        {
            _writeBatches.Add(snapshot);
            foreach (var write in snapshot)
            {
                if (_writes.TryAdd(write.WriteId, write))
                {
                    inserted++;
                }
            }
        }

        return inserted;
    }

    public Task<DeleteSessionResult> DeleteSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (FailOnDelete is not null)
        {
            throw FailOnDelete;
        }

        lock (_gate)
        {
            _deletedSessionIds.Add(sessionId);
            if (DeleteResultFactory is not null)
            {
                return Task.FromResult(DeleteResultFactory(sessionId));
            }

            var sampleKeys = _samples.Keys.Where(k => k.SessionId == sessionId).ToList();
            foreach (var key in sampleKeys)
            {
                _samples.Remove(key);
            }

            var tagKeys = _sessionTags.Keys.Where(k => k.SessionId == sessionId).ToList();
            foreach (var key in tagKeys)
            {
                _sessionTags.Remove(key);
            }

            var writeKeys = _writes.Where(kv => kv.Value.SessionId == sessionId).Select(kv => kv.Key).ToList();
            foreach (var key in writeKeys)
            {
                _writes.Remove(key);
            }

            var deletedSessions = _sessions.Remove(sessionId) ? 1L : 0L;
            return Task.FromResult(new DeleteSessionResult(sampleKeys.Count, deletedSessions));
        }
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
