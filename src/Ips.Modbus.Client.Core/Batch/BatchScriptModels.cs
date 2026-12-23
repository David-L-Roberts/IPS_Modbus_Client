using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core.Batch;

/// <summary>
/// Error-handling policy controlling whether a batch halts or advances after a step failure (spec §9.2–§9.3).
/// </summary>
public enum BatchErrorPolicy
{
    Stop,
    Continue,
}

/// <summary>
/// The 7 declarative Batch Script step operations (spec §9.2).
/// </summary>
public enum BatchStepOp
{
    Read,
    Write,
    Assert,
    WaitUntil,
    Delay,
    StartPolling,
    StopPolling,
}

/// <summary>
/// Comparison operators supported by <c>assert</c> and <c>wait_until</c> steps (spec §9.2).
/// </summary>
public enum BatchConditionOperator
{
    Eq,
    Ne,
    Gt,
    Gte,
    Lt,
    Lte,
    Range,
}

/// <summary>
/// Execution status reported for each step in a Batch Script run or dry-run plan (spec §9.3–§9.4).
/// </summary>
public enum BatchStepStatus
{
    Planned,
    Passed,
    Failed,
    Skipped,
}

/// <summary>
/// Discriminates the four supported <c>read</c> step shapes (spec §9.2).
/// </summary>
public enum BatchReadKind
{
    SingleTag,
    TagList,
    AllTags,
    Raw,
}

/// <summary>
/// CLI-level policy overrides applied during collect-all Batch Script pre-flight validation (spec §9.3).
/// </summary>
public sealed record BatchPolicyOptions(
    bool GlobalReadOnly = false,
    bool ForceVerifyWrites = false,
    bool ContinueOnErrorOverride = false);

/// <summary>
/// Validated condition specification for <c>assert</c> and <c>wait_until</c> steps (spec §9.2).
/// </summary>
public sealed record BatchConditionSpec(
    BatchConditionOperator Operator,
    TagDataType DataType,
    string DisplayText,
    bool? ExpectedBool = null,
    ulong? ExpectedHex = null,
    decimal? ExpectedDecimal = null,
    double? ExpectedDouble = null,
    decimal? MinDecimal = null,
    double? MinDouble = null,
    decimal? MaxDecimal = null,
    double? MaxDouble = null,
    decimal? ToleranceDecimal = null,
    double? ToleranceDouble = null);

/// <summary>
/// Outcome of evaluating a decoded Modbus value against a <see cref="BatchConditionSpec"/>.
/// </summary>
public sealed record BatchConditionEvalResult(
    bool Matched,
    string ActualDisplay,
    string? MismatchDetail);

/// <summary>
/// Base type for all validated declarative Batch Script steps.
/// </summary>
public abstract record BatchStep(
    int Index,
    string Name,
    BatchStepOp Op,
    BatchErrorPolicy? OnError);

public sealed record BatchReadStep(
    int Index,
    string Name,
    BatchErrorPolicy? OnError,
    BatchReadKind ReadKind,
    ResolvedTag? SingleTag = null,
    IReadOnlyList<ResolvedTag>? TagList = null,
    TargetServerConfig? TargetFilter = null,
    TargetServerConfig? RawTarget = null,
    RawReadRequest? RawRequest = null)
    : BatchStep(Index, Name, BatchStepOp.Read, OnError);

public sealed record BatchWriteStep(
    int Index,
    string Name,
    BatchErrorPolicy? OnError,
    TargetServerConfig TargetServer,
    ResolvedTag? ResolvedTag,
    RawWriteRequest WriteRequest)
    : BatchStep(Index, Name, BatchStepOp.Write, OnError);

public sealed record BatchAssertStep(
    int Index,
    string Name,
    BatchErrorPolicy? OnError,
    TargetServerConfig TargetServer,
    ResolvedTag? ResolvedTag,
    RawReadRequest ReadRequest,
    BatchConditionSpec Condition)
    : BatchStep(Index, Name, BatchStepOp.Assert, OnError);

public sealed record BatchWaitUntilStep(
    int Index,
    string Name,
    BatchErrorPolicy? OnError,
    TargetServerConfig TargetServer,
    ResolvedTag? ResolvedTag,
    RawReadRequest ReadRequest,
    BatchConditionSpec Condition,
    int TimeoutMs,
    int? IntervalMs)
    : BatchStep(Index, Name, BatchStepOp.WaitUntil, OnError);

public sealed record BatchDelayStep(
    int Index,
    string Name,
    BatchErrorPolicy? OnError,
    int DurationMs)
    : BatchStep(Index, Name, BatchStepOp.Delay, OnError);

public sealed record BatchStartPollingStep(
    int Index,
    string Name,
    BatchErrorPolicy? OnError,
    IReadOnlyList<TargetServerConfig> Targets)
    : BatchStep(Index, Name, BatchStepOp.StartPolling, OnError);

public sealed record BatchStopPollingStep(
    int Index,
    string Name,
    BatchErrorPolicy? OnError,
    IReadOnlyList<TargetServerConfig> Targets)
    : BatchStep(Index, Name, BatchStepOp.StopPolling, OnError);

/// <summary>
/// Fully validated Batch Script bound to its resolved <see cref="SessionManifest"/>.
/// </summary>
public sealed class BatchScript
{
    public BatchScript(
        string schemaVersion,
        string name,
        string? description,
        string batchPath,
        string manifestPath,
        SessionManifest manifest,
        BatchErrorPolicy batchOnError,
        BatchErrorPolicy effectiveOnError,
        bool verifyWrites,
        bool pollOnStart,
        IReadOnlyList<BatchStep> steps)
    {
        SchemaVersion = schemaVersion;
        Name = name;
        Description = description;
        BatchPath = batchPath;
        ManifestPath = manifestPath;
        Manifest = manifest;
        BatchOnError = batchOnError;
        EffectiveOnError = effectiveOnError;
        VerifyWrites = verifyWrites;
        PollOnStart = pollOnStart;
        Steps = steps;
        WriteSteps = steps.OfType<BatchWriteStep>().ToList();
    }

    public string SchemaVersion { get; }
    public string Name { get; }
    public string? Description { get; }
    public string BatchPath { get; }
    public string ManifestPath { get; }
    public SessionManifest Manifest { get; }
    public BatchErrorPolicy BatchOnError { get; }
    public BatchErrorPolicy EffectiveOnError { get; }
    public bool VerifyWrites { get; }
    public bool PollOnStart { get; }
    public IReadOnlyList<BatchStep> Steps { get; }
    public IReadOnlyList<BatchWriteStep> WriteSteps { get; }
}

/// <summary>
/// Collect-all result of loading and validating a Batch Script, its paired Session Manifest, and enabled CSVs.
/// </summary>
public sealed record BatchScriptLoadResult(
    string BatchPath,
    string? ManifestPath,
    BatchScript? Batch,
    SessionManifestLoadResult? ManifestResult,
    int StepsValidated,
    IReadOnlyList<ValidationError> Errors)
{
    public bool IsValid => Errors.Count == 0 && Batch is not null;
}

/// <summary>
/// Per-step execution result matching the canonical batch reporting schema (spec §9.4).
/// </summary>
public sealed record BatchStepResult(
    int StepIndex,
    string StepName,
    string Op,
    string? Target,
    string? Tag,
    string? Address,
    string? FunctionCode,
    BatchStepStatus Status,
    double DurationMs,
    string? Value,
    string? RawHex,
    string? Units,
    string? Expected,
    bool? Verified,
    string? ErrorCategory,
    string? Error,
    string? Detail,
    IReadOnlyList<ReadSampleItem>? Items,
    int ExitCode);

/// <summary>
/// Aggregate step counts in a Batch Script run summary (spec §9.4).
/// </summary>
public sealed record BatchRunCounts(
    int Total,
    int Passed,
    int Failed,
    int Skipped);

/// <summary>
/// Final envelope result produced by <c>BatchRunner</c> or dry-run planning (spec §9.3–§9.4).
/// </summary>
public sealed record BatchRunResult(
    string SchemaVersion,
    string BatchName,
    string ManifestPath,
    string? SessionId,
    bool DryRun,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    double DurationMs,
    string OnError,
    bool Succeeded,
    int ExitCode,
    BatchRunCounts Counts,
    IReadOnlyList<BatchStepResult> Steps);

/// <summary>
/// Standardized token helpers for Batch Script enums.
/// </summary>
public static class BatchTokens
{
    public static string ToOpToken(BatchStepOp op) => op switch
    {
        BatchStepOp.Read => "read",
        BatchStepOp.Write => "write",
        BatchStepOp.Assert => "assert",
        BatchStepOp.WaitUntil => "wait_until",
        BatchStepOp.Delay => "delay",
        BatchStepOp.StartPolling => "start_polling",
        BatchStepOp.StopPolling => "stop_polling",
        _ => op.ToString().ToLowerInvariant(),
    };

    public static string ToPolicyToken(BatchErrorPolicy policy) => policy switch
    {
        BatchErrorPolicy.Stop => "stop",
        BatchErrorPolicy.Continue => "continue",
        _ => policy.ToString().ToLowerInvariant(),
    };

    public static string ToStatusToken(BatchStepStatus status) => status switch
    {
        BatchStepStatus.Planned => "planned",
        BatchStepStatus.Passed => "passed",
        BatchStepStatus.Failed => "failed",
        BatchStepStatus.Skipped => "skipped",
        _ => status.ToString().ToLowerInvariant(),
    };

    public static string ToOperatorToken(BatchConditionOperator op) => op switch
    {
        BatchConditionOperator.Eq => "eq",
        BatchConditionOperator.Ne => "ne",
        BatchConditionOperator.Gt => "gt",
        BatchConditionOperator.Gte => "gte",
        BatchConditionOperator.Lt => "lt",
        BatchConditionOperator.Lte => "lte",
        BatchConditionOperator.Range => "range",
        _ => op.ToString().ToLowerInvariant(),
    };
}
