using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core.Observability;

/// <summary>
/// BCL-only OpenTelemetry instrumentation host owning the single <see cref="System.Diagnostics.ActivitySource"/>
/// and <see cref="System.Diagnostics.Metrics.Meter"/> for <c>IPS.Modbus.Client</c> (spec §10.1–§10.2).
/// </summary>
public sealed class IpsTelemetry : IDisposable
{
    public const string InstrumentationScopeName = "IPS.Modbus.Client";

    private readonly SecretRedactor _redactor;
    private readonly Counter<long> _transactionsCounter;
    private readonly Histogram<double> _transactionDurationHistogram;
    private readonly Counter<long> _retriesCounter;
    private readonly Counter<long> _reconnectsCounter;
    private readonly Counter<long> _pollOverrunsCounter;
    private readonly Counter<long> _dbSamplesWrittenCounter;
    private readonly Counter<long> _dbSamplesDroppedCounter;
    private readonly Counter<long> _dbReconnectAttemptsCounter;
    private readonly Counter<long> _dbWritesAuditedCounter;

    private Func<int> _connectionsOnlineObserver = static () => 0;
    private Func<long> _dbSamplesBufferedObserver = static () => 0;
    private Func<long> _dbSpoolBytesObserver = static () => 0;
    private Func<int> _dbOutageActiveObserver = static () => 0;
    private Func<int> _dbReplayActiveObserver = static () => 0;

    public IpsResourceInfo Resource { get; }

    public ActivitySource ActivitySource { get; }

    public Meter Meter { get; }

    public IpsTelemetry(IpsResourceInfo resource, SecretRedactor? redactor = null)
    {
        ArgumentNullException.ThrowIfNull(resource);

        Resource = resource;
        _redactor = redactor ?? SecretRedactor.Default;
        ActivitySource = new ActivitySource(InstrumentationScopeName, resource.Version);
        Meter = new Meter(InstrumentationScopeName, resource.Version);

        _transactionsCounter = Meter.CreateCounter<long>(
            IpsMetricNames.ModbusTransactions,
            unit: "{transaction}",
            description: "Total completed Modbus transactions.");
        _transactionDurationHistogram = Meter.CreateHistogram<double>(
            IpsMetricNames.ModbusTransactionDuration,
            unit: "ms",
            description: "Modbus wire transaction round-trip duration in milliseconds.");
        _retriesCounter = Meter.CreateCounter<long>(
            IpsMetricNames.ModbusRetries,
            unit: "{retry}",
            description: "Total Modbus transaction retries.");
        _reconnectsCounter = Meter.CreateCounter<long>(
            IpsMetricNames.ModbusReconnects,
            unit: "{reconnect}",
            description: "Total Modbus TCP reconnect attempts.");
        _pollOverrunsCounter = Meter.CreateCounter<long>(
            IpsMetricNames.ModbusPollOverruns,
            unit: "{overrun}",
            description: "Total Modbus poll cycle schedule overruns.");
        Meter.CreateObservableGauge<int>(
            IpsMetricNames.ModbusConnectionsOnline,
            observeValue: () => _connectionsOnlineObserver(),
            unit: "{connection}",
            description: "Current number of online Modbus TCP connections.");

        _dbSamplesWrittenCounter = Meter.CreateCounter<long>(
            IpsMetricNames.DbSamplesWritten,
            unit: "{sample}",
            description: "Total tag samples persisted to TimescaleDB.");
        Meter.CreateObservableGauge<long>(
            IpsMetricNames.DbSamplesBuffered,
            observeValue: () => _dbSamplesBufferedObserver(),
            unit: "{sample}",
            description: "Current number of buffered tag samples.");
        Meter.CreateObservableGauge<long>(
            IpsMetricNames.DbSpoolBytes,
            observeValue: () => _dbSpoolBytesObserver(),
            unit: "By",
            description: "Current Outage Spool disk usage in bytes.");
        _dbSamplesDroppedCounter = Meter.CreateCounter<long>(
            IpsMetricNames.DbSamplesDropped,
            unit: "{sample}",
            description: "Total dropped tag samples (reason = overflow | permanent).");
        Meter.CreateObservableGauge<int>(
            IpsMetricNames.DbOutageActive,
            observeValue: () => _dbOutageActiveObserver(),
            unit: "{state}",
            description: "1 while database outage mode is active, 0 otherwise.");
        _dbReconnectAttemptsCounter = Meter.CreateCounter<long>(
            IpsMetricNames.DbReconnectAttempts,
            unit: "{attempt}",
            description: "Total database reconnection attempts.");
        Meter.CreateObservableGauge<int>(
            IpsMetricNames.DbReplayActive,
            observeValue: () => _dbReplayActiveObserver(),
            unit: "{state}",
            description: "1 while Outage Spool replay is active, 0 otherwise.");
        _dbWritesAuditedCounter = Meter.CreateCounter<long>(
            IpsMetricNames.DbWritesAudited,
            unit: "{write}",
            description: "Total write audit records persisted.");
    }

    public void SetConnectionsOnlineObserver(Func<int> observer) =>
        _connectionsOnlineObserver = observer ?? throw new ArgumentNullException(nameof(observer));

    public void SetDbSamplesBufferedObserver(Func<long> observer) =>
        _dbSamplesBufferedObserver = observer ?? throw new ArgumentNullException(nameof(observer));

    public void SetDbSpoolBytesObserver(Func<long> observer) =>
        _dbSpoolBytesObserver = observer ?? throw new ArgumentNullException(nameof(observer));

    public void SetDbOutageActiveObserver(Func<int> observer) =>
        _dbOutageActiveObserver = observer ?? throw new ArgumentNullException(nameof(observer));

    public void SetDbReplayActiveObserver(Func<int> observer) =>
        _dbReplayActiveObserver = observer ?? throw new ArgumentNullException(nameof(observer));

    public Activity? StartModbusPollCycleActivity(
        string targetServer,
        byte unitId,
        long tickIndex,
        int blockCount,
        string? sessionId = null,
        string? sessionName = null)
    {
        var activity = ActivitySource.StartActivity(
            IpsActivityNames.ModbusPollCycle,
            ActivityKind.Internal);

        if (activity is null)
        {
            return null;
        }

        var (serverAddress, serverPort) = SplitTarget(targetServer);
        activity.SetTag(IpsTelemetryAttributes.TargetServer, targetServer);
        activity.SetTag(IpsTelemetryAttributes.ServerAddress, serverAddress);
        if (serverPort is not null)
        {
            activity.SetTag(IpsTelemetryAttributes.ServerPort, serverPort.Value);
        }

        activity.SetTag(IpsTelemetryAttributes.UnitId, unitId);
        activity.SetTag("poll_tick", tickIndex);
        activity.SetTag("block_count", blockCount);

        if (!string.IsNullOrEmpty(sessionId))
        {
            activity.SetTag(IpsTelemetryAttributes.SessionId, sessionId);
        }

        if (!string.IsNullOrEmpty(sessionName))
        {
            activity.SetTag(IpsTelemetryAttributes.SessionName, sessionName);
        }

        return activity;
    }

    public void CompleteModbusPollCycleActivity(
        Activity? activity,
        bool succeeded,
        int samplesEmitted,
        string outcome,
        string? errorMessage = null)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetTag("samples_emitted", samplesEmitted);
        activity.SetTag(IpsTelemetryAttributes.Outcome, outcome);

        if (succeeded)
        {
            activity.SetStatus(ActivityStatusCode.Ok);
        }
        else
        {
            activity.SetStatus(ActivityStatusCode.Error, _redactor.Redact(errorMessage ?? outcome));
        }
    }

    public Activity? StartModbusTransactionActivity(
        ModbusTransactionDiagnostics diagnostics,
        string? sessionId = null,
        string? tagName = null)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);

        var activity = ActivitySource.StartActivity(
            IpsActivityNames.ModbusTransaction,
            ActivityKind.Client,
            Activity.Current?.Context ?? default,
            tags: null,
            links: null,
            startTime: diagnostics.TxTimestamp);

        if (activity is null)
        {
            return null;
        }

        var outcome = diagnostics.Outcome.ToString();
        SetCommonModbusActivityTags(activity, diagnostics.Target, diagnostics.UnitId, diagnostics.FunctionCode, sessionId, tagName);
        activity.SetTag(IpsTelemetryAttributes.TransactionId, diagnostics.TransactionId);
        activity.SetTag(IpsTelemetryAttributes.Outcome, outcome);
        activity.SetTag(IpsTelemetryAttributes.RttMs, diagnostics.Rtt.TotalMilliseconds);

        if (diagnostics.ExceptionCode is { } exceptionCode)
        {
            activity.SetTag(IpsTelemetryAttributes.ModbusExceptionCode, FormatExceptionCode(exceptionCode));
        }

        if (diagnostics.Outcome == ModbusOutcomeKind.Success)
        {
            activity.SetStatus(ActivityStatusCode.Ok);
        }
        else
        {
            var description = _redactor.Redact(diagnostics.ErrorMessage ?? outcome);
            activity.SetStatus(ActivityStatusCode.Error, description);
        }

        activity.SetEndTime(diagnostics.RxTimestamp.UtcDateTime);
        return activity;
    }

    public Activity? StartModbusWriteActivity(
        string targetServer,
        byte unitId,
        ModbusFunctionCode functionCode,
        string? sessionId = null,
        string? tagName = null)
    {
        var activity = ActivitySource.StartActivity(
            IpsActivityNames.ModbusWrite,
            ActivityKind.Internal);

        if (activity is null)
        {
            return null;
        }

        SetCommonModbusActivityTags(activity, targetServer, unitId, functionCode, sessionId, tagName);
        return activity;
    }

    private static void SetCommonModbusActivityTags(
        Activity activity,
        string targetServer,
        byte unitId,
        ModbusFunctionCode functionCode,
        string? sessionId,
        string? tagName)
    {
        var (serverAddress, serverPort) = SplitTarget(targetServer);
        activity.SetTag(IpsTelemetryAttributes.TargetServer, targetServer);
        activity.SetTag(IpsTelemetryAttributes.ServerAddress, serverAddress);
        if (serverPort is not null)
        {
            activity.SetTag(IpsTelemetryAttributes.ServerPort, serverPort.Value);
        }

        activity.SetTag(IpsTelemetryAttributes.UnitId, unitId);
        activity.SetTag(IpsTelemetryAttributes.FunctionCode, FormatFunctionCode(functionCode));

        if (!string.IsNullOrEmpty(sessionId))
        {
            activity.SetTag(IpsTelemetryAttributes.SessionId, sessionId);
        }

        if (!string.IsNullOrEmpty(tagName))
        {
            activity.SetTag(IpsTelemetryAttributes.TagName, tagName);
        }
    }

    public void CompleteModbusWriteActivity(
        Activity? activity,
        bool succeeded,
        string outcome,
        double rttMs,
        ModbusExceptionCode? exceptionCode = null,
        string? errorMessage = null)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetTag(IpsTelemetryAttributes.Outcome, outcome);
        activity.SetTag(IpsTelemetryAttributes.RttMs, rttMs);
        if (exceptionCode is { } code)
        {
            activity.SetTag(IpsTelemetryAttributes.ModbusExceptionCode, FormatExceptionCode(code));
        }

        if (succeeded)
        {
            activity.SetStatus(ActivityStatusCode.Ok);
        }
        else
        {
            activity.SetStatus(ActivityStatusCode.Error, _redactor.Redact(errorMessage ?? outcome));
        }
    }

    public Activity? StartDbFlushBatchActivity(
        string sessionId,
        string sessionName,
        int batchSize,
        string dbState,
        string recordKind = "samples")
    {
        var activity = ActivitySource.StartActivity(
            IpsActivityNames.DbFlushBatch,
            ActivityKind.Client);

        if (activity is null)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(sessionId))
        {
            activity.SetTag(IpsTelemetryAttributes.SessionId, sessionId);
        }

        if (!string.IsNullOrEmpty(sessionName))
        {
            activity.SetTag(IpsTelemetryAttributes.SessionName, sessionName);
        }

        activity.SetTag(IpsTelemetryAttributes.DbState, dbState);
        activity.SetTag("batch_size", batchSize);
        activity.SetTag("record_kind", recordKind);
        return activity;
    }

    public void CompleteDbFlushBatchActivity(
        Activity? activity,
        bool succeeded,
        int rowsWritten,
        string? errorMessage = null)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetTag("rows_written", rowsWritten);
        if (succeeded)
        {
            activity.SetStatus(ActivityStatusCode.Ok);
        }
        else
        {
            activity.SetStatus(ActivityStatusCode.Error, _redactor.Redact(errorMessage ?? "Database flush failed."));
        }
    }

    public Activity? StartDbReplaySegmentActivity(
        string sessionId,
        string sessionName,
        string segmentName,
        string recordKind,
        int recordCount,
        string dbState)
    {
        var activity = ActivitySource.StartActivity(
            IpsActivityNames.DbReplaySegment,
            ActivityKind.Client);

        if (activity is null)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(sessionId))
        {
            activity.SetTag(IpsTelemetryAttributes.SessionId, sessionId);
        }

        if (!string.IsNullOrEmpty(sessionName))
        {
            activity.SetTag(IpsTelemetryAttributes.SessionName, sessionName);
        }

        activity.SetTag(IpsTelemetryAttributes.DbState, dbState);
        activity.SetTag("segment_name", segmentName);
        activity.SetTag("record_kind", recordKind);
        activity.SetTag("record_count", recordCount);
        return activity;
    }

    public void CompleteDbReplaySegmentActivity(
        Activity? activity,
        bool succeeded,
        int rowsWritten,
        string? errorMessage = null)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetTag("rows_written", rowsWritten);
        if (succeeded)
        {
            activity.SetStatus(ActivityStatusCode.Ok);
        }
        else
        {
            activity.SetStatus(ActivityStatusCode.Error, _redactor.Redact(errorMessage ?? "Database replay segment failed."));
        }
    }

    public Activity? StartBatchRunActivity(
        string batchName,
        string manifestPath,
        string onError,
        bool dryRun,
        int stepCount,
        string? sessionId = null,
        string? sessionName = null)
    {
        var activity = ActivitySource.StartActivity(
            IpsActivityNames.BatchRun,
            ActivityKind.Internal);

        if (activity is null)
        {
            return null;
        }

        activity.SetTag("batch_name", batchName);
        activity.SetTag("manifest", manifestPath);
        activity.SetTag("on_error", onError);
        activity.SetTag("dry_run", dryRun);
        activity.SetTag("step_count", stepCount);

        if (!string.IsNullOrEmpty(sessionId))
        {
            activity.SetTag(IpsTelemetryAttributes.SessionId, sessionId);
        }

        if (!string.IsNullOrEmpty(sessionName))
        {
            activity.SetTag(IpsTelemetryAttributes.SessionName, sessionName);
        }

        return activity;
    }

    public void CompleteBatchRunActivity(
        Activity? activity,
        bool succeeded,
        int passed,
        int failed,
        int skipped,
        int exitCode,
        string? errorMessage = null)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetTag("steps_passed", passed);
        activity.SetTag("steps_failed", failed);
        activity.SetTag("steps_skipped", skipped);
        activity.SetTag("exit_code", exitCode);

        if (succeeded)
        {
            activity.SetStatus(ActivityStatusCode.Ok);
        }
        else
        {
            activity.SetStatus(ActivityStatusCode.Error, _redactor.Redact(errorMessage ?? $"Batch exited with code {exitCode}."));
        }
    }

    public Activity? StartBatchStepActivity(
        int stepIndex,
        string stepName,
        string op,
        string? targetServer = null,
        string? tagName = null,
        string? sessionId = null)
    {
        var activity = ActivitySource.StartActivity(
            IpsActivityNames.BatchStep,
            ActivityKind.Internal);

        if (activity is null)
        {
            return null;
        }

        activity.SetTag("step_index", stepIndex);
        activity.SetTag("step_name", stepName);
        activity.SetTag("op", op);

        if (!string.IsNullOrEmpty(targetServer))
        {
            activity.SetTag(IpsTelemetryAttributes.TargetServer, targetServer);
        }

        if (!string.IsNullOrEmpty(tagName))
        {
            activity.SetTag(IpsTelemetryAttributes.TagName, tagName);
        }

        if (!string.IsNullOrEmpty(sessionId))
        {
            activity.SetTag(IpsTelemetryAttributes.SessionId, sessionId);
        }

        return activity;
    }

    public void CompleteBatchStepActivity(
        Activity? activity,
        bool succeeded,
        string status,
        double durationMs,
        string? errorCategory = null,
        string? errorMessage = null)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetTag("status", status);
        activity.SetTag("duration_ms", durationMs);

        if (!string.IsNullOrEmpty(errorCategory))
        {
            activity.SetTag("error_category", errorCategory);
        }

        if (succeeded)
        {
            activity.SetStatus(ActivityStatusCode.Ok);
        }
        else
        {
            activity.SetStatus(ActivityStatusCode.Error, _redactor.Redact(errorMessage ?? errorCategory ?? status));
        }
    }

    public void RecordTransaction(ModbusTransactionDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);

        var tags = BuildBoundedTransactionTags(diagnostics);
        MetricTagGuard.Validate(tags);

        _transactionsCounter.Add(1, tags);
        _transactionDurationHistogram.Record(diagnostics.Rtt.TotalMilliseconds, tags);
    }

    public void RecordRetry(string targetServer, byte unitId, ModbusFunctionCode functionCode)
    {
        var tags = new KeyValuePair<string, object?>[]
        {
            new(IpsTelemetryAttributes.TargetServer, targetServer),
            new(IpsTelemetryAttributes.UnitId, unitId),
            new(IpsTelemetryAttributes.FunctionCode, FormatFunctionCode(functionCode)),
        };
        MetricTagGuard.Validate(tags);
        _retriesCounter.Add(1, tags);
    }

    public void RecordReconnect(string targetServer)
    {
        var tags = new KeyValuePair<string, object?>[]
        {
            new(IpsTelemetryAttributes.TargetServer, targetServer),
        };
        MetricTagGuard.Validate(tags);
        _reconnectsCounter.Add(1, tags);
    }

    public void RecordPollOverrun(string targetServer)
    {
        var tags = new KeyValuePair<string, object?>[]
        {
            new(IpsTelemetryAttributes.TargetServer, targetServer),
        };
        MetricTagGuard.Validate(tags);
        _pollOverrunsCounter.Add(1, tags);
    }

    public void RecordDbSamplesWritten(long count, string dbState)
    {
        var tags = new KeyValuePair<string, object?>[]
        {
            new(IpsTelemetryAttributes.DbState, dbState),
        };
        MetricTagGuard.Validate(tags);
        _dbSamplesWrittenCounter.Add(count, tags);
    }

    public void RecordDbSamplesDropped(long count, string reason)
    {
        var tags = new KeyValuePair<string, object?>[]
        {
            new(IpsTelemetryAttributes.Reason, reason),
        };
        MetricTagGuard.Validate(tags);
        _dbSamplesDroppedCounter.Add(count, tags);
    }

    public void RecordDbReconnectAttempt(string dbState)
    {
        var tags = new KeyValuePair<string, object?>[]
        {
            new(IpsTelemetryAttributes.DbState, dbState),
        };
        MetricTagGuard.Validate(tags);
        _dbReconnectAttemptsCounter.Add(1, tags);
    }

    public void RecordDbWritesAudited(long count, string outcome)
    {
        var tags = new KeyValuePair<string, object?>[]
        {
            new(IpsTelemetryAttributes.Outcome, outcome),
        };
        MetricTagGuard.Validate(tags);
        _dbWritesAuditedCounter.Add(count, tags);
    }

    public void Dispose()
    {
        ActivitySource.Dispose();
        Meter.Dispose();
    }

    private static KeyValuePair<string, object?>[] BuildBoundedTransactionTags(ModbusTransactionDiagnostics diagnostics)
    {
        var fc = FormatFunctionCode(diagnostics.FunctionCode);
        var outcome = diagnostics.Outcome.ToString();

        if (diagnostics.ExceptionCode is { } exceptionCode)
        {
            return
            [
                new(IpsTelemetryAttributes.TargetServer, diagnostics.Target),
                new(IpsTelemetryAttributes.UnitId, diagnostics.UnitId),
                new(IpsTelemetryAttributes.FunctionCode, fc),
                new(IpsTelemetryAttributes.Outcome, outcome),
                new(IpsTelemetryAttributes.ExceptionCode, FormatExceptionCode(exceptionCode)),
            ];
        }

        return
        [
            new(IpsTelemetryAttributes.TargetServer, diagnostics.Target),
            new(IpsTelemetryAttributes.UnitId, diagnostics.UnitId),
            new(IpsTelemetryAttributes.FunctionCode, fc),
            new(IpsTelemetryAttributes.Outcome, outcome),
        ];
    }

    private static string FormatFunctionCode(ModbusFunctionCode functionCode) =>
        $"0x{((byte)functionCode).ToString("X2", CultureInfo.InvariantCulture)}";

    private static string FormatExceptionCode(ModbusExceptionCode exceptionCode) =>
        $"0x{((byte)exceptionCode).ToString("X2", CultureInfo.InvariantCulture)}";

    private static (string Address, int? Port) SplitTarget(string target)
    {
        if (string.IsNullOrEmpty(target))
        {
            return (string.Empty, null);
        }

        if (target.StartsWith('[') && target.IndexOf(']') is var closeBracket && closeBracket > 1)
        {
            var addr = target[1..closeBracket];
            if (closeBracket + 2 < target.Length
                && target[closeBracket + 1] == ':'
                && int.TryParse(target[(closeBracket + 2)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var bracketPort))
            {
                return (addr, bracketPort);
            }

            return (addr, null);
        }

        var colonIndex = target.LastIndexOf(':');
        if (colonIndex > 0
            && target.IndexOf(':') == colonIndex
            && int.TryParse(target[(colonIndex + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var port))
        {
            return (target[..colonIndex], port);
        }

        return (target, null);
    }
}
