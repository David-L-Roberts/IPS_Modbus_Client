using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core.Persistence;

/// <summary>
/// Explicit database writer lifecycle state machine (spec §2.1, §6.5).
/// </summary>
public enum DbWriterState
{
    Healthy,
    Degraded,
    Replaying,
    Failed,
}

/// <summary>
/// Canonical status values stored in <c>sessions.status</c> (spec §6.1, §6.3).
/// </summary>
public static class SessionStatus
{
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Failed = "failed";
}

/// <summary>
/// PostgreSQL SSL modes mirroring <c>Npgsql.SslMode</c> without leaking <c>Npgsql</c> into Core.
/// </summary>
public enum DbSslMode
{
    Disable,
    Allow,
    Prefer,
    Require,
    VerifyCA,
    VerifyFull,
}

/// <summary>
/// Parsing and formatting helpers for <see cref="DbSslMode"/> accepting both Npgsql and libpq tokens.
/// </summary>
public static class DbSslModeParser
{
    public static bool TryParse(string? raw, out DbSslMode sslMode)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "disable":
                sslMode = DbSslMode.Disable;
                return true;
            case "allow":
                sslMode = DbSslMode.Allow;
                return true;
            case "prefer":
                sslMode = DbSslMode.Prefer;
                return true;
            case "require":
                sslMode = DbSslMode.Require;
                return true;
            case "verifyca":
            case "verify-ca":
                sslMode = DbSslMode.VerifyCA;
                return true;
            case "verifyfull":
            case "verify-full":
                sslMode = DbSslMode.VerifyFull;
                return true;
            default:
                sslMode = default;
                return false;
        }
    }
}

/// <summary>
/// Built-in default values for database connection and ingestion tuning (spec §6.2).
/// </summary>
public static class DatabaseDefaults
{
    public const int Port = 5432;
    public const DbSslMode SslMode = DbSslMode.Prefer;
    public const int ConnectTimeoutSeconds = 15;
    public const int CommandTimeoutSeconds = 30;
    public const int MaxPoolSize = 10;
    public const bool AllowOfflineStart = false;
    public const int SpoolSegmentMb = 4;
    public const int SpoolMaxMb = 256;
    public const int BatchSize = 500;
    public const int FlushIntervalMs = 1000;
    public const int MemoryBufferCapacity = 10_000;
    public const int WriteBufferCapacity = 1_000;
    public const int ReconnectMinDelayMs = 1000;
    public const int ReconnectMaxDelayMs = 30_000;
    public const int ReplayBatchSize = 2000;
    public const int ReplayBatchDelayMs = 50;
    public const int ShutdownFlushTimeoutMs = 5000;
}

/// <summary>
/// Resolved database configuration produced by the 5-tier precedence resolver (spec §6.2).
/// </summary>
public sealed record DatabaseOptions(
    string ConnectionString,
    string SanitizedConnectionString,
    int ConnectTimeoutSeconds,
    int CommandTimeoutSeconds,
    int MaxPoolSize,
    bool AllowOfflineStart,
    bool NoAutoMigrate,
    string SpoolDir,
    int SpoolSegmentMb,
    int SpoolMaxMb,
    int BatchSize,
    int FlushIntervalMs,
    int MemoryBufferCapacity,
    int WriteBufferCapacity,
    int ReconnectMinDelayMs,
    int ReconnectMaxDelayMs,
    int ReplayBatchSize,
    int ReplayBatchDelayMs,
    int ShutdownFlushTimeoutMs);

/// <summary>
/// Raw nullable CLI database option values fed into Tier 1 of configuration resolution (spec §6.2).
/// </summary>
public sealed record DbCliConfigInput(
    string? ConfigPath = null,
    string? ConnectionString = null,
    string? Host = null,
    int? Port = null,
    string? Database = null,
    string? Username = null,
    string? Password = null,
    string? SslMode = null,
    bool? NoAutoMigrate = null,
    bool? AllowOfflineStart = null,
    string? SpoolDir = null,
    int? SpoolMaxMb = null,
    int? ShutdownFlushTimeoutMs = null);

/// <summary>
/// Result of resolving 5-tier database configuration (spec §6.2).
/// </summary>
public sealed record DatabaseConfigResolutionResult(
    bool HasDatabaseConfig,
    DatabaseOptions? Options,
    string? ErrorMessage,
    IReadOnlyList<string> SecretsToRedact)
{
    public bool IsValid => ErrorMessage is null;
}

/// <summary>
/// Row model for the <c>sessions</c> table (spec §6.1, §6.3).
/// </summary>
public sealed record SessionRecord(
    Guid SessionId,
    string SessionName,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string Status,
    string CliVersion,
    string HostName,
    string ManifestSha256,
    string ManifestJson);

/// <summary>
/// Row model for the <c>session_tags</c> table (spec §6.3).
/// </summary>
public sealed record SessionTagRecord(
    Guid SessionId,
    int TagId,
    string TagName,
    string BaseTagName,
    string TargetServerName,
    string Address,
    string DataType,
    string Endianness,
    decimal ScaleMultiplier,
    decimal ScaleOffset,
    string? Units,
    string HistoryMode,
    string? Description);

/// <summary>
/// Binds a manifest <see cref="ResolvedTag"/> to its immutable Session-scoped <see cref="SessionTagRecord"/>.
/// </summary>
public sealed record SessionTagBinding(
    SessionTagRecord Record,
    ResolvedTag ResolvedTag);

/// <summary>
/// Deterministic per-Session <c>session_tags</c> catalog assigning 1-based <c>tag_id</c> ordinals
/// to all enabled Tags (including <c>Access = WO</c> Tags for <c>tag_writes</c> FK integrity).
/// </summary>
public sealed class SessionTagCatalog
{
    public SessionTagCatalog(
        IReadOnlyList<SessionTagRecord> tags,
        IReadOnlyDictionary<string, SessionTagBinding> byTagName)
    {
        Tags = tags;
        ByTagName = byTagName;
    }

    public IReadOnlyList<SessionTagRecord> Tags { get; }

    public IReadOnlyDictionary<string, SessionTagBinding> ByTagName { get; }

    public static SessionTagCatalog BuildFromManifest(Guid sessionId, SessionManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var records = new List<SessionTagRecord>(manifest.EnabledTags.Count);
        var byName = new Dictionary<string, SessionTagBinding>(manifest.EnabledTags.Count, StringComparer.OrdinalIgnoreCase);

        var nextTagId = 1;
        foreach (var resolved in manifest.EnabledTags)
        {
            var def = resolved.Definition;
            var record = new SessionTagRecord(
                sessionId,
                nextTagId++,
                resolved.TagName,
                def.BaseTagName,
                resolved.TargetServer.Name,
                def.Address.ToString(),
                RawReadService.ToCanonicalDataTypeToken(def.DataType),
                FormatEndianness(def.Endianness),
                def.Scale.ExactMultiplier ?? (decimal)def.Scale.Multiplier,
                def.Scale.ExactOffset ?? (decimal)def.Scale.Offset,
                def.Units,
                def.HistoryMode.ToString(),
                def.Description);

            records.Add(record);
            byName[resolved.TagName] = new SessionTagBinding(record, resolved);
        }

        return new SessionTagCatalog(records, byName);
    }

    public static string FormatEndianness(RegisterEndianness endianness) => endianness switch
    {
        RegisterEndianness.Abcd => "ABCD",
        RegisterEndianness.Cdab => "CDAB",
        RegisterEndianness.Badc => "BADC",
        RegisterEndianness.Dcba => "DCBA",
        _ => throw new ArgumentOutOfRangeException(nameof(endianness), endianness, "Unsupported register endianness."),
    };
}

/// <summary>
/// Row model for the FK-free <c>tag_samples</c> TimescaleDB hypertable (spec §6.3, ADR 0001).
/// </summary>
public sealed record TagSampleRecord(
    DateTimeOffset Time,
    Guid SessionId,
    int TagId,
    SampleQuality Quality,
    string? QualityDetail,
    double? ValueDouble,
    long? ValueInt,
    decimal? ValueNumeric,
    bool? ValueBool);

/// <summary>
/// Row model for the <c>tag_writes</c> Write Audit Record table (spec §6.3).
/// </summary>
public sealed record WriteAuditRecord(
    Guid WriteId,
    DateTimeOffset Time,
    Guid SessionId,
    int TagId,
    string RequestedValue,
    short FunctionCode,
    bool? Verified,
    bool Succeeded,
    string? ErrorDetail);

/// <summary>
/// Result returned by <c>delete_session(UUID)</c> (spec §6.3).
/// </summary>
public sealed record DeleteSessionResult(long DeletedSamples, long DeletedSessions);

/// <summary>
/// Outcome returned by <see cref="ISchemaMigrator.MigrateAsync"/>.
/// </summary>
public sealed record SchemaMigrationResult(
    bool Succeeded,
    IReadOnlyList<string> ExecutedScripts,
    string? ErrorMessage,
    Exception? Exception = null);

/// <summary>
/// 3-way database error classification used by outage resilience (spec §6.5).
/// </summary>
public enum DbErrorCategory
{
    Transient,
    PermanentData,
    PermanentFatal,
}

/// <summary>
/// Result of classifying a database exception solely from <c>NpgsqlException.IsTransient</c>
/// and <c>PostgresException.SqlState</c> (spec §6.5).
/// </summary>
public readonly record struct DbErrorClassification(
    DbErrorCategory Category,
    string? SqlState,
    bool IsResourcePressure,
    string Reason);

/// <summary>
/// Record kind stored in an Outage Spool segment file (spec §6.5).
/// </summary>
public enum SpoolSegmentKind
{
    Samples,
    Writes,
}

/// <summary>
/// Descriptor for a single append-only NDJSON Outage Spool segment file.
/// </summary>
public sealed record SpoolSegmentInfo(
    string SegmentId,
    SpoolSegmentKind Kind,
    int SequenceNumber,
    long SizeBytes);

/// <summary>
/// Snapshot persisted as <c>session.json</c> inside <c>&lt;spool_dir&gt;/&lt;session_id&gt;/</c> (spec §6.5).
/// </summary>
public sealed record SpoolSessionMetadata(
    SessionRecord Session,
    IReadOnlyList<SessionTagRecord> Tags);

/// <summary>
/// Result returned when appending records to an Outage Spool, including exact eviction counts.
/// </summary>
public sealed record SpoolAppendResult(
    int AppendedCount,
    long EvictedSampleCount,
    long EvictedWriteCount,
    int EvictedSegments,
    long TotalSpoolBytes);

/// <summary>
/// Shutdown accounting summary emitted after <see cref="ITagHistoryWriter.CompleteAsync"/> (spec §6.5).
/// </summary>
public sealed record DbShutdownSummary(
    Guid SessionId,
    DbWriterState FinalState,
    long SamplesFlushed,
    long WritesFlushed,
    long SamplesSpooled,
    long WritesSpooled,
    long SamplesDroppedOverflow,
    long SamplesDroppedPermanent,
    long WritesDroppedOverflow,
    long WritesDroppedPermanent,
    string? SpoolSessionPath,
    bool HasPendingSpool);

/// <summary>
/// Per-Session recovery summary produced by <c>ipsModbusClient db replay</c> (spec §6.5, §7.1).
/// </summary>
public sealed record ReplayedSessionSummary(
    Guid SessionId,
    string SessionName,
    int SegmentsReplayed,
    long SamplesReplayed,
    long WritesReplayed,
    long SamplesDroppedPermanent,
    long WritesDroppedPermanent,
    bool CompletionApplied,
    bool FolderDeleted);

/// <summary>
/// Overall result returned by <c>SpoolReplayService</c>.
/// </summary>
public sealed record SpoolReplayResult(
    string SpoolDir,
    IReadOnlyList<ReplayedSessionSummary> Sessions,
    int SessionsSucceeded,
    int SessionsFailed,
    string? ErrorMessage);
