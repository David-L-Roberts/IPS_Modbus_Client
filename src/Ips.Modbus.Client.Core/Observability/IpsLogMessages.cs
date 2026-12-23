using Microsoft.Extensions.Logging;

namespace Ips.Modbus.Client.Core.Observability;

/// <summary>
/// Compile-time <see cref="LoggerMessageAttribute"/> events across all documented IPS <c>EventId</c>
/// ranges using canonical <c>snake_case</c> correlation attribute keys (spec §10.2–§10.3).
/// </summary>
public static partial class IpsLogMessages
{
    [LoggerMessage(
        EventId = 1001,
        Level = LogLevel.Error,
        Message = "Validation error: {reason}")]
    public static partial void CliValidationFailed(ILogger logger, string reason);

    [LoggerMessage(
        EventId = 1002,
        Level = LogLevel.Error,
        Message = "Unexpected error: {reason}")]
    public static partial void CliUnexpectedError(ILogger logger, string reason);

    [LoggerMessage(
        EventId = 1100,
        Level = LogLevel.Information,
        Message = "Session started session_id={session_id} session_name={session_name}")]
    public static partial void SessionStarted(ILogger logger, string session_id, string session_name);

    [LoggerMessage(
        EventId = 1101,
        Level = LogLevel.Information,
        Message = "Session stopped session_id={session_id} session_name={session_name}")]
    public static partial void SessionStopped(ILogger logger, string session_id, string session_name);

    [LoggerMessage(
        EventId = 1200,
        Level = LogLevel.Information,
        Message = "Batch started batch_name={batch_name} steps={step_count} on_error={on_error} session_id={session_id}")]
    public static partial void BatchStarted(ILogger logger, string batch_name, int step_count, string on_error, string session_id);

    [LoggerMessage(
        EventId = 1201,
        Level = LogLevel.Information,
        Message = "Batch completed batch_name={batch_name} passed={passed} failed={failed} skipped={skipped} exit_code={exit_code} duration_ms={duration_ms:F1}")]
    public static partial void BatchCompleted(ILogger logger, string batch_name, int passed, int failed, int skipped, int exit_code, double duration_ms);

    [LoggerMessage(
        EventId = 1202,
        Level = LogLevel.Information,
        Message = "Batch step completed step={step_index} name={step_name} op={op} status={status} duration_ms={duration_ms:F1}")]
    public static partial void BatchStepCompleted(ILogger logger, int step_index, string step_name, string op, string status, double duration_ms);

    [LoggerMessage(
        EventId = 1203,
        Level = LogLevel.Warning,
        Message = "Batch step failed step={step_index} name={step_name} op={op} error_category={error_category} error={error}")]
    public static partial void BatchStepFailed(ILogger logger, int step_index, string step_name, string op, string error_category, string error);

    [LoggerMessage(
        EventId = 1204,
        Level = LogLevel.Warning,
        Message = "Batch start_polling skipped: Target Server '{target_server}' is already polling.")]
    public static partial void BatchPollingAlreadyActive(ILogger logger, string target_server);

    [LoggerMessage(
        EventId = 1205,
        Level = LogLevel.Warning,
        Message = "Batch start_polling skipped: Target Server '{target_server}' has zero readable (RO/RW) Tags.")]
    public static partial void BatchPollingSkippedNoReadableTags(ILogger logger, string target_server);

    [LoggerMessage(
        EventId = 2000,
        Level = LogLevel.Debug,
        Message = "Modbus transaction {outcome} target={target_server} tid={transaction_id} uid={unit_id} fc={function_code} rtt={rtt_ms:F2}ms {detail}")]
    public static partial void ModbusTransactionCompleted(
        ILogger logger,
        string target_server,
        string transaction_id,
        byte unit_id,
        string function_code,
        string outcome,
        double rtt_ms,
        string detail);

    [LoggerMessage(
        EventId = 2001,
        Level = LogLevel.Debug,
        Message = "Modbus transaction {outcome} target={target_server} tid={transaction_id} uid={unit_id} fc={function_code} rtt={rtt_ms:F2}ms error={detail}")]
    public static partial void ModbusTransactionFailed(
        ILogger logger,
        string target_server,
        string transaction_id,
        byte unit_id,
        string function_code,
        string outcome,
        double rtt_ms,
        string detail);

    [LoggerMessage(
        EventId = 2100,
        Level = LogLevel.Information,
        Message = "Modbus connection state target={target_server} state={state}")]
    public static partial void ModbusConnectionChanged(ILogger logger, string target_server, string state);

    [LoggerMessage(
        EventId = 2101,
        Level = LogLevel.Debug,
        Message = "Modbus retry {attempt}/{max_retries} target={target_server} uid={unit_id} fc={function_code} outcome={outcome} reason={reason}")]
    public static partial void ModbusTransactionRetry(
        ILogger logger,
        string target_server,
        byte unit_id,
        string function_code,
        int attempt,
        int max_retries,
        string outcome,
        string reason);

    [LoggerMessage(
        EventId = 2102,
        Level = LogLevel.Warning,
        Message = "Pinned client_port={client_port} unavailable connecting to target={target_server} (likely TCP TIME_WAIT lockout); retrying in {reconnect_delay_ms}ms: {reason}")]
    public static partial void ModbusPinnedPortAddressInUse(
        ILogger logger,
        string target_server,
        int client_port,
        int reconnect_delay_ms,
        string reason);

    [LoggerMessage(
        EventId = 2103,
        Level = LogLevel.Warning,
        Message = "Modbus target Offline target={target_server} reason={reason} reconnect_delay_ms={reconnect_delay_ms}")]
    public static partial void ModbusTargetOffline(
        ILogger logger,
        string target_server,
        string reason,
        int reconnect_delay_ms);

    [LoggerMessage(
        EventId = 2104,
        Level = LogLevel.Warning,
        Message = "Target connection unreachable at startup target={target_server} reason={reason} reconnect_delay_ms={reconnect_delay_ms}")]
    public static partial void ModbusStartupConnectFailed(
        ILogger logger,
        string target_server,
        string reason,
        int reconnect_delay_ms);

    [LoggerMessage(
        EventId = 2200,
        Level = LogLevel.Warning,
        Message = "Adaptive 0x02 fallback: splitting coalesced block {block_id} ({address_range}) on target={target_server} into single-span reads for tags=[{tags}]")]
    public static partial void ModbusPollFallback(
        ILogger logger,
        string target_server,
        string block_id,
        string address_range,
        string tags);

    [LoggerMessage(
        EventId = 2201,
        Level = LogLevel.Warning,
        Message = "Poll cycle overrun target={target_server} cycle_ms={cycle_ms:F1} period_ms={period_ms} skipped_ticks={skipped_ticks}")]
    public static partial void ModbusPollOverrun(
        ILogger logger,
        string target_server,
        double cycle_ms,
        int period_ms,
        long skipped_ticks);

    [LoggerMessage(
        EventId = 2202,
        Level = LogLevel.Debug,
        Message = "Coalescing plan built target={target_server} tags={tag_count} blocks={block_count}")]
    public static partial void ModbusCoalescingPlanBuilt(
        ILogger logger,
        string target_server,
        int tag_count,
        int block_count);

    [LoggerMessage(
        EventId = 3000,
        Level = LogLevel.Information,
        Message = "Modbus write executed target={target_server} uid={unit_id} tag={tag_name} address={address} fc={function_code} outcome={outcome} rtt={rtt_ms:F2}ms raw={raw_hex}")]
    public static partial void WriteExecuted(
        ILogger logger,
        string target_server,
        byte unit_id,
        string tag_name,
        string address,
        string function_code,
        string outcome,
        double rtt_ms,
        string raw_hex);

    [LoggerMessage(
        EventId = 3001,
        Level = LogLevel.Warning,
        Message = "Modbus write blocked by safety policy target={target_server} address={address} fc={function_code} reason={reason}")]
    public static partial void WriteBlocked(
        ILogger logger,
        string target_server,
        string address,
        string function_code,
        string reason);

    [LoggerMessage(
        EventId = 3002,
        Level = LogLevel.Warning,
        Message = "Modbus write declined at confirmation prompt target={target_server} address={address} fc={function_code}")]
    public static partial void WriteConfirmationDeclined(
        ILogger logger,
        string target_server,
        string address,
        string function_code);

    [LoggerMessage(
        EventId = 3003,
        Level = LogLevel.Information,
        Message = "Modbus write confirmation {confirmation_result} target={target_server} address={address} fc={function_code}")]
    public static partial void WriteConfirmationOutcome(
        ILogger logger,
        string confirmation_result,
        string target_server,
        string address,
        string function_code);

    [LoggerMessage(
        EventId = 3004,
        Level = LogLevel.Error,
        Message = "Modbus write failed target={target_server} uid={unit_id} address={address} fc={function_code} outcome={outcome} error={reason}")]
    public static partial void WriteFailed(
        ILogger logger,
        string target_server,
        byte unit_id,
        string address,
        string function_code,
        string outcome,
        string reason);

    [LoggerMessage(
        EventId = 3010,
        Level = LogLevel.Information,
        Message = "Modbus write verify passed target={target_server} address={address} attempts={attempts} read_back={raw_hex}")]
    public static partial void WriteVerifyPassed(
        ILogger logger,
        string target_server,
        string address,
        int attempts,
        string raw_hex);

    [LoggerMessage(
        EventId = 3011,
        Level = LogLevel.Warning,
        Message = "Modbus write verify retry {attempt}/{max_attempts} target={target_server} address={address} reason={reason}")]
    public static partial void WriteVerifyRetry(
        ILogger logger,
        string target_server,
        string address,
        int attempt,
        int max_attempts,
        string reason);

    [LoggerMessage(
        EventId = 3012,
        Level = LogLevel.Error,
        Message = "Modbus write verify failed target={target_server} address={address} attempts={attempts} reason={reason}")]
    public static partial void WriteVerifyFailed(
        ILogger logger,
        string target_server,
        string address,
        int attempts,
        string reason);

    [LoggerMessage(
        EventId = 4000,
        Level = LogLevel.Information,
        Message = "Database state transitioned db_state={db_state} reason={reason}")]
    public static partial void DbStateChanged(ILogger logger, string db_state, string reason);

    [LoggerMessage(
        EventId = 4001,
        Level = LogLevel.Information,
        Message = "Starting database schema migrations.")]
    public static partial void DbMigrationStarted(ILogger logger);

    [LoggerMessage(
        EventId = 4002,
        Level = LogLevel.Information,
        Message = "Database schema migrations completed scripts_executed={scripts_executed}")]
    public static partial void DbMigrationCompleted(ILogger logger, int scripts_executed);

    [LoggerMessage(
        EventId = 4003,
        Level = LogLevel.Error,
        Message = "Database schema migration failed: {reason}")]
    public static partial void DbMigrationFailed(ILogger logger, string reason);

    [LoggerMessage(
        EventId = 4004,
        Level = LogLevel.Information,
        Message = "Session registered in database session_id={session_id} session_name={session_name} tags={tag_count}")]
    public static partial void DbSessionRegistered(ILogger logger, string session_id, string session_name, int tag_count);

    [LoggerMessage(
        EventId = 4005,
        Level = LogLevel.Information,
        Message = "Session completed in database session_id={session_id} status={status} samples_written={samples_written} writes_audited={writes_audited}")]
    public static partial void DbSessionCompleted(ILogger logger, string session_id, string status, long samples_written, long writes_audited);

    [LoggerMessage(
        EventId = 4006,
        Level = LogLevel.Debug,
        Message = "Database batch flushed session_id={session_id} db_state={db_state} record_kind={record_kind} count={count}")]
    public static partial void DbBatchFlushed(ILogger logger, string session_id, string db_state, string record_kind, int count);

    [LoggerMessage(
        EventId = 4007,
        Level = LogLevel.Error,
        Message = "Database operation failed operation={operation}: {reason}")]
    public static partial void DbOperationFailed(ILogger logger, string operation, string reason);

    [LoggerMessage(
        EventId = 4008,
        Level = LogLevel.Information,
        Message = "Deleted session session_id={session_id} deleted_sessions={deleted_sessions} deleted_samples={deleted_samples}")]
    public static partial void DbSessionDeleted(ILogger logger, string session_id, long deleted_sessions, long deleted_samples);

    [LoggerMessage(
        EventId = 4009,
        Level = LogLevel.Debug,
        Message = "DbUp: {message}")]
    public static partial void DbMigrationLog(ILogger logger, string message);

    [LoggerMessage(
        EventId = 4010,
        Level = LogLevel.Warning,
        Message = "Database status summary db_state={db_state} buffered_samples={buffered_samples} buffered_writes={buffered_writes} spool_bytes={spool_bytes} dropped_overflow={dropped_overflow} dropped_permanent={dropped_permanent}")]
    public static partial void DbOutageStatusSummary(
        ILogger logger,
        string db_state,
        long buffered_samples,
        long buffered_writes,
        long spool_bytes,
        long dropped_overflow,
        long dropped_permanent);

    [LoggerMessage(
        EventId = 4011,
        Level = LogLevel.Error,
        Message = "Database resource pressure alert sql_state={sql_state}: {reason}")]
    public static partial void DbResourcePressureAlert(ILogger logger, string sql_state, string reason);

    [LoggerMessage(
        EventId = 4012,
        Level = LogLevel.Error,
        Message = "Database permanent data/constraint error sql_state={sql_state} record_kind={record_kind} dropped_count={dropped_count}: {reason}")]
    public static partial void DbPermanentDataError(
        ILogger logger,
        string sql_state,
        string record_kind,
        int dropped_count,
        string reason);

    [LoggerMessage(
        EventId = 4013,
        Level = LogLevel.Warning,
        Message = "Outage Spool cap reached; evicted oldest segment(s) session_id={session_id} evicted_segments={evicted_segments} evicted_samples={evicted_samples} evicted_writes={evicted_writes} spool_bytes={spool_bytes}")]
    public static partial void DbSpoolSegmentEvicted(
        ILogger logger,
        string session_id,
        int evicted_segments,
        long evicted_samples,
        long evicted_writes,
        long spool_bytes);

    [LoggerMessage(
        EventId = 4014,
        Level = LogLevel.Error,
        Message = "Outage Spool disk I/O error; falling back to in-memory drop-oldest ring buffer session_id={session_id}: {reason}")]
    public static partial void DbSpoolDiskErrorFallback(ILogger logger, string session_id, string reason);

    [LoggerMessage(
        EventId = 4015,
        Level = LogLevel.Information,
        Message = "Database shutdown summary session_id={session_id} db_state={db_state} samples_flushed={samples_flushed} writes_flushed={writes_flushed} samples_spooled={samples_spooled} writes_spooled={writes_spooled} samples_dropped_overflow={samples_dropped_overflow} samples_dropped_permanent={samples_dropped_permanent} writes_dropped_overflow={writes_dropped_overflow} writes_dropped_permanent={writes_dropped_permanent}")]
    public static partial void DbShutdownSummary(
        ILogger logger,
        string session_id,
        string db_state,
        long samples_flushed,
        long writes_flushed,
        long samples_spooled,
        long writes_spooled,
        long samples_dropped_overflow,
        long samples_dropped_permanent,
        long writes_dropped_overflow,
        long writes_dropped_permanent);

    [LoggerMessage(
        EventId = 4016,
        Level = LogLevel.Warning,
        Message = "Unflushed data preserved in Outage Spool session_id={session_id} path={spool_path}. Run: ipsModbusClient db replay --spool-dir \"{spool_dir}\"")]
    public static partial void DbShutdownSpooledNotice(
        ILogger logger,
        string session_id,
        string spool_path,
        string spool_dir);

    [LoggerMessage(
        EventId = 4101,
        Level = LogLevel.Information,
        Message = "Replayed Outage Spool segment session_id={session_id} segment_name={segment_name} record_kind={record_kind} rows_replayed={rows_replayed}")]
    public static partial void DbReplaySegmentCompleted(
        ILogger logger,
        string session_id,
        string segment_name,
        string record_kind,
        long rows_replayed);

    [LoggerMessage(
        EventId = 4102,
        Level = LogLevel.Information,
        Message = "Completed Outage Spool replay for session_id={session_id} session_name={session_name} segments_replayed={segments_replayed} samples_replayed={samples_replayed} writes_replayed={writes_replayed}")]
    public static partial void DbReplaySessionCompleted(
        ILogger logger,
        string session_id,
        string session_name,
        int segments_replayed,
        long samples_replayed,
        long writes_replayed);

    [LoggerMessage(
        EventId = 4103,
        Level = LogLevel.Error,
        Message = "Outage Spool replay failed session_id={session_id}: {reason}")]
    public static partial void DbReplayFailed(ILogger logger, string session_id, string reason);

    [LoggerMessage(
        EventId = 5000,
        Level = LogLevel.Information,
        Message = "File logging started path={log_path} format={log_format}")]
    public static partial void FileLoggingStarted(ILogger logger, string log_path, string log_format);

    [LoggerMessage(
        EventId = 5001,
        Level = LogLevel.Warning,
        Message = "File logging disabled due to I/O error: {reason}")]
    public static partial void FileLoggingDisabled(ILogger logger, string reason);

    [LoggerMessage(
        EventId = 5002,
        Level = LogLevel.Warning,
        Message = "Dropped {dropped_count} log entries due to bounded queue overflow.")]
    public static partial void LogEntriesDropped(ILogger logger, long dropped_count);

    [LoggerMessage(
        EventId = 5003,
        Level = LogLevel.Error,
        Message = "Failed writing --out file path={out_path}: {reason}")]
    public static partial void OutFileWriteFailed(ILogger logger, string out_path, string reason);

    [LoggerMessage(
        EventId = 5004,
        Level = LogLevel.Warning,
        Message = "Disabling --out file path={out_path} due to write error (polling continues): {reason}")]
    public static partial void OutFileDisabled(ILogger logger, string out_path, string reason);
}
