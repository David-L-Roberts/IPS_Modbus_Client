using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Client.Core.Polling;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Cli.Interactive;

/// <summary>
/// Metadata describing an active or configured Modbus target in an interactive host.
/// </summary>
public sealed record InteractiveTargetInfo(
    string Name,
    string EndpointDisplay,
    byte UnitId,
    bool IsReadOnly,
    bool ForceMultipleWrites,
    TimeSpan Timeout,
    TcpConnectionOptions ConnectionOptions,
    bool IsOnline,
    TimeSpan? LastRtt,
    string? LastError);

/// <summary>
/// Tag entry exposed by an interactive host for <c>tags</c>, <c>read</c>, <c>write</c>, <c>watch</c>,
/// and tab completion.
/// </summary>
public sealed record InteractiveTagEntry(
    string TagName,
    string TargetName,
    TagDefinition Definition,
    bool TargetReadOnly,
    bool TargetForceMultipleWrites,
    byte UnitId,
    TimeSpan Timeout,
    TcpConnectionOptions ConnectionOptions,
    ReadSampleItem? LatestSample = null);

/// <summary>
/// Parameters for <c>repl</c>-only <c>connect</c>.
/// </summary>
public sealed record InteractiveConnectRequest(
    TcpConnectionOptions ConnectionOptions,
    byte UnitId,
    TimeSpan Timeout,
    bool ReadOnly,
    IReadOnlyList<TagDefinition>? Tags);

/// <summary>
/// Reusable host abstraction shared by standalone <c>repl</c> (spec §8.1–§8.4) and modal
/// <c>run --interactive</c> (<c>-i</c>, issue 11).
/// </summary>
public interface IInteractiveHost : IAsyncDisposable
{
    bool AllowConnectionMutation { get; }

    bool AllowRawWrites { get; }

    bool AllowWatchIntervalOverride { get; }

    bool IsGlobalReadOnly { get; }

    InteractiveTargetInfo? ActiveTarget { get; }

    string BuildPrompt();

    IReadOnlyList<InteractiveTargetInfo> GetTargets();

    bool TrySelectTarget(string name, out InteractiveTargetInfo? selected, out string? errorMessage);

    bool TryFindTarget(string name, out InteractiveTargetInfo? target);

    bool TryFindTag(string tagName, out InteractiveTagEntry? tag);

    IReadOnlyList<InteractiveTagEntry> GetAllTags();

    IReadOnlyList<string> GetCompletionTagNames();

    IReadOnlyList<string> GetCompletionTargetNames();

    IReadOnlyList<(string Key, string Value)> GetExtraStatus();

    void FlushPendingNotices(TextWriter errorWriter);

    Task<(bool Succeeded, string? Error)> ConnectAsync(InteractiveConnectRequest request, CancellationToken cancellationToken);

    Task DisconnectAsync();

    (bool Succeeded, int TagCount, string? Error) LoadTags(IReadOnlyList<TagDefinition> tags);

    Task<RawReadResult> ExecuteReadAsync(
        RawReadRequest request,
        string targetName,
        CancellationToken cancellationToken);

    Task<RawWriteResult> ExecuteWriteAsync(
        RawWriteRequest request,
        string targetName,
        CancellationToken cancellationToken);

    Task RunWatchAsync(
        IReadOnlyList<(InteractiveTargetInfo Target, IReadOnlyList<PollTagSpec> Tags)> targets,
        TimeSpan? intervalOverride,
        bool onChangeOnly,
        Func<PollCycleEvent, Task> onCycle,
        CancellationToken cancellationToken);
}
