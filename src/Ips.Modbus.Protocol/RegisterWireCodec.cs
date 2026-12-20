using System.Buffers.Binary;

namespace Ips.Modbus.Protocol;

/// <summary>
/// Stateless wire byte-reordering, bit-extraction, and canonical <c>raw_hex</c> formatting helpers.
/// </summary>
public static class RegisterWireCodec
{
    public static ushort GetRegisterWidth(TagDataType dataType) => dataType switch
    {
        TagDataType.Bool or TagDataType.Int16 or TagDataType.UInt16 or TagDataType.Hex16 => 1,
        TagDataType.Int32 or TagDataType.UInt32 or TagDataType.Float32 or TagDataType.Hex32 => 2,
        TagDataType.Int64 or TagDataType.UInt64 or TagDataType.Float64 => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(dataType), dataType, "Unsupported data type."),
    };

    /// <summary>
    /// Reorders big-endian wire register words into canonical big-endian bytes matching spec §4.4.
    /// </summary>
    public static void ReorderToBigEndian(
        ReadOnlySpan<ushort> registers,
        RegisterEndianness endianness,
        Span<byte> destination)
    {
        var byteCount = registers.Length * 2;
        if (destination.Length < byteCount)
        {
            throw new ArgumentException($"Destination buffer must be at least {byteCount} bytes.", nameof(destination));
        }

        Span<byte> wire = stackalloc byte[byteCount];
        for (var i = 0; i < registers.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(wire.Slice(i * 2, 2), registers[i]);
        }

        switch (endianness)
        {
            case RegisterEndianness.Abcd:
                wire.CopyTo(destination);
                break;

            case RegisterEndianness.Cdab:
                // Word swap: reverse 16-bit word order, keep byte order within each word.
                for (var i = 0; i < registers.Length; i++)
                {
                    var srcWord = (registers.Length - 1 - i) * 2;
                    destination[i * 2] = wire[srcWord];
                    destination[(i * 2) + 1] = wire[srcWord + 1];
                }

                break;

            case RegisterEndianness.Badc:
                // Byte swap within each 16-bit word, keep word order.
                for (var i = 0; i < registers.Length; i++)
                {
                    var offset = i * 2;
                    destination[offset] = wire[offset + 1];
                    destination[offset + 1] = wire[offset];
                }

                break;

            case RegisterEndianness.Dcba:
                // Full little-endian reversal across all bytes.
                for (var i = 0; i < byteCount; i++)
                {
                    destination[i] = wire[byteCount - 1 - i];
                }

                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(endianness), endianness, "Unsupported endianness.");
        }
    }

    /// <summary>
    /// Extracts an LSB-first bit (<c>0..15</c>) from a 16-bit register word.
    /// </summary>
    public static bool ExtractBit(ushort registerWord, byte bitIndex)
    {
        if (bitIndex > 15)
        {
            throw new ArgumentOutOfRangeException(nameof(bitIndex), bitIndex, "Bit index must be between 0 and 15.");
        }

        return ((registerWord >> bitIndex) & 1) != 0;
    }

    /// <summary>
    /// Formats register wire words as space-separated uppercase 16-bit hex (e.g., <c>0x42F6 0xE666</c>).
    /// </summary>
    public static string FormatRawHex(ReadOnlySpan<ushort> registers)
    {
        if (registers.IsEmpty)
        {
            return string.Empty;
        }

        if (registers.Length == 1)
        {
            return $"0x{registers[0]:X4}";
        }

        return string.Join(' ', registers.ToArray().Select(static w => $"0x{w:X4}"));
    }

    /// <summary>
    /// Formats a coil or discrete input bit as canonical <c>0x01</c> or <c>0x00</c>.
    /// </summary>
    public static string FormatCoilRawHex(bool value) => value ? "0x01" : "0x00";
}
