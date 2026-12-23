using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Threading.Channels;

namespace Ips.Modbus.Client.Cli.Interactive;

/// <summary>
/// Bounded thread-safe async notice queue for modal <c>run --interactive</c> (<c>-i</c>) mode.
/// Buffers background connection, retry, log, DB, and Outage Spool notices without corrupting the
/// active prompt, flushing cleanly between prompts (spec §8.1, §10.3).
/// </summary>
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Bounded async notice queue backed by System.Threading.Channels.")]
public sealed class InteractiveNoticeQueue
{
    public const int DefaultCapacity = 512;

    private readonly Channel<string> _channel;
    private readonly object _flushLock = new();
    private long _droppedCount;

    public InteractiveNoticeQueue(int capacity = DefaultCapacity)
    {
        if (capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Notice queue capacity must be >= 1.");
        }

        _channel = Channel.CreateBounded<string>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            },
            itemDropped: _ => Interlocked.Increment(ref _droppedCount));
    }

    public void Enqueue(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        _channel.Writer.TryWrite(line);
    }

    public void Flush(TextWriter errorWriter)
    {
        ArgumentNullException.ThrowIfNull(errorWriter);

        lock (_flushLock)
        {
            var wroteAny = false;
            var dropped = Interlocked.Exchange(ref _droppedCount, 0);
            if (dropped > 0)
            {
                errorWriter.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"[notice] {dropped} older async notice(s) dropped due to bounded queue capacity."));
                wroteAny = true;
            }

            while (_channel.Reader.TryRead(out var line))
            {
                errorWriter.WriteLine(line);
                wroteAny = true;
            }

            if (wroteAny)
            {
                errorWriter.Flush();
            }
        }
    }
}
