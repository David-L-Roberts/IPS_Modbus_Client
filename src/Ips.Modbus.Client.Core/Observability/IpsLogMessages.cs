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
        EventId = 3000,
        Level = LogLevel.Information,
        Message = "Modbus write target={target_server} tag={tag_name} outcome={outcome}")]
    public static partial void WriteExecuted(ILogger logger, string target_server, string tag_name, string outcome);

    [LoggerMessage(
        EventId = 4000,
        Level = LogLevel.Information,
        Message = "Database state transitioned db_state={db_state} reason={reason}")]
    public static partial void DbStateChanged(ILogger logger, string db_state, string reason);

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
}
