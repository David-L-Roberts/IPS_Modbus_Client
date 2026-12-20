namespace Ips.Modbus.Client.Core.Observability;

/// <summary>
/// Canonical <see cref="System.Diagnostics.Activity"/> span names for IPS Modbus Client (spec §10.2).
/// </summary>
public static class IpsActivityNames
{
    public const string ModbusPollCycle = "modbus.poll_cycle";
    public const string ModbusTransaction = "modbus.transaction";
    public const string ModbusWrite = "modbus.write";
    public const string DbFlushBatch = "db.flush_batch";
    public const string DbReplaySegment = "db.replay_segment";
    public const string BatchRun = "batch.run";
    public const string BatchStep = "batch.step";

    public static IReadOnlyList<string> All { get; } =
    [
        ModbusPollCycle,
        ModbusTransaction,
        ModbusWrite,
        DbFlushBatch,
        DbReplaySegment,
        BatchRun,
        BatchStep,
    ];
}

/// <summary>
/// Canonical <see cref="System.Diagnostics.Metrics.Meter"/> instrument names for IPS Modbus Client (spec §10.2).
/// </summary>
public static class IpsMetricNames
{
    public const string ModbusTransactions = "ips.modbus.client.transactions";
    public const string ModbusTransactionDuration = "ips.modbus.client.transaction.duration";
    public const string ModbusRetries = "ips.modbus.client.retries";
    public const string ModbusReconnects = "ips.modbus.client.reconnects";
    public const string ModbusPollOverruns = "ips.modbus.client.poll.overruns";
    public const string ModbusConnectionsOnline = "ips.modbus.client.connections.online";

    public const string DbSamplesWritten = "ips.db.samples.written";
    public const string DbSamplesBuffered = "ips.db.samples.buffered";
    public const string DbSpoolBytes = "ips.db.spool.bytes";
    public const string DbSamplesDropped = "ips.db.samples.dropped";
    public const string DbOutageActive = "ips.db.outage.active";
    public const string DbReconnectAttempts = "ips.db.reconnect.attempts";
    public const string DbReplayActive = "ips.db.replay.active";
    public const string DbWritesAudited = "ips.db.writes.audited";

    public static IReadOnlyList<string> All { get; } =
    [
        ModbusTransactions,
        ModbusTransactionDuration,
        ModbusRetries,
        ModbusReconnects,
        ModbusPollOverruns,
        ModbusConnectionsOnline,
        DbSamplesWritten,
        DbSamplesBuffered,
        DbSpoolBytes,
        DbSamplesDropped,
        DbOutageActive,
        DbReconnectAttempts,
        DbReplayActive,
        DbWritesAudited,
    ];
}

/// <summary>
/// Canonical correlation attribute keys (spec §10.2).
/// </summary>
public static class IpsTelemetryAttributes
{
    public const string SessionId = "session_id";
    public const string SessionName = "session_name";
    public const string TargetServer = "target_server";
    public const string ServerAddress = "server_address";
    public const string ServerPort = "server_port";
    public const string UnitId = "unit_id";
    public const string FunctionCode = "function_code";
    public const string TransactionId = "transaction_id";
    public const string TagName = "tag_name";
    public const string ModbusExceptionCode = "modbus_exception_code";
    public const string ExceptionCode = "exception_code";
    public const string Outcome = "outcome";
    public const string DbState = "db_state";
    public const string Reason = "reason";
    public const string RttMs = "rtt_ms";
}

/// <summary>
/// Enforces the spec §10.2 cardinality guardrail preventing high-cardinality keys from attaching to metrics.
/// </summary>
public static class MetricTagGuard
{
    private static readonly HashSet<string> HighCardinalityKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        IpsTelemetryAttributes.SessionId,
        IpsTelemetryAttributes.TransactionId,
        IpsTelemetryAttributes.TagName,
    };

    private static readonly HashSet<string> AllowedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        IpsTelemetryAttributes.TargetServer,
        IpsTelemetryAttributes.UnitId,
        IpsTelemetryAttributes.FunctionCode,
        IpsTelemetryAttributes.Outcome,
        IpsTelemetryAttributes.ExceptionCode,
        IpsTelemetryAttributes.DbState,
        IpsTelemetryAttributes.Reason,
    };

    public static void EnsureAllowedKey(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        if (HighCardinalityKeys.Contains(key))
        {
            throw new ArgumentException(
                $"Metric dimension '{key}' is forbidden by the cardinality guardrail. Attach high-cardinality keys only to logs and Activity spans.",
                nameof(key));
        }

        if (!AllowedKeys.Contains(key))
        {
            throw new ArgumentException(
                $"Metric dimension '{key}' is not in the bounded metric dimension allowlist.",
                nameof(key));
        }
    }

    public static void Validate(params KeyValuePair<string, object?>[] tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        foreach (var tag in tags)
        {
            EnsureAllowedKey(tag.Key);
        }
    }
}
