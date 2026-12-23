using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ips.Modbus.Client.Core.Persistence;

namespace Ips.Modbus.TestSupport;

/// <summary>
/// Thread-safe in-memory <see cref="ISampleSpool"/> supporting segment rotation, sealing on read,
/// drop-oldest closed-segment eviction (protecting Write Audit Records from sample flooding),
/// fault injection, and call inspection for offline unit tests (spec §6.5, §11.2).
/// </summary>
public sealed class InMemorySampleSpool : ISampleSpool
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        WriteIndented = false,
    };

    private readonly object _gate = new();
    private readonly long _maxSegmentBytes;
    private readonly long _maxSessionBytes;
    private readonly Dictionary<Guid, SessionState> _sessions = [];

    private int _totalWriteCalls;
    private int _totalSaveMetadataCalls;
    private int _totalDeleteSessionCalls;

    public InMemorySampleSpool(
        long maxSegmentBytes = 4L * 1024 * 1024,
        long maxSessionBytes = 256L * 1024 * 1024)
    {
        if (maxSegmentBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSegmentBytes), "maxSegmentBytes must be positive.");
        }

        if (maxSessionBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSessionBytes), "maxSessionBytes must be >= 0.");
        }

        _maxSegmentBytes = maxSegmentBytes;
        _maxSessionBytes = maxSessionBytes;
    }

    public Exception? FailOnWrite { get; set; }
    public Exception? FailOnRead { get; set; }
    public Exception? FailOnDelete { get; set; }
    public Exception? FailOnSaveMetadata { get; set; }

    public int TotalWriteCalls => Volatile.Read(ref _totalWriteCalls);
    public int TotalSaveMetadataCalls => Volatile.Read(ref _totalSaveMetadataCalls);
    public int TotalDeleteSessionCalls => Volatile.Read(ref _totalDeleteSessionCalls);

    public IReadOnlyList<Guid> PendingSessionIds
    {
        get
        {
            lock (_gate)
            {
                return _sessions.Keys.Order().ToList();
            }
        }
    }

    public SpoolSessionMetadata? GetMetadata(Guid sessionId)
    {
        lock (_gate)
        {
            return _sessions.TryGetValue(sessionId, out var state) ? state.Metadata : null;
        }
    }

    public IReadOnlyList<SpoolSegmentInfo> GetSegments(Guid sessionId)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var state))
            {
                return [];
            }

            return state.Segments
                .OrderBy(static s => s.SequenceNumber)
                .ThenBy(static s => s.Kind)
                .Select(static s => new SpoolSegmentInfo(s.SegmentId, s.Kind, s.SequenceNumber, s.SizeBytes))
                .ToList();
        }
    }

    public Task SaveSessionMetadataAsync(SpoolSessionMetadata metadata, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _totalSaveMetadataCalls);

        if (FailOnSaveMetadata is not null)
        {
            throw FailOnSaveMetadata;
        }

        lock (_gate)
        {
            var state = GetOrCreateSession(metadata.Session.SessionId);
            state.Metadata = metadata;
            state.MetadataSizeBytes = EstimateBytes(metadata);
        }

        return Task.CompletedTask;
    }

    public Task<SpoolSessionMetadata?> ReadSessionMetadataAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (FailOnRead is not null)
        {
            throw FailOnRead;
        }

        lock (_gate)
        {
            return Task.FromResult(_sessions.TryGetValue(sessionId, out var state) ? state.Metadata : null);
        }
    }

    public Task<IReadOnlyList<Guid>> ListPendingSessionsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (FailOnRead is not null)
        {
            throw FailOnRead;
        }

        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<Guid>>(_sessions.Keys.Order().ToList());
        }
    }

    public Task<SpoolAppendResult> AppendSamplesAsync(
        Guid sessionId,
        IReadOnlyList<TagSampleRecord> samples,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(samples);
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _totalWriteCalls);

        if (FailOnWrite is not null)
        {
            throw FailOnWrite;
        }

        if (samples.Count == 0)
        {
            return Task.FromResult(new SpoolAppendResult(0, 0, 0, 0, GetSessionSizeBytes(sessionId)));
        }

        lock (_gate)
        {
            var state = GetOrCreateSession(sessionId);
            var effectiveSegmentCap = GetEffectiveSegmentCap();
            var evictedSamples = 0L;
            var evictedWrites = 0L;
            var evictedSegments = 0;

            foreach (var sample in samples)
            {
                var lineBytes = EstimateBytes(sample) + 1;
                var active = FindOpenSegment(state, SpoolSegmentKind.Samples);
                if (active is null || (active.SizeBytes > 0 && active.SizeBytes + lineBytes > effectiveSegmentCap))
                {
                    if (active is not null)
                    {
                        active.Sealed = true;
                    }

                    active = CreateSegment(state, SpoolSegmentKind.Samples);
                }

                active.Samples.Add(sample);
                active.SizeBytes += lineBytes;
            }

            EvictIfOverCap(
                state,
                triggerKind: SpoolSegmentKind.Samples,
                ref evictedSamples,
                ref evictedWrites,
                ref evictedSegments);

            return Task.FromResult(new SpoolAppendResult(
                samples.Count,
                evictedSamples,
                evictedWrites,
                evictedSegments,
                ComputeSizeBytes(state)));
        }
    }

    public Task<SpoolAppendResult> AppendWritesAsync(
        Guid sessionId,
        IReadOnlyList<WriteAuditRecord> writes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writes);
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _totalWriteCalls);

        if (FailOnWrite is not null)
        {
            throw FailOnWrite;
        }

        if (writes.Count == 0)
        {
            return Task.FromResult(new SpoolAppendResult(0, 0, 0, 0, GetSessionSizeBytes(sessionId)));
        }

        lock (_gate)
        {
            var state = GetOrCreateSession(sessionId);
            var effectiveSegmentCap = GetEffectiveSegmentCap();
            var evictedSamples = 0L;
            var evictedWrites = 0L;
            var evictedSegments = 0;

            foreach (var write in writes)
            {
                var lineBytes = EstimateBytes(write) + 1;
                var active = FindOpenSegment(state, SpoolSegmentKind.Writes);
                if (active is null || (active.SizeBytes > 0 && active.SizeBytes + lineBytes > effectiveSegmentCap))
                {
                    if (active is not null)
                    {
                        active.Sealed = true;
                    }

                    active = CreateSegment(state, SpoolSegmentKind.Writes);
                }

                active.Writes.Add(write);
                active.SizeBytes += lineBytes;
            }

            EvictIfOverCap(
                state,
                triggerKind: SpoolSegmentKind.Writes,
                ref evictedSamples,
                ref evictedWrites,
                ref evictedSegments);

            return Task.FromResult(new SpoolAppendResult(
                writes.Count,
                evictedSamples,
                evictedWrites,
                evictedSegments,
                ComputeSizeBytes(state)));
        }
    }

    public Task<IReadOnlyList<SpoolSegmentInfo>> ListSegmentsAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (FailOnRead is not null)
        {
            throw FailOnRead;
        }

        return Task.FromResult(GetSegments(sessionId));
    }

    public Task<IReadOnlyList<TagSampleRecord>> ReadSampleSegmentAsync(
        Guid sessionId,
        SpoolSegmentInfo segment,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(segment);
        cancellationToken.ThrowIfCancellationRequested();
        if (FailOnRead is not null)
        {
            throw FailOnRead;
        }

        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var state))
            {
                return Task.FromResult<IReadOnlyList<TagSampleRecord>>([]);
            }

            var match = state.Segments.FirstOrDefault(s => s.SegmentId == segment.SegmentId);
            if (match is null)
            {
                return Task.FromResult<IReadOnlyList<TagSampleRecord>>([]);
            }

            match.Sealed = true;
            return Task.FromResult<IReadOnlyList<TagSampleRecord>>(match.Samples.ToList());
        }
    }

    public Task<IReadOnlyList<WriteAuditRecord>> ReadWriteSegmentAsync(
        Guid sessionId,
        SpoolSegmentInfo segment,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(segment);
        cancellationToken.ThrowIfCancellationRequested();
        if (FailOnRead is not null)
        {
            throw FailOnRead;
        }

        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var state))
            {
                return Task.FromResult<IReadOnlyList<WriteAuditRecord>>([]);
            }

            var match = state.Segments.FirstOrDefault(s => s.SegmentId == segment.SegmentId);
            if (match is null)
            {
                return Task.FromResult<IReadOnlyList<WriteAuditRecord>>([]);
            }

            match.Sealed = true;
            return Task.FromResult<IReadOnlyList<WriteAuditRecord>>(match.Writes.ToList());
        }
    }

    public Task DeleteSegmentAsync(Guid sessionId, SpoolSegmentInfo segment, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(segment);
        cancellationToken.ThrowIfCancellationRequested();
        if (FailOnDelete is not null)
        {
            throw FailOnDelete;
        }

        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out var state))
            {
                state.Segments.RemoveAll(s => s.SegmentId == segment.SegmentId);
            }
        }

        return Task.CompletedTask;
    }

    public Task DeleteSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _totalDeleteSessionCalls);
        if (FailOnDelete is not null)
        {
            throw FailOnDelete;
        }

        lock (_gate)
        {
            _sessions.Remove(sessionId);
        }

        return Task.CompletedTask;
    }

    public long GetSessionSizeBytes(Guid sessionId)
    {
        lock (_gate)
        {
            return _sessions.TryGetValue(sessionId, out var state) ? ComputeSizeBytes(state) : 0;
        }
    }

    private long GetEffectiveSegmentCap()
    {
        if (_maxSessionBytes > 0 && _maxSegmentBytes > _maxSessionBytes)
        {
            return Math.Max(1, _maxSessionBytes / 2);
        }

        return _maxSegmentBytes;
    }

    private SessionState GetOrCreateSession(Guid sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var state))
        {
            state = new SessionState();
            _sessions[sessionId] = state;
        }

        return state;
    }

    private static SegmentState? FindOpenSegment(SessionState state, SpoolSegmentKind kind)
    {
        for (var i = state.Segments.Count - 1; i >= 0; i--)
        {
            var seg = state.Segments[i];
            if (seg.Kind == kind && !seg.Sealed)
            {
                return seg;
            }
        }

        return null;
    }

    private static SegmentState CreateSegment(SessionState state, SpoolSegmentKind kind)
    {
        var seq = state.NextSequence++;
        var prefix = kind == SpoolSegmentKind.Samples ? "samples" : "writes";
        var seg = new SegmentState($"{prefix}-{seq.ToString("D6", CultureInfo.InvariantCulture)}.ndjson", kind, seq);
        state.Segments.Add(seg);
        return seg;
    }

    private void EvictIfOverCap(
        SessionState state,
        SpoolSegmentKind triggerKind,
        ref long evictedSamples,
        ref long evictedWrites,
        ref int evictedSegments)
    {
        if (_maxSessionBytes <= 0)
        {
            return;
        }

        while (ComputeSizeBytes(state) > _maxSessionBytes)
        {
            // Prefer evicting oldest closed Samples segments first so sample flooding never evicts Write Audit Records.
            var candidate = state.Segments
                .Where(static s => s.Sealed && s.Kind == SpoolSegmentKind.Samples)
                .OrderBy(static s => s.SequenceNumber)
                .FirstOrDefault();

            if (candidate is null && triggerKind == SpoolSegmentKind.Writes)
            {
                candidate = state.Segments
                    .Where(static s => s.Sealed && s.Kind == SpoolSegmentKind.Writes)
                    .OrderBy(static s => s.SequenceNumber)
                    .FirstOrDefault();
            }

            if (candidate is null)
            {
                break;
            }

            state.Segments.Remove(candidate);
            evictedSegments++;
            if (candidate.Kind == SpoolSegmentKind.Samples)
            {
                evictedSamples += candidate.Samples.Count;
            }
            else
            {
                evictedWrites += candidate.Writes.Count;
            }
        }
    }

    private static long ComputeSizeBytes(SessionState state)
    {
        var total = state.MetadataSizeBytes;
        foreach (var seg in state.Segments)
        {
            total += seg.SizeBytes;
        }

        return total;
    }

    private static long EstimateBytes<T>(T value) =>
        Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(value, JsonOptions));

    private sealed class SessionState
    {
        public SpoolSessionMetadata? Metadata { get; set; }
        public long MetadataSizeBytes { get; set; }
        public int NextSequence { get; set; } = 1;
        public List<SegmentState> Segments { get; } = [];
    }

    private sealed class SegmentState(string segmentId, SpoolSegmentKind kind, int sequenceNumber)
    {
        public string SegmentId { get; } = segmentId;
        public SpoolSegmentKind Kind { get; } = kind;
        public int SequenceNumber { get; } = sequenceNumber;
        public bool Sealed { get; set; }
        public long SizeBytes { get; set; }
        public List<TagSampleRecord> Samples { get; } = [];
        public List<WriteAuditRecord> Writes { get; } = [];
    }
}
