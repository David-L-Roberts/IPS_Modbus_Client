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
/// Single dedicated background database writer feeding one repository/pool (spec §6.5, §11.1).
/// </summary>
public interface ITagHistoryWriter : IAsyncDisposable
{
    DbWriterState State { get; }

    long SamplesWritten { get; }

    long WritesAudited { get; }

    long BufferedSampleCount { get; }

    Task StartAsync(
        SessionRecord session,
        IReadOnlyList<SessionTagRecord> tags,
        CancellationToken cancellationToken = default);

    bool TryEnqueueSample(TagSampleRecord sample);

    bool TryEnqueueWriteAudit(WriteAuditRecord writeAudit);

    Task CompleteAsync(string finalStatus, CancellationToken cancellationToken = default);
}
