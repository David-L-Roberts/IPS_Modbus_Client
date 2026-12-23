namespace Ips.Modbus.Client.Core.Interactive;

/// <summary>
/// Outcome of a single <see cref="IReplLineReader.ReadLineAsync"/> invocation.
/// </summary>
public enum ReplReadOutcome
{
    Line = 0,
    Cleared = 1,
    Eof = 2,
}

/// <summary>
/// Result returned by <see cref="IReplLineReader.ReadLineAsync"/>.
/// </summary>
public readonly record struct ReplReadResult(ReplReadOutcome Outcome, string? Text = null)
{
    public static ReplReadResult FromLine(string text) => new(ReplReadOutcome.Line, text);

    public static ReplReadResult Cleared() => new(ReplReadOutcome.Cleared);

    public static ReplReadResult Eof() => new(ReplReadOutcome.Eof);
}

/// <summary>
/// Single tab-completion candidate supplied to <see cref="IReplLineReader"/>.
/// </summary>
public sealed record ReplCompletionItem(
    string ReplacementText,
    string? DisplayText = null,
    string? Description = null);

/// <summary>
/// Supplies command and Tag Name completion candidates to an interactive <see cref="IReplLineReader"/>.
/// </summary>
public interface IReplCompletionProvider
{
    IReadOnlyList<ReplCompletionItem> GetCompletions(string text, int caret);
}

/// <summary>
/// Abstraction over interactive TTY line editing (<c>PrettyPrompt</c>), redirected <c>stdin</c>
/// (<see cref="TextReader"/>), and scripted unit-test input (spec §8.2).
/// </summary>
public interface IReplLineReader : IAsyncDisposable
{
    bool IsInteractive { get; }

    Task<ReplReadResult> ReadLineAsync(string prompt, CancellationToken cancellationToken = default);

    Task<string?> ReadConfirmationLineAsync(CancellationToken cancellationToken = default);

    Task WaitForModalStopAsync(CancellationToken cancellationToken = default);
}
