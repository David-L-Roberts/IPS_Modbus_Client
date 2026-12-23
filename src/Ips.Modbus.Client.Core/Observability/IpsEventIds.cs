using Microsoft.Extensions.Logging;

namespace Ips.Modbus.Client.Core.Observability;

/// <summary>
/// Stable <see cref="EventId"/> ranges for structured <c>[LoggerMessage]</c> events (spec §10.3):
/// 1000–1999 CLI/Config/Session,
/// 2000–2999 Modbus Transport/Connection/Polling,
/// 3000–3999 Writes/Verify/Safety,
/// 4000–4999 Database/Outage Spool/Replay,
/// 5000–5999 Logging/Diagnostics.
/// </summary>
public static class IpsEventIds
{
    // 1000–1999: CLI / Config / Session
    public static readonly EventId CliValidationFailed = new(1001, nameof(CliValidationFailed));
    public static readonly EventId CliUnexpectedError = new(1002, nameof(CliUnexpectedError));
    public static readonly EventId SessionStarted = new(1100, nameof(SessionStarted));
    public static readonly EventId SessionStopped = new(1101, nameof(SessionStopped));
    public static readonly EventId BatchStarted = new(1200, nameof(BatchStarted));
    public static readonly EventId BatchCompleted = new(1201, nameof(BatchCompleted));
    public static readonly EventId BatchStepCompleted = new(1202, nameof(BatchStepCompleted));
    public static readonly EventId BatchStepFailed = new(1203, nameof(BatchStepFailed));
    public static readonly EventId BatchPollingAlreadyActive = new(1204, nameof(BatchPollingAlreadyActive));
    public static readonly EventId BatchPollingSkippedNoReadableTags = new(1205, nameof(BatchPollingSkippedNoReadableTags));

    // 2000–2999: Modbus Transport / Connection / Polling
    public static readonly EventId ModbusTransactionCompleted = new(2000, nameof(ModbusTransactionCompleted));
    public static readonly EventId ModbusTransactionFailed = new(2001, nameof(ModbusTransactionFailed));
    public static readonly EventId ModbusConnectionChanged = new(2100, nameof(ModbusConnectionChanged));
    public static readonly EventId ModbusTransactionRetry = new(2101, nameof(ModbusTransactionRetry));
    public static readonly EventId ModbusPinnedPortAddressInUse = new(2102, nameof(ModbusPinnedPortAddressInUse));
    public static readonly EventId ModbusTargetOffline = new(2103, nameof(ModbusTargetOffline));
    public static readonly EventId ModbusStartupConnectFailed = new(2104, nameof(ModbusStartupConnectFailed));
    public static readonly EventId ModbusPollFallback = new(2200, nameof(ModbusPollFallback));
    public static readonly EventId ModbusPollOverrun = new(2201, nameof(ModbusPollOverrun));
    public static readonly EventId ModbusCoalescingPlanBuilt = new(2202, nameof(ModbusCoalescingPlanBuilt));

    // 3000–3999: Writes / Verify / Safety
    public static readonly EventId WriteExecuted = new(3000, nameof(WriteExecuted));
    public static readonly EventId WriteBlocked = new(3001, nameof(WriteBlocked));
    public static readonly EventId WriteConfirmationDeclined = new(3002, nameof(WriteConfirmationDeclined));
    public static readonly EventId WriteConfirmationOutcome = new(3003, nameof(WriteConfirmationOutcome));
    public static readonly EventId WriteFailed = new(3004, nameof(WriteFailed));
    public static readonly EventId WriteVerifyPassed = new(3010, nameof(WriteVerifyPassed));
    public static readonly EventId WriteVerifyRetry = new(3011, nameof(WriteVerifyRetry));
    public static readonly EventId WriteVerifyFailed = new(3012, nameof(WriteVerifyFailed));

    // 4000–4999: DB / Outage Spool / Replay
    public static readonly EventId DbStateChanged = new(4000, nameof(DbStateChanged));
    public static readonly EventId DbMigrationStarted = new(4001, nameof(DbMigrationStarted));
    public static readonly EventId DbMigrationCompleted = new(4002, nameof(DbMigrationCompleted));
    public static readonly EventId DbMigrationFailed = new(4003, nameof(DbMigrationFailed));
    public static readonly EventId DbSessionRegistered = new(4004, nameof(DbSessionRegistered));
    public static readonly EventId DbSessionCompleted = new(4005, nameof(DbSessionCompleted));
    public static readonly EventId DbBatchFlushed = new(4006, nameof(DbBatchFlushed));
    public static readonly EventId DbOperationFailed = new(4007, nameof(DbOperationFailed));
    public static readonly EventId DbSessionDeleted = new(4008, nameof(DbSessionDeleted));
    public static readonly EventId DbMigrationLog = new(4009, nameof(DbMigrationLog));
    public static readonly EventId DbOutageStatusSummary = new(4010, nameof(DbOutageStatusSummary));
    public static readonly EventId DbResourcePressureAlert = new(4011, nameof(DbResourcePressureAlert));
    public static readonly EventId DbPermanentDataError = new(4012, nameof(DbPermanentDataError));
    public static readonly EventId DbSpoolSegmentEvicted = new(4013, nameof(DbSpoolSegmentEvicted));
    public static readonly EventId DbSpoolDiskErrorFallback = new(4014, nameof(DbSpoolDiskErrorFallback));
    public static readonly EventId DbShutdownSummary = new(4015, nameof(DbShutdownSummary));
    public static readonly EventId DbShutdownSpooledNotice = new(4016, nameof(DbShutdownSpooledNotice));
    public static readonly EventId DbSpoolReplay = new(4100, nameof(DbSpoolReplay));
    public static readonly EventId DbReplaySegmentCompleted = new(4101, nameof(DbReplaySegmentCompleted));
    public static readonly EventId DbReplaySessionCompleted = new(4102, nameof(DbReplaySessionCompleted));
    public static readonly EventId DbReplayFailed = new(4103, nameof(DbReplayFailed));

    // 5000–5999: Logging / Diagnostics
    public static readonly EventId FileLoggingStarted = new(5000, nameof(FileLoggingStarted));
    public static readonly EventId FileLoggingDisabled = new(5001, nameof(FileLoggingDisabled));
    public static readonly EventId LogEntriesDropped = new(5002, nameof(LogEntriesDropped));
    public static readonly EventId OutFileWriteFailed = new(5003, nameof(OutFileWriteFailed));
    public static readonly EventId OutFileDisabled = new(5004, nameof(OutFileDisabled));
    public static readonly EventId HexDumpMirrored = new(5010, nameof(HexDumpMirrored));
}
