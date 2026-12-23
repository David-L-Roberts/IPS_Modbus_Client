using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ips.Modbus.Client.Core.Persistence;

namespace Ips.Modbus.Client.Persistence;

/// <summary>
/// File-system backed bounded NDJSON Outage Spool storing self-contained Session directories
/// at <c>&lt;spool_dir&gt;/&lt;session_id&gt;/</c> with atomic <c>session.json</c> metadata and
/// append-only numbered <c>samples-NNNNNN.ndjson</c> / <c>writes-NNNNNN.ndjson</c> segments
/// (spec §6.5, ADR 0003).
/// </summary>
public sealed class NdjsonSampleSpool : ISampleSpool
{
    public const string SessionMetadataFileName = "session.json";
    private const long BytesPerMb = 1024L * 1024L;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        WriteIndented = false,
    };

    private readonly object _gate = new();
    private readonly Dictionary<Guid, SessionIndex> _indices = [];

    public string RootDirectory { get; }

    public long MaxSegmentBytes { get; }

    public long MaxSessionBytes { get; }

    public NdjsonSampleSpool(DatabaseOptions options)
        : this(
            (options ?? throw new ArgumentNullException(nameof(options))).SpoolDir,
            options.SpoolSegmentMb * BytesPerMb,
            options.SpoolMaxMb * BytesPerMb)
    {
    }

    public NdjsonSampleSpool(
        string rootDirectory,
        long maxSegmentBytes = 4L * BytesPerMb,
        long maxSessionBytes = 256L * BytesPerMb)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        if (maxSegmentBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSegmentBytes), "maxSegmentBytes must be positive.");
        }

        if (maxSessionBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSessionBytes), "maxSessionBytes must be >= 0.");
        }

        RootDirectory = rootDirectory;
        MaxSegmentBytes = maxSegmentBytes;
        MaxSessionBytes = maxSessionBytes;
    }

    public Task SaveSessionMetadataAsync(SpoolSessionMetadata metadata, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        cancellationToken.ThrowIfCancellationRequested();

        var sessionId = metadata.Session.SessionId;
        var json = JsonSerializer.Serialize(metadata, JsonOptions);

        lock (_gate)
        {
            var sessionDir = GetSessionDirectory(sessionId);
            Directory.CreateDirectory(sessionDir);

            var finalPath = Path.Combine(sessionDir, SessionMetadataFileName);
            var tempPath = Path.Combine(sessionDir, $"{SessionMetadataFileName}.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tempPath, json, Utf8NoBom);
            File.Move(tempPath, finalPath, overwrite: true);

            var index = EnsureIndexLoaded(sessionId, sessionDir);
            index.MetadataSizeBytes = new FileInfo(finalPath).Length;
        }

        return Task.CompletedTask;
    }

    public Task<SpoolSessionMetadata?> ReadSessionMetadataAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var path = Path.Combine(GetSessionDirectory(sessionId), SessionMetadataFileName);
            if (!File.Exists(path))
            {
                return Task.FromResult<SpoolSessionMetadata?>(null);
            }

            var json = File.ReadAllText(path, Utf8NoBom);
            return Task.FromResult(JsonSerializer.Deserialize<SpoolSessionMetadata>(json, JsonOptions));
        }
    }

    public Task<IReadOnlyList<Guid>> ListPendingSessionsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!Directory.Exists(RootDirectory))
            {
                return Task.FromResult<IReadOnlyList<Guid>>([]);
            }

            var ids = new List<Guid>();
            foreach (var dir in Directory.EnumerateDirectories(RootDirectory))
            {
                var name = Path.GetFileName(dir);
                if (Guid.TryParseExact(name, "D", out var sessionId) || Guid.TryParse(name, out sessionId))
                {
                    ids.Add(sessionId);
                }
            }

            ids.Sort();
            return Task.FromResult<IReadOnlyList<Guid>>(ids);
        }
    }

    public Task<SpoolAppendResult> AppendSamplesAsync(
        Guid sessionId,
        IReadOnlyList<TagSampleRecord> samples,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(samples);
        cancellationToken.ThrowIfCancellationRequested();

        if (samples.Count == 0)
        {
            return Task.FromResult(new SpoolAppendResult(0, 0, 0, 0, GetSessionSizeBytes(sessionId)));
        }

        lock (_gate)
        {
            return Task.FromResult(AppendCore(sessionId, SpoolSegmentKind.Samples, samples));
        }
    }

    public Task<SpoolAppendResult> AppendWritesAsync(
        Guid sessionId,
        IReadOnlyList<WriteAuditRecord> writes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writes);
        cancellationToken.ThrowIfCancellationRequested();

        if (writes.Count == 0)
        {
            return Task.FromResult(new SpoolAppendResult(0, 0, 0, 0, GetSessionSizeBytes(sessionId)));
        }

        lock (_gate)
        {
            return Task.FromResult(AppendCore(sessionId, SpoolSegmentKind.Writes, writes));
        }
    }

    public Task<IReadOnlyList<SpoolSegmentInfo>> ListSegmentsAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var sessionDir = GetSessionDirectory(sessionId);
            if (!Directory.Exists(sessionDir))
            {
                return Task.FromResult<IReadOnlyList<SpoolSegmentInfo>>([]);
            }

            var index = EnsureIndexLoaded(sessionId, sessionDir);
            var list = index.Segments
                .OrderBy(static s => s.SequenceNumber)
                .ThenBy(static s => s.Kind)
                .Select(static s => new SpoolSegmentInfo(s.SegmentId, s.Kind, s.SequenceNumber, s.SizeBytes))
                .ToList();
            return Task.FromResult<IReadOnlyList<SpoolSegmentInfo>>(list);
        }
    }

    public Task<IReadOnlyList<TagSampleRecord>> ReadSampleSegmentAsync(
        Guid sessionId,
        SpoolSegmentInfo segment,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(segment);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<TagSampleRecord>>(ReadSegmentCore<TagSampleRecord>(sessionId, segment));
        }
    }

    public Task<IReadOnlyList<WriteAuditRecord>> ReadWriteSegmentAsync(
        Guid sessionId,
        SpoolSegmentInfo segment,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(segment);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<WriteAuditRecord>>(ReadSegmentCore<WriteAuditRecord>(sessionId, segment));
        }
    }

    public Task DeleteSegmentAsync(Guid sessionId, SpoolSegmentInfo segment, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(segment);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var sessionDir = GetSessionDirectory(sessionId);
            var path = Path.Combine(sessionDir, segment.SegmentId);
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            if (_indices.TryGetValue(sessionId, out var index))
            {
                index.Segments.RemoveAll(s => string.Equals(s.SegmentId, segment.SegmentId, StringComparison.OrdinalIgnoreCase));
            }
        }

        return Task.CompletedTask;
    }

    public Task DeleteSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var sessionDir = GetSessionDirectory(sessionId);
            if (Directory.Exists(sessionDir))
            {
                Directory.Delete(sessionDir, recursive: true);
            }

            _indices.Remove(sessionId);
        }

        return Task.CompletedTask;
    }

    public long GetSessionSizeBytes(Guid sessionId)
    {
        lock (_gate)
        {
            var sessionDir = GetSessionDirectory(sessionId);
            if (!Directory.Exists(sessionDir))
            {
                return 0;
            }

            var index = EnsureIndexLoaded(sessionId, sessionDir);
            return ComputeTotalBytes(index);
        }
    }

    public string GetSessionDirectory(Guid sessionId) =>
        Path.Combine(RootDirectory, sessionId.ToString("D"));

    private SpoolAppendResult AppendCore<T>(Guid sessionId, SpoolSegmentKind kind, IReadOnlyList<T> items)
    {
        var sessionDir = GetSessionDirectory(sessionId);
        Directory.CreateDirectory(sessionDir);

        var index = EnsureIndexLoaded(sessionId, sessionDir);
        var effectiveSegmentCap = GetEffectiveSegmentCap();

        SegmentEntry? active = FindOpenSegment(index, kind);
        StreamWriter? writer = null;

        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                var lineBytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(items[i], JsonOptions) + "\n");

                if (active is null || (active.SizeBytes > 0 && active.SizeBytes + lineBytes.Length > effectiveSegmentCap))
                {
                    writer?.Flush();
                    writer?.Dispose();
                    writer = null;

                    if (active is not null)
                    {
                        active.Sealed = true;
                    }

                    active = CreateSegment(index, kind, sessionDir);
                }

                if (writer is null)
                {
                    var stream = new FileStream(active.FullPath, FileMode.Append, FileAccess.Write, FileShare.Read);
                    writer = new StreamWriter(stream, Utf8NoBom) { AutoFlush = false };
                }

                writer.BaseStream.Write(lineBytes, 0, lineBytes.Length);
                active.SizeBytes += lineBytes.Length;
                active.RowCount++;
            }

            writer?.Flush();
        }
        finally
        {
            writer?.Dispose();
        }

        var evictedSamples = 0L;
        var evictedWrites = 0L;
        var evictedSegments = 0;
        EvictIfOverCap(index, kind, ref evictedSamples, ref evictedWrites, ref evictedSegments);

        return new SpoolAppendResult(
            items.Count,
            evictedSamples,
            evictedWrites,
            evictedSegments,
            ComputeTotalBytes(index));
    }

    private List<T> ReadSegmentCore<T>(Guid sessionId, SpoolSegmentInfo segment)
    {
        var sessionDir = GetSessionDirectory(sessionId);
        var path = Path.Combine(sessionDir, segment.SegmentId);
        if (!File.Exists(path))
        {
            return [];
        }

        var index = EnsureIndexLoaded(sessionId, sessionDir);
        var entry = index.Segments.FirstOrDefault(s => string.Equals(s.SegmentId, segment.SegmentId, StringComparison.OrdinalIgnoreCase));
        if (entry is not null)
        {
            // Seal on read so any subsequent appends roll to a new segment before deletion.
            entry.Sealed = true;
        }

        var items = new List<T>();
        foreach (var line in File.ReadLines(path, Utf8NoBom))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var item = JsonSerializer.Deserialize<T>(line, JsonOptions);
            if (item is not null)
            {
                items.Add(item);
            }
        }

        return items;
    }

    private long GetEffectiveSegmentCap()
    {
        if (MaxSessionBytes > 0 && MaxSegmentBytes > MaxSessionBytes)
        {
            return Math.Max(1, MaxSessionBytes / 2);
        }

        return MaxSegmentBytes;
    }

    private void EvictIfOverCap(
        SessionIndex index,
        SpoolSegmentKind triggerKind,
        ref long evictedSamples,
        ref long evictedWrites,
        ref int evictedSegments)
    {
        if (MaxSessionBytes <= 0)
        {
            return;
        }

        while (ComputeTotalBytes(index) > MaxSessionBytes)
        {
            // Always evict oldest closed Samples segments before considering Writes so sample
            // flooding cannot drop Write Audit Records.
            var candidate = index.Segments
                .Where(static s => s.Sealed && s.Kind == SpoolSegmentKind.Samples)
                .OrderBy(static s => s.SequenceNumber)
                .FirstOrDefault();

            if (candidate is null && triggerKind == SpoolSegmentKind.Writes)
            {
                candidate = index.Segments
                    .Where(static s => s.Sealed && s.Kind == SpoolSegmentKind.Writes)
                    .OrderBy(static s => s.SequenceNumber)
                    .FirstOrDefault();
            }

            if (candidate is null)
            {
                break;
            }

            var exactRows = candidate.RowCount ?? CountNonEmptyLines(candidate.FullPath);
            if (File.Exists(candidate.FullPath))
            {
                File.Delete(candidate.FullPath);
            }

            index.Segments.Remove(candidate);
            evictedSegments++;
            if (candidate.Kind == SpoolSegmentKind.Samples)
            {
                evictedSamples += exactRows;
            }
            else
            {
                evictedWrites += exactRows;
            }
        }
    }

    private SessionIndex EnsureIndexLoaded(Guid sessionId, string sessionDir)
    {
        if (_indices.TryGetValue(sessionId, out var existing))
        {
            return existing;
        }

        var index = new SessionIndex();
        var metaPath = Path.Combine(sessionDir, SessionMetadataFileName);
        if (File.Exists(metaPath))
        {
            index.MetadataSizeBytes = new FileInfo(metaPath).Length;
        }

        if (Directory.Exists(sessionDir))
        {
            var maxSeq = 0;
            foreach (var filePath in Directory.EnumerateFiles(sessionDir, "*.ndjson"))
            {
                var fileName = Path.GetFileName(filePath);
                if (!TryParseSegmentFileName(fileName, out var kind, out var seq))
                {
                    continue;
                }

                var size = new FileInfo(filePath).Length;
                index.Segments.Add(new SegmentEntry(fileName, filePath, kind, seq, size, rowCount: null, sealedFlag: false));
                if (seq > maxSeq)
                {
                    maxSeq = seq;
                }
            }

            // Mark all but the newest segment per kind as closed/sealed when loading from disk.
            MarkOlderSegmentsSealed(index, SpoolSegmentKind.Samples);
            MarkOlderSegmentsSealed(index, SpoolSegmentKind.Writes);
            index.NextSequence = maxSeq + 1;
        }

        _indices[sessionId] = index;
        return index;
    }

    private static void MarkOlderSegmentsSealed(SessionIndex index, SpoolSegmentKind kind)
    {
        var matching = index.Segments
            .Where(s => s.Kind == kind)
            .OrderBy(static s => s.SequenceNumber)
            .ToList();
        for (var i = 0; i < matching.Count - 1; i++)
        {
            matching[i].Sealed = true;
        }
    }

    private static SegmentEntry? FindOpenSegment(SessionIndex index, SpoolSegmentKind kind)
    {
        for (var i = index.Segments.Count - 1; i >= 0; i--)
        {
            var seg = index.Segments[i];
            if (seg.Kind == kind && !seg.Sealed)
            {
                return seg;
            }
        }

        return null;
    }

    private static SegmentEntry CreateSegment(SessionIndex index, SpoolSegmentKind kind, string sessionDir)
    {
        var seq = index.NextSequence++;
        var prefix = kind == SpoolSegmentKind.Samples ? "samples" : "writes";
        var fileName = $"{prefix}-{seq.ToString("D6", CultureInfo.InvariantCulture)}.ndjson";
        var fullPath = Path.Combine(sessionDir, fileName);
        var entry = new SegmentEntry(fileName, fullPath, kind, seq, sizeBytes: 0, rowCount: 0, sealedFlag: false);
        index.Segments.Add(entry);
        return entry;
    }

    private static bool TryParseSegmentFileName(string fileName, out SpoolSegmentKind kind, out int sequenceNumber)
    {
        kind = default;
        sequenceNumber = 0;

        ReadOnlySpan<char> span = fileName.AsSpan();
        if (!span.EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        span = span[..^".ndjson".Length];
        if (span.StartsWith("samples-", StringComparison.OrdinalIgnoreCase))
        {
            kind = SpoolSegmentKind.Samples;
            span = span["samples-".Length..];
        }
        else if (span.StartsWith("writes-", StringComparison.OrdinalIgnoreCase))
        {
            kind = SpoolSegmentKind.Writes;
            span = span["writes-".Length..];
        }
        else
        {
            return false;
        }

        return int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out sequenceNumber) && sequenceNumber > 0;
    }

    private static long CountNonEmptyLines(string path)
    {
        if (!File.Exists(path))
        {
            return 0;
        }

        var count = 0L;
        foreach (var line in File.ReadLines(path, Utf8NoBom))
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                count++;
            }
        }

        return count;
    }

    private static long ComputeTotalBytes(SessionIndex index)
    {
        var total = index.MetadataSizeBytes;
        foreach (var seg in index.Segments)
        {
            total += seg.SizeBytes;
        }

        return total;
    }

    private sealed class SessionIndex
    {
        public long MetadataSizeBytes { get; set; }
        public int NextSequence { get; set; } = 1;
        public List<SegmentEntry> Segments { get; } = [];
    }

    private sealed class SegmentEntry(
        string segmentId,
        string fullPath,
        SpoolSegmentKind kind,
        int sequenceNumber,
        long sizeBytes,
        long? rowCount,
        bool sealedFlag)
    {
        public string SegmentId { get; } = segmentId;
        public string FullPath { get; } = fullPath;
        public SpoolSegmentKind Kind { get; } = kind;
        public int SequenceNumber { get; } = sequenceNumber;
        public long SizeBytes { get; set; } = sizeBytes;
        public long? RowCount { get; set; } = rowCount;
        public bool Sealed { get; set; } = sealedFlag;
    }
}
