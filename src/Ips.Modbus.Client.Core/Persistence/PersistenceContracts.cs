namespace Ips.Modbus.Client.Core.Persistence;

/// <summary>
/// Applies idempotent embedded schema migrations (backed by DbUp in production; faked in unit tests).
/// </summary>
public interface ISchemaMigrator
{
    Task<SchemaMigrationResult> MigrateAsync(DatabaseOptions options, CancellationToken cancellationToken = default);
}

/// <summary>
/// Persistence repository seam for TimescaleDB Session, Tag Sample, Write Audit Record, and
/// atomic Session deletion operations (spec §6.3, §11.1–§11.2).
/// </summary>
public interface ITagHistoryRepository : IAsyncDisposable
{
    Task RegisterSessionAsync(
        SessionRecord session,
        IReadOnlyList<SessionTagRecord> tags,
        CancellationToken cancellationToken = default);

    Task UpdateSessionCompletionAsync(
        Guid sessionId,
        DateTimeOffset endedAt,
        string status,
        CancellationToken cancellationToken = default);

    Task<int> InsertTagSamplesBatchAsync(
        IReadOnlyList<TagSampleRecord> samples,
        CancellationToken cancellationToken = default);

    Task<int> InsertWriteAuditRecordsAsync(
        IReadOnlyList<WriteAuditRecord> writes,
        CancellationToken cancellationToken = default);

    Task<DeleteSessionResult> DeleteSessionAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Bounded local Outage Spool seam holding unsent Tag Samples, Write Audit Records, and Session
/// metadata during database outages (spec §6.5, §11.1, ADR 0003).
/// </summary>
public interface ISampleSpool
{
    Task SaveSessionMetadataAsync(
        SpoolSessionMetadata metadata,
        CancellationToken cancellationToken = default);

    Task<SpoolSessionMetadata?> ReadSessionMetadataAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Guid>> ListPendingSessionsAsync(CancellationToken cancellationToken = default);

    Task<SpoolAppendResult> AppendSamplesAsync(
        Guid sessionId,
        IReadOnlyList<TagSampleRecord> samples,
        CancellationToken cancellationToken = default);

    Task<SpoolAppendResult> AppendWritesAsync(
        Guid sessionId,
        IReadOnlyList<WriteAuditRecord> writes,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SpoolSegmentInfo>> ListSegmentsAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TagSampleRecord>> ReadSampleSegmentAsync(
        Guid sessionId,
        SpoolSegmentInfo segment,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WriteAuditRecord>> ReadWriteSegmentAsync(
        Guid sessionId,
        SpoolSegmentInfo segment,
        CancellationToken cancellationToken = default);

    Task DeleteSegmentAsync(
        Guid sessionId,
        SpoolSegmentInfo segment,
        CancellationToken cancellationToken = default);

    Task DeleteSessionAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default);

    long GetSessionSizeBytes(Guid sessionId);
}

/// <summary>
/// Single dedicated background database writer feeding one repository/pool (spec §6.5, §11.1).
/// </summary>
public interface ITagHistoryWriter : IAsyncDisposable
{
    DbWriterState State { get; }

    long SamplesWritten { get; }

    long WritesAudited { get; }

    long BufferedSampleCount { get; }

    long BufferedWriteCount { get; }

    long SpoolBytes { get; }

    DbShutdownSummary? LastShutdownSummary { get; }

    event Action<Exception>? FatalFailure;

    Task StartAsync(
        SessionRecord session,
        IReadOnlyList<SessionTagRecord> tags,
        CancellationToken cancellationToken = default);

    bool TryEnqueueSample(TagSampleRecord sample);

    bool TryEnqueueWriteAudit(WriteAuditRecord writeAudit);

    Task CompleteAsync(string finalStatus, CancellationToken cancellationToken = default);
}
