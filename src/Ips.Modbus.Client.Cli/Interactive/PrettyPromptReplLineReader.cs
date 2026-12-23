using Ips.Modbus.Client.Core.Interactive;
using PrettyPrompt;
using PrettyPrompt.Completion;
using PrettyPrompt.Consoles;
using PrettyPrompt.Documents;
using PrettyPrompt.Highlighting;

namespace Ips.Modbus.Client.Cli.Interactive;

/// <summary>
/// Interactive TTY <see cref="IReplLineReader"/> backed by <c>PrettyPrompt</c> (<c>4.1.1</c>)
/// providing history, line editing, <c>Ctrl+C</c> line clearing, and command + Tag Name tab
/// completion on both <c>win-x64</c> and <c>linux-x64</c> (spec §8.2).
/// </summary>
public sealed class PrettyPromptReplLineReader : IReplLineReader
{
    private readonly PromptConfiguration _configuration;
    private readonly Prompt _prompt;
    private bool _eofRequested;

    public PrettyPromptReplLineReader(IReplCompletionProvider completionProvider)
    {
        ArgumentNullException.ThrowIfNull(completionProvider);

        _configuration = new PromptConfiguration(prompt: new FormattedString("ips> "));
        var callbacks = new ReplPromptCallbacks(completionProvider, () => _eofRequested = true);
        _prompt = new Prompt(
            persistentHistoryFilepath: null,
            callbacks: callbacks,
            console: null,
            configuration: _configuration);
    }

    public bool IsInteractive => true;

    public async Task<ReplReadResult> ReadLineAsync(string prompt, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _eofRequested = false;
        _configuration.Prompt = new FormattedString(prompt);

        var result = await _prompt.ReadLineAsync().ConfigureAwait(false);
        if (_eofRequested)
        {
            return ReplReadResult.Eof();
        }

        if (!result.IsSuccess)
        {
            // Ctrl+C at the prompt clears the current input line and returns to the prompt (spec §8.3).
            return ReplReadResult.Cleared();
        }

        return ReplReadResult.FromLine(result.Text);
    }

    public Task<string?> ReadConfirmationLineAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Console.In.ReadLineAsync(cancellationToken).AsTask();
    }

    public async Task WaitForModalStopAsync(CancellationToken cancellationToken = default)
    {
        // Strictly modal: never invokes PrettyPrompt.ReadLineAsync concurrently with streaming watch output (spec §8.2).
        while (!cancellationToken.IsCancellationRequested)
        {
            if (Console.KeyAvailable)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter
                    || (key.Key == ConsoleKey.C && key.Modifiers.HasFlag(ConsoleModifiers.Control)))
                {
                    return;
                }
            }

            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class ReplPromptCallbacks(
        IReplCompletionProvider completionProvider,
        Action onEof) : PromptCallbacks
    {
        protected override Task<KeyPress> TransformKeyPressAsync(
            string text,
            int caret,
            KeyPress keyPress,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(text)
                && keyPress.ConsoleKeyInfo.Modifiers.HasFlag(ConsoleModifiers.Control)
                && keyPress.ConsoleKeyInfo.Key is ConsoleKey.D or ConsoleKey.Z)
            {
                onEof();
                return Task.FromResult(new KeyPress(new ConsoleKeyInfo('\r', ConsoleKey.Enter, shift: false, alt: false, control: false)));
            }

            return Task.FromResult(keyPress);
        }

        protected override Task<TextSpan> GetSpanToReplaceByCompletionAsync(
            string text,
            int caret,
            CancellationToken cancellationToken)
        {
            var clamped = Math.Clamp(caret, 0, text.Length);
            var start = clamped;
            while (start > 0 && !char.IsWhiteSpace(text[start - 1]))
            {
                start--;
            }

            var end = clamped;
            while (end < text.Length && !char.IsWhiteSpace(text[end]))
            {
                end++;
            }

            return Task.FromResult(new TextSpan(start, end - start));
        }

        protected override Task<IReadOnlyList<CompletionItem>> GetCompletionItemsAsync(
            string text,
            int caret,
            TextSpan spanToBeReplaced,
            CancellationToken cancellationToken)
        {
            var candidates = completionProvider.GetCompletions(text, caret);
            var items = new CompletionItem[candidates.Count];
            for (var i = 0; i < candidates.Count; i++)
            {
                var candidate = candidates[i];
                var displayText = candidate.DisplayText ?? candidate.ReplacementText;
                var description = candidate.Description;
                items[i] = new CompletionItem(
                    replacementText: candidate.ReplacementText,
                    displayText: new FormattedString(displayText),
                    getExtendedDescription: description is null
                        ? null
                        : _ => Task.FromResult(new FormattedString(description)));
            }

            return Task.FromResult<IReadOnlyList<CompletionItem>>(items);
        }
    }
}
