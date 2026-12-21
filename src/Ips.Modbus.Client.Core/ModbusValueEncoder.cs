using System.Buffers.Binary;
using System.Globalization;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core;

/// <summary>
/// Encodes user-supplied write values into Modbus wire representations with inverse engineering scaling
/// (<c>x = (y - c) / m</c>), complete identity bypass, lossless <see cref="decimal"/> arithmetic rounded
/// via <see cref="MidpointRounding.AwayFromZero"/> for integers, <see cref="double"/> for floating-point,
/// and strict pre-transmission non-finite/overflow rejection (spec §4.4–§4.5).
/// </summary>
public static class ModbusValueEncoder
{
    public static bool TryEncodeBool(string? text, out bool value, out string? error)
    {
        value = false;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Boolean value cannot be empty. Expected true, false, 1, or 0.";
            return false;
        }

        var trimmed = text.Trim();
        if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("1", StringComparison.Ordinal))
        {
            value = true;
            error = null;
            return true;
        }

        if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("0", StringComparison.Ordinal))
        {
            value = false;
            error = null;
            return true;
        }

        error = $"Invalid boolean value '{text}'. Expected true, false, 1, or 0.";
        return false;
    }

    public static bool TryParseUInt16Mask(string? text, out ushort mask, out string? error)
    {
        mask = 0;
        if (!TryParseHexOrUInt64(text, out var parsed, out error))
        {
            return false;
        }

        if (parsed > ushort.MaxValue)
        {
            error = $"Mask value '{text}' is out of range for 16-bit unsigned integer (0..65535 / 0x0000..0xFFFF).";
            return false;
        }

        mask = (ushort)parsed;
        error = null;
        return true;
    }

    public static bool TryEncodeRegisterValue(
        string? text,
        TagDataType dataType,
        RegisterEndianness endianness,
        LinearScale scale,
        bool rawBypass,
        out ushort[] wireRegisters,
        out DecodedModbusValue requestedValue,
        out string? error)
    {
        wireRegisters = [];
        requestedValue = default;

        if (!rawBypass)
        {
            var scaleError = scale.ValidateForDataType(dataType);
            if (scaleError is not null)
            {
                error = scaleError;
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            error = $"Write value for {dataType} cannot be empty.";
            return false;
        }

        var trimmed = text.Trim();
        var effectiveScale = rawBypass ? LinearScale.Identity : scale;

        return dataType switch
        {
            TagDataType.Bool => TryEncodeWholeRegisterBool(trimmed, out wireRegisters, out requestedValue, out error),
            TagDataType.Hex16 => TryEncodeHex16(trimmed, endianness, out wireRegisters, out requestedValue, out error),
            TagDataType.Hex32 => TryEncodeHex32(trimmed, endianness, out wireRegisters, out requestedValue, out error),
            TagDataType.Int16 => TryEncodeSignedInteger(trimmed, dataType, endianness, effectiveScale, short.MinValue, short.MaxValue, out wireRegisters, out requestedValue, out error),
            TagDataType.UInt16 => TryEncodeUnsignedInteger(trimmed, dataType, endianness, effectiveScale, ushort.MaxValue, out wireRegisters, out requestedValue, out error),
            TagDataType.Int32 => TryEncodeSignedInteger(trimmed, dataType, endianness, effectiveScale, int.MinValue, int.MaxValue, out wireRegisters, out requestedValue, out error),
            TagDataType.UInt32 => TryEncodeUnsignedInteger(trimmed, dataType, endianness, effectiveScale, uint.MaxValue, out wireRegisters, out requestedValue, out error),
            TagDataType.Int64 => TryEncodeSignedInteger(trimmed, dataType, endianness, effectiveScale, long.MinValue, long.MaxValue, out wireRegisters, out requestedValue, out error),
            TagDataType.UInt64 => TryEncodeUnsignedInteger(trimmed, dataType, endianness, effectiveScale, ulong.MaxValue, out wireRegisters, out requestedValue, out error),
            TagDataType.Float32 => TryEncodeFloat32(trimmed, endianness, effectiveScale, out wireRegisters, out requestedValue, out error),
            TagDataType.Float64 => TryEncodeFloat64(trimmed, endianness, effectiveScale, out wireRegisters, out requestedValue, out error),
            _ => Fail($"Unsupported data type '{dataType}'.", out wireRegisters, out requestedValue, out error),
        };
    }

    private static bool TryEncodeWholeRegisterBool(
        string text,
        out ushort[] wireRegisters,
        out DecodedModbusValue requestedValue,
        out string? error)
    {
        if (!TryEncodeBool(text, out var boolValue, out error))
        {
            wireRegisters = [];
            requestedValue = default;
            return false;
        }

        wireRegisters = [boolValue ? (ushort)1 : (ushort)0];
        requestedValue = DecodedModbusValue.FromBool(boolValue);
        return true;
    }

    private static bool TryEncodeHex16(
        string text,
        RegisterEndianness endianness,
        out ushort[] wireRegisters,
        out DecodedModbusValue requestedValue,
        out string? error)
    {
        if (!TryParseHexOrUInt64(text, out var parsed, out error))
        {
            wireRegisters = [];
            requestedValue = default;
            return false;
        }

        if (parsed > ushort.MaxValue)
        {
            return Fail($"Value '{text}' is out of range for HEX16 (0..0xFFFF).", out wireRegisters, out requestedValue, out error);
        }

        var raw = (ushort)parsed;
        Span<byte> canonical = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(canonical, raw);
        wireRegisters = PackWords(canonical, endianness, 1);
        requestedValue = DecodedModbusValue.FromHex($"0x{raw:X4}", raw);
        error = null;
        return true;
    }

    private static bool TryEncodeHex32(
        string text,
        RegisterEndianness endianness,
        out ushort[] wireRegisters,
        out DecodedModbusValue requestedValue,
        out string? error)
    {
        if (!TryParseHexOrUInt64(text, out var parsed, out error))
        {
            wireRegisters = [];
            requestedValue = default;
            return false;
        }

        if (parsed > uint.MaxValue)
        {
            return Fail($"Value '{text}' is out of range for HEX32 (0..0xFFFFFFFF).", out wireRegisters, out requestedValue, out error);
        }

        var raw = (uint)parsed;
        Span<byte> canonical = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(canonical, raw);
        wireRegisters = PackWords(canonical, endianness, 2);
        requestedValue = DecodedModbusValue.FromHex($"0x{raw:X8}", raw);
        error = null;
        return true;
    }

    private static bool TryEncodeSignedInteger(
        string text,
        TagDataType dataType,
        RegisterEndianness endianness,
        LinearScale scale,
        long min,
        long max,
        out ushort[] wireRegisters,
        out DecodedModbusValue requestedValue,
        out string? error)
    {
        if (IsNamedNonFiniteToken(text))
        {
            return Fail($"Non-finite value '{text}' is not allowed for {dataType}.", out wireRegisters, out requestedValue, out error);
        }

        long rawValue;
        if (scale.IsIdentity)
        {
            if (!long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out rawValue))
            {
                return Fail($"Value '{text}' is not a valid integer for {dataType}.", out wireRegisters, out requestedValue, out error);
            }

            if (rawValue < min || rawValue > max)
            {
                return Fail($"Value '{text}' is out of range for {dataType} ({min}..{max}).", out wireRegisters, out requestedValue, out error);
            }

            requestedValue = DecodedModbusValue.FromSignedInt(rawValue);
        }
        else
        {
            if (!TryInverseScaleToDecimal(text, dataType, scale, out var engValue, out var scaledRaw, out error))
            {
                wireRegisters = [];
                requestedValue = default;
                return false;
            }

            var rounded = Math.Round(scaledRaw, 0, MidpointRounding.AwayFromZero);
            if (rounded < min || rounded > max)
            {
                return Fail(
                    $"Inverse-scaled raw value {rounded.ToString(CultureInfo.InvariantCulture)} for '{text}' overflows {dataType} ({min}..{max}).",
                    out wireRegisters,
                    out requestedValue,
                    out error);
            }

            rawValue = (long)rounded;
            requestedValue = DecodedModbusValue.FromDecimal(engValue);
        }

        var width = RegisterWireCodec.GetRegisterWidth(dataType);
        Span<byte> canonical = stackalloc byte[width * 2];
        switch (dataType)
        {
            case TagDataType.Int16:
                BinaryPrimitives.WriteInt16BigEndian(canonical, (short)rawValue);
                break;
            case TagDataType.Int32:
                BinaryPrimitives.WriteInt32BigEndian(canonical, (int)rawValue);
                break;
            case TagDataType.Int64:
                BinaryPrimitives.WriteInt64BigEndian(canonical, rawValue);
                break;
            default:
                return Fail($"Unsupported signed integer type '{dataType}'.", out wireRegisters, out requestedValue, out error);
        }

        wireRegisters = PackWords(canonical, endianness, width);
        error = null;
        return true;
    }

    private static bool TryEncodeUnsignedInteger(
        string text,
        TagDataType dataType,
        RegisterEndianness endianness,
        LinearScale scale,
        ulong max,
        out ushort[] wireRegisters,
        out DecodedModbusValue requestedValue,
        out string? error)
    {
        if (IsNamedNonFiniteToken(text))
        {
            return Fail($"Non-finite value '{text}' is not allowed for {dataType}.", out wireRegisters, out requestedValue, out error);
        }

        ulong rawValue;
        if (scale.IsIdentity)
        {
            if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out rawValue))
            {
                return Fail($"Value '{text}' is not a valid unsigned integer for {dataType}.", out wireRegisters, out requestedValue, out error);
            }

            if (rawValue > max)
            {
                return Fail($"Value '{text}' is out of range for {dataType} (0..{max}).", out wireRegisters, out requestedValue, out error);
            }

            requestedValue = DecodedModbusValue.FromUnsignedInt(rawValue);
        }
        else
        {
            if (!TryInverseScaleToDecimal(text, dataType, scale, out var engValue, out var scaledRaw, out error))
            {
                wireRegisters = [];
                requestedValue = default;
                return false;
            }

            var rounded = Math.Round(scaledRaw, 0, MidpointRounding.AwayFromZero);
            if (rounded < 0m || rounded > max)
            {
                return Fail(
                    $"Inverse-scaled raw value {rounded.ToString(CultureInfo.InvariantCulture)} for '{text}' overflows {dataType} (0..{max}).",
                    out wireRegisters,
                    out requestedValue,
                    out error);
            }

            rawValue = (ulong)rounded;
            requestedValue = DecodedModbusValue.FromDecimal(engValue);
        }

        var width = RegisterWireCodec.GetRegisterWidth(dataType);
        Span<byte> canonical = stackalloc byte[width * 2];
        switch (dataType)
        {
            case TagDataType.UInt16:
                BinaryPrimitives.WriteUInt16BigEndian(canonical, (ushort)rawValue);
                break;
            case TagDataType.UInt32:
                BinaryPrimitives.WriteUInt32BigEndian(canonical, (uint)rawValue);
                break;
            case TagDataType.UInt64:
                BinaryPrimitives.WriteUInt64BigEndian(canonical, rawValue);
                break;
            default:
                return Fail($"Unsupported unsigned integer type '{dataType}'.", out wireRegisters, out requestedValue, out error);
        }

        wireRegisters = PackWords(canonical, endianness, width);
        error = null;
        return true;
    }

    private static bool TryEncodeFloat32(
        string text,
        RegisterEndianness endianness,
        LinearScale scale,
        out ushort[] wireRegisters,
        out DecodedModbusValue requestedValue,
        out string? error)
    {
        if (IsNamedNonFiniteToken(text))
        {
            return Fail($"Non-finite value '{text}' is not allowed for FLOAT32.", out wireRegisters, out requestedValue, out error);
        }

        float rawFloat;
        if (scale.IsIdentity)
        {
            if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out rawFloat))
            {
                return Fail($"Value '{text}' is not a valid FLOAT32 number.", out wireRegisters, out requestedValue, out error);
            }

            if (!float.IsFinite(rawFloat))
            {
                return Fail($"Value '{text}' is non-finite or overflows FLOAT32.", out wireRegisters, out requestedValue, out error);
            }

            requestedValue = DecodedModbusValue.FromFloat32(rawFloat);
        }
        else
        {
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var engValue) || !double.IsFinite(engValue))
            {
                return Fail($"Value '{text}' is not a valid finite number for FLOAT32.", out wireRegisters, out requestedValue, out error);
            }

            var rawDouble = (engValue - scale.Offset) / scale.Multiplier;
            if (!double.IsFinite(rawDouble))
            {
                return Fail($"Inverse-scaled raw value for '{text}' is non-finite.", out wireRegisters, out requestedValue, out error);
            }

            rawFloat = (float)rawDouble;
            if (!float.IsFinite(rawFloat))
            {
                return Fail($"Inverse-scaled raw value for '{text}' overflows FLOAT32.", out wireRegisters, out requestedValue, out error);
            }

            requestedValue = DecodedModbusValue.FromFloat64(engValue);
        }

        Span<byte> canonical = stackalloc byte[4];
        BinaryPrimitives.WriteSingleBigEndian(canonical, rawFloat);
        wireRegisters = PackWords(canonical, endianness, 2);
        error = null;
        return true;
    }

    private static bool TryEncodeFloat64(
        string text,
        RegisterEndianness endianness,
        LinearScale scale,
        out ushort[] wireRegisters,
        out DecodedModbusValue requestedValue,
        out string? error)
    {
        if (IsNamedNonFiniteToken(text))
        {
            return Fail($"Non-finite value '{text}' is not allowed for FLOAT64.", out wireRegisters, out requestedValue, out error);
        }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var engValue) || !double.IsFinite(engValue))
        {
            return Fail($"Value '{text}' is non-finite or overflows FLOAT64.", out wireRegisters, out requestedValue, out error);
        }

        double rawDouble;
        if (scale.IsIdentity)
        {
            rawDouble = engValue;
        }
        else
        {
            rawDouble = (engValue - scale.Offset) / scale.Multiplier;
            if (!double.IsFinite(rawDouble))
            {
                return Fail($"Inverse-scaled raw value for '{text}' is non-finite or overflows FLOAT64.", out wireRegisters, out requestedValue, out error);
            }
        }

        Span<byte> canonical = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(canonical, rawDouble);
        wireRegisters = PackWords(canonical, endianness, 4);
        requestedValue = DecodedModbusValue.FromFloat64(engValue);
        error = null;
        return true;
    }

    private static bool TryInverseScaleToDecimal(
        string text,
        TagDataType dataType,
        LinearScale scale,
        out decimal engValue,
        out decimal scaledRaw,
        out string? error)
    {
        engValue = 0m;
        scaledRaw = 0m;

        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out engValue))
        {
            error = $"Value '{text}' cannot be parsed as a decimal number for inverse scaling of {dataType}.";
            return false;
        }

        if (scale.ExactMultiplier is not { } m || scale.ExactOffset is not { } c)
        {
            error = $"Scale parameters (m={scale.Multiplier.ToString(CultureInfo.InvariantCulture)}, c={scale.Offset.ToString(CultureInfo.InvariantCulture)}) exceed decimal precision required for lossless inverse scaling of {dataType}.";
            return false;
        }

        try
        {
            scaledRaw = (engValue - c) / m;
        }
        catch (OverflowException)
        {
            error = $"Inverse-scaled raw value for '{text}' overflows decimal range for {dataType}.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryParseHexOrUInt64(string? text, out ulong value, out string? error)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Value cannot be empty. Expected 0x... hex or unsigned integer.";
            return false;
        }

        var trimmed = text.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            var hexDigits = trimmed.AsSpan(2);
            if (hexDigits.IsEmpty || !ulong.TryParse(hexDigits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value))
            {
                error = $"Invalid hexadecimal value '{text}'.";
                return false;
            }

            error = null;
            return true;
        }

        if (!ulong.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out value))
        {
            error = $"Invalid unsigned integer or hex value '{text}'. Expected 0x... or a non-negative integer.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool IsNamedNonFiniteToken(string text) =>
        text.Equals("NaN", StringComparison.OrdinalIgnoreCase)
        || text.Equals("Infinity", StringComparison.OrdinalIgnoreCase)
        || text.Equals("+Infinity", StringComparison.OrdinalIgnoreCase)
        || text.Equals("-Infinity", StringComparison.OrdinalIgnoreCase);

    private static ushort[] PackWords(ReadOnlySpan<byte> canonicalBigEndian, RegisterEndianness endianness, ushort width)
    {
        var words = new ushort[width];
        RegisterWireCodec.ReorderFromBigEndian(canonicalBigEndian, endianness, words);
        return words;
    }

    private static bool Fail(
        string message,
        out ushort[] wireRegisters,
        out DecodedModbusValue requestedValue,
        out string? error)
    {
        wireRegisters = [];
        requestedValue = default;
        error = message;
        return false;
    }
}
