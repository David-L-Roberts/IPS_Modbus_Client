using System.Buffers.Binary;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core;

/// <summary>
/// Decodes raw Modbus register words and coil/DI bits into typed, scaled <see cref="DecodedModbusValue"/> instances.
/// </summary>
public static class ModbusValueDecoder
{
    public static DecodedModbusValue DecodeRegisters(
        ReadOnlySpan<ushort> registers,
        TagDataType dataType,
        RegisterEndianness endianness,
        LinearScale scale,
        byte? bitIndex)
    {
        var scaleError = scale.ValidateForDataType(dataType);
        if (scaleError is not null)
        {
            throw new ArgumentException(scaleError, nameof(scale));
        }

        var requiredWidth = RegisterWireCodec.GetRegisterWidth(dataType);
        if (registers.Length != requiredWidth)
        {
            throw new ArgumentException(
                $"Data type {dataType} requires {requiredWidth} register(s), but {registers.Length} were supplied.",
                nameof(registers));
        }

        if (bitIndex is not null)
        {
            if (dataType != TagDataType.Bool)
            {
                throw new ArgumentException($"Bit-indexed reads require data type BOOL, not {dataType}.", nameof(dataType));
            }

            if (endianness is RegisterEndianness.Badc or RegisterEndianness.Dcba)
            {
                throw new ArgumentException(
                    $"Bit-indexed reads do not allow byte-swapped endianness ({endianness}). Use ABCD or CDAB.",
                    nameof(endianness));
            }

            return DecodedModbusValue.FromBool(RegisterWireCodec.ExtractBit(registers[0], bitIndex.Value));
        }

        Span<byte> bigEndian = stackalloc byte[requiredWidth * 2];
        RegisterWireCodec.ReorderToBigEndian(registers, endianness, bigEndian);

        return dataType switch
        {
            TagDataType.Bool => DecodedModbusValue.FromBool(registers[0] != 0),
            TagDataType.Hex16 => DecodeHex16(bigEndian),
            TagDataType.Hex32 => DecodeHex32(bigEndian),
            TagDataType.Int16 => ScaleSigned(BinaryPrimitives.ReadInt16BigEndian(bigEndian), scale),
            TagDataType.UInt16 => ScaleUnsigned(BinaryPrimitives.ReadUInt16BigEndian(bigEndian), scale),
            TagDataType.Int32 => ScaleSigned(BinaryPrimitives.ReadInt32BigEndian(bigEndian), scale),
            TagDataType.UInt32 => ScaleUnsigned(BinaryPrimitives.ReadUInt32BigEndian(bigEndian), scale),
            TagDataType.Int64 => ScaleSigned(BinaryPrimitives.ReadInt64BigEndian(bigEndian), scale),
            TagDataType.UInt64 => ScaleUnsigned(BinaryPrimitives.ReadUInt64BigEndian(bigEndian), scale),
            TagDataType.Float32 => ScaleFloat32(BinaryPrimitives.ReadSingleBigEndian(bigEndian), scale),
            TagDataType.Float64 => ScaleFloat64(BinaryPrimitives.ReadDoubleBigEndian(bigEndian), scale),
            _ => throw new ArgumentOutOfRangeException(nameof(dataType), dataType, "Unsupported data type."),
        };
    }

    public static DecodedModbusValue DecodeBit(bool value) => DecodedModbusValue.FromBool(value);

    private static DecodedModbusValue DecodeHex16(ReadOnlySpan<byte> bigEndian)
    {
        var raw = BinaryPrimitives.ReadUInt16BigEndian(bigEndian);
        return DecodedModbusValue.FromHex($"0x{raw:X4}", raw);
    }

    private static DecodedModbusValue DecodeHex32(ReadOnlySpan<byte> bigEndian)
    {
        var raw = BinaryPrimitives.ReadUInt32BigEndian(bigEndian);
        return DecodedModbusValue.FromHex($"0x{raw:X8}", raw);
    }

    private static DecodedModbusValue ScaleSigned(long raw, LinearScale scale)
    {
        if (scale.IsIdentity)
        {
            return DecodedModbusValue.FromSignedInt(raw);
        }

        if (scale.ExactMultiplier is { } m && scale.ExactOffset is { } c)
        {
            try
            {
                return DecodedModbusValue.FromDecimal(((decimal)raw * m) + c);
            }
            catch (OverflowException)
            {
                // Fall back to double only when decimal range (7.9e28) is exceeded.
            }
        }

        return DecodedModbusValue.FromFloat64((raw * scale.Multiplier) + scale.Offset);
    }

    private static DecodedModbusValue ScaleUnsigned(ulong raw, LinearScale scale)
    {
        if (scale.IsIdentity)
        {
            return DecodedModbusValue.FromUnsignedInt(raw);
        }

        if (scale.ExactMultiplier is { } m && scale.ExactOffset is { } c)
        {
            try
            {
                return DecodedModbusValue.FromDecimal(((decimal)raw * m) + c);
            }
            catch (OverflowException)
            {
                // Fall back to double only when decimal range (7.9e28) is exceeded.
            }
        }

        return DecodedModbusValue.FromFloat64((raw * scale.Multiplier) + scale.Offset);
    }

    private static DecodedModbusValue ScaleFloat32(float raw, LinearScale scale)
    {
        if (scale.IsIdentity)
        {
            return DecodedModbusValue.FromFloat32(raw);
        }

        return DecodedModbusValue.FromFloat64((raw * scale.Multiplier) + scale.Offset);
    }

    private static DecodedModbusValue ScaleFloat64(double raw, LinearScale scale)
    {
        if (scale.IsIdentity)
        {
            return DecodedModbusValue.FromFloat64(raw);
        }

        return DecodedModbusValue.FromFloat64((raw * scale.Multiplier) + scale.Offset);
    }
}
