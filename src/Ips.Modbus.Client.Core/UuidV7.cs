using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ips.Modbus.Client.Core;

/// <summary>
/// Pure-C# RFC 9562 <c>UUIDv7</c> generator driven by <see cref="TimeProvider"/> for <c>net8.0</c>
/// (spec §2.2, §10.1).
/// </summary>
public static class UuidV7
{
    private const int RandomByteCount = 10;
    private const long MaxUnixMilliseconds = 0x0000_FFFF_FFFF_FFFFL;

    public static Guid NewGuid(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);

        Span<byte> random = stackalloc byte[RandomByteCount];
        RandomNumberGenerator.Fill(random);
        return NewGuid(timeProvider.GetUtcNow(), random);
    }

    public static Guid NewGuid(DateTimeOffset timestamp, ReadOnlySpan<byte> randomBytes)
    {
        if (randomBytes.Length < RandomByteCount)
        {
            throw new ArgumentException($"Expected at least {RandomByteCount} random bytes.", nameof(randomBytes));
        }

        var unixMs = timestamp.ToUnixTimeMilliseconds();
        if (unixMs < 0 || unixMs > MaxUnixMilliseconds)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timestamp),
                timestamp,
                "UUIDv7 Unix millisecond timestamp must fit in an unsigned 48-bit integer.");
        }

        Span<byte> bytes = stackalloc byte[16];
        bytes[0] = (byte)(unixMs >> 40);
        bytes[1] = (byte)(unixMs >> 32);
        bytes[2] = (byte)(unixMs >> 24);
        bytes[3] = (byte)(unixMs >> 16);
        bytes[4] = (byte)(unixMs >> 8);
        bytes[5] = (byte)unixMs;

        randomBytes[..RandomByteCount].CopyTo(bytes[6..]);

        // Set version nibble to 0x7 (RFC 9562 §5.7).
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x70);
        // Set variant bits to 0b10 (RFC 9562 §4.1).
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);

        return new Guid(bytes, bigEndian: true);
    }

    public static DateTimeOffset GetTimestamp(Guid value)
    {
        Span<byte> bytes = stackalloc byte[16];
        value.TryWriteBytes(bytes, bigEndian: true, out _);

        var unixMs =
            ((long)bytes[0] << 40)
            | ((long)bytes[1] << 32)
            | ((long)bytes[2] << 24)
            | ((long)bytes[3] << 16)
            | ((long)bytes[4] << 8)
            | bytes[5];

        return DateTimeOffset.FromUnixTimeMilliseconds(unixMs);
    }

    public static string ToShortId(Guid value)
    {
        Span<byte> bytes = stackalloc byte[16];
        value.TryWriteBytes(bytes, bigEndian: true, out _);
        var tail = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(12, 4));
        return tail.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
    }
}
