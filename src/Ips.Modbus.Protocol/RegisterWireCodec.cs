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
    /// Reorders canonical big-endian bytes into wire register words matching spec §4.4.
    /// All four Modbus byte/word mappings are involutions, so the same permutation converts either direction.
    /// </summary>
    public static void ReorderFromBigEndian(
        ReadOnlySpan<byte> canonicalBigEndian,
        RegisterEndianness endianness,
        Span<ushort> destination)
    {
        var byteCount = destination.Length * 2;
        if (canonicalBigEndian.Length < byteCount)
        {
            throw new ArgumentException($"Source buffer must be at least {byteCount} bytes.", nameof(canonicalBigEndian));
        }

        Span<byte> wire = stackalloc byte[byteCount];
        switch (endianness)
        {
            case RegisterEndianness.Abcd:
                canonicalBigEndian[..byteCount].CopyTo(wire);
                break;

            case RegisterEndianness.Cdab:
                for (var i = 0; i < destination.Length; i++)
                {
                    var srcWord = (destination.Length - 1 - i) * 2;
                    wire[i * 2] = canonicalBigEndian[srcWord];
                    wire[(i * 2) + 1] = canonicalBigEndian[srcWord + 1];
                }

                break;

            case RegisterEndianness.Badc:
                for (var i = 0; i < destination.Length; i++)
                {
                    var offset = i * 2;
                    wire[offset] = canonicalBigEndian[offset + 1];
                    wire[offset + 1] = canonicalBigEndian[offset];
                }

                break;

            case RegisterEndianness.Dcba:
                for (var i = 0; i < byteCount; i++)
                {
                    wire[i] = canonicalBigEndian[byteCount - 1 - i];
                }

                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(endianness), endianness, "Unsupported endianness.");
        }

        for (var i = 0; i < destination.Length; i++)
        {
            destination[i] = BinaryPrimitives.ReadUInt16BigEndian(wire.Slice(i * 2, 2));
        }
    }

    /// <summary>
    /// Computes FC <c>0x16</c> masks for an atomic LSB-first bit write on a holding register (spec §4.3).
    /// </summary>
    public static (ushort AndMask, ushort OrMask) ComputeBitWriteMasks(byte bitIndex, bool value)
    {
        if (bitIndex > 15)
        {
            throw new ArgumentOutOfRangeException(nameof(bitIndex), bitIndex, "Bit index must be between 0 and 15.");
        }

        var bitMask = (ushort)(1 << bitIndex);
        var andMask = (ushort)~bitMask;
        var orMask = value ? bitMask : (ushort)0x0000;
        return (andMask, orMask);
    }

    /// <summary>
    /// Verifies a read-back holding register word against an FC <c>0x16</c> mask write:
    /// <c>(readBack &amp; ~And_Mask) == (Or_Mask &amp; ~And_Mask)</c> (spec §8.4).
    /// </summary>
    public static bool VerifyMaskWriteReadBack(ushort readBackWord, ushort andMask, ushort orMask)
    {
        var clearedMask = (ushort)~andMask;
        return (ushort)(readBackWord & clearedMask) == (ushort)(orMask & clearedMask);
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

    /// <summary>
    /// Formats an FC <c>0x05</c> single-coil wire value (<c>0xFF00</c> ON / <c>0x0000</c> OFF).
    /// </summary>
    public static string FormatWriteSingleCoilRawHex(bool value) => value ? "0xFF00" : "0x0000";

    /// <summary>
    /// Formats FC <c>0x0F</c> packed LSB-first coil bytes as space-separated uppercase hex.
    /// </summary>
    public static string FormatWriteMultipleCoilsRawHex(ReadOnlySpan<bool> values)
    {
        if (values.IsEmpty)
        {
            return string.Empty;
        }

        var byteCount = (values.Length + 7) / 8;
        Span<byte> packed = stackalloc byte[byteCount];
        packed.Clear();
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i])
            {
                packed[i / 8] |= (byte)(1 << (i % 8));
            }
        }

        return string.Join(' ', packed.ToArray().Select(static b => $"0x{b:X2}"));
    }

    /// <summary>
    /// Formats FC <c>0x16</c> mask write operands as uppercase hex.
    /// </summary>
    public static string FormatMaskWriteRawHex(ushort andMask, ushort orMask) =>
        $"AND=0x{andMask:X4} OR=0x{orMask:X4}";
}
