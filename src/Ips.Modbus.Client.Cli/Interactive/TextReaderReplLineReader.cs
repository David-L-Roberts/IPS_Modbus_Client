using Ips.Modbus.Client.Core.Interactive;

namespace Ips.Modbus.Client.Cli.Interactive;

/// <summary>
/// Non-interactive <see cref="TextReader"/>-backed <see cref="IReplLineReader"/> used when
/// <c>stdin</c> is redirected (spec §8.1–§8.2).
/// </summary>
public sealed class TextReaderReplLineReader(TextReader reader) : IReplLineReader
{
    private readonly TextReader _reader = reader ?? throw new ArgumentNullException(nameof(reader));

    public bool IsInteractive => false;

    public async Task<ReplReadResult> ReadLineAsync(string prompt, CancellationToken cancellationToken = default)
    {
        var line = await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        return line is null ? ReplReadResult.Eof() : ReplReadResult.FromLine(line);
    }

    public Task<string?> ReadConfirmationLineAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Piped stdin never prompts interactively; writes require --yes/-y/--force (spec §8.1, §8.4).
        return Task.FromResult<string?>(null);
    }

    public async Task WaitForModalStopAsync(CancellationToken cancellationToken = default)
    {
        await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
