using Ips.Modbus.Client.Core.Interactive;

namespace Ips.Modbus.TestSupport;

/// <summary>
/// Deterministic scripted <see cref="IReplLineReader"/> test double that records prompts and
/// enforces the modal invariant (<see cref="ReadLineAsync"/> is never active concurrently with
/// <see cref="WaitForModalStopAsync"/> or another <see cref="ReadLineAsync"/>; spec §8.2, §11.2).
/// </summary>
public sealed class ScriptedReplLineReader(bool isInteractive = true) : IReplLineReader
{
    private readonly Queue<Func<string, CancellationToken, Task<ReplReadResult>>> _inputs = new();
    private readonly Queue<Func<CancellationToken, Task<string?>>> _confirmations = new();
    private readonly Queue<Func<CancellationToken, Task>> _modalStops = new();
    private readonly List<string> _recordedPrompts = [];
    private readonly object _sync = new();
    private int _readLineActive;
    private int _modalStopActive;

    public bool IsInteractive { get; } = isInteractive;

    public bool IsReadLineActive => Volatile.Read(ref _readLineActive) != 0;

    public bool IsModalStopActive => Volatile.Read(ref _modalStopActive) != 0;

    public int ConfirmationReadCount { get; private set; }

    public IReadOnlyList<string> RecordedPrompts
    {
        get
        {
            lock (_sync)
            {
                return [.. _recordedPrompts];
            }
        }
    }

    public ScriptedReplLineReader EnqueueLine(string line) =>
        EnqueueAsync((_, _) => Task.FromResult(ReplReadResult.FromLine(line)));

    public ScriptedReplLineReader EnqueueCtrlC() =>
        EnqueueAsync((_, _) => Task.FromResult(ReplReadResult.Cleared()));

    public ScriptedReplLineReader EnqueueEof() =>
        EnqueueAsync((_, _) => Task.FromResult(ReplReadResult.Eof()));

    public ScriptedReplLineReader EnqueueAsync(Func<string, CancellationToken, Task<ReplReadResult>> readAction)
    {
        ArgumentNullException.ThrowIfNull(readAction);
        lock (_sync)
        {
            _inputs.Enqueue(readAction);
        }

        return this;
    }

    public ScriptedReplLineReader EnqueueConfirmation(string? answer) =>
        EnqueueConfirmationAsync(_ => Task.FromResult(answer));

    public ScriptedReplLineReader EnqueueConfirmationAsync(Func<CancellationToken, Task<string?>> confirmAction)
    {
        ArgumentNullException.ThrowIfNull(confirmAction);
        lock (_sync)
        {
            _confirmations.Enqueue(confirmAction);
        }

        return this;
    }

    public ScriptedReplLineReader EnqueueModalWatchStop(Func<CancellationToken, Task> stopAction)
    {
        ArgumentNullException.ThrowIfNull(stopAction);
        lock (_sync)
        {
            _modalStops.Enqueue(stopAction);
        }

        return this;
    }

    public async Task<ReplReadResult> ReadLineAsync(string prompt, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (Interlocked.CompareExchange(ref _readLineActive, 1, 0) != 0)
        {
            throw new InvalidOperationException("Concurrent ReadLineAsync calls are not allowed.");
        }

        try
        {
            if (IsModalStopActive)
            {
                throw new InvalidOperationException("ReadLineAsync must not be active concurrently with modal watch (WaitForModalStopAsync).");
            }

            Func<string, CancellationToken, Task<ReplReadResult>>? action;
            lock (_sync)
            {
                _recordedPrompts.Add(prompt);
                action = _inputs.Count > 0 ? _inputs.Dequeue() : null;
            }

            return action is not null
                ? await action(prompt, cancellationToken).ConfigureAwait(false)
                : ReplReadResult.Eof();
        }
        finally
        {
            Volatile.Write(ref _readLineActive, 0);
        }
    }

    public async Task<string?> ReadConfirmationLineAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Func<CancellationToken, Task<string?>>? action;
        lock (_sync)
        {
            ConfirmationReadCount++;
            action = _confirmations.Count > 0 ? _confirmations.Dequeue() : null;
        }

        return action is not null
            ? await action(cancellationToken).ConfigureAwait(false)
            : null;
    }

    public async Task WaitForModalStopAsync(CancellationToken cancellationToken = default)
    {
        if (IsReadLineActive)
        {
            throw new InvalidOperationException("WaitForModalStopAsync must not be invoked while ReadLineAsync is active (spec §8.2).");
        }

        if (Interlocked.CompareExchange(ref _modalStopActive, 1, 0) != 0)
        {
            throw new InvalidOperationException("Concurrent WaitForModalStopAsync calls are not allowed.");
        }

        try
        {
            Func<CancellationToken, Task>? action;
            lock (_sync)
            {
                action = _modalStops.Count > 0 ? _modalStops.Dequeue() : null;
            }

            if (action is not null)
            {
                await action(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            Volatile.Write(ref _modalStopActive, 0);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
