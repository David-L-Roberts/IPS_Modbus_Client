using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ips.Modbus.Client.Core;

/// <summary>
/// Strongly typed discriminated value produced by <see cref="ModbusValueDecoder"/>.
/// </summary>
[SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Discriminator names mirror decoded Modbus value kinds.")]
public enum DecodedValueKind
{
    Bool,
    SignedInt,
    UnsignedInt,
    Decimal,
    Float32,
    Float64,
    Hex,
}

/// <summary>
/// Strongly typed decoded Modbus engineering or raw value preserving exact numeric precision.
/// </summary>
[JsonConverter(typeof(DecodedModbusValueJsonConverter))]
public readonly record struct DecodedModbusValue
{
    public DecodedValueKind Kind { get; }
    private readonly bool _boolValue;
    private readonly long _signedValue;
    private readonly ulong _unsignedValue;
    private readonly decimal _decimalValue;
    private readonly float _float32Value;
    private readonly double _float64Value;
    private readonly string? _hexFormatted;

    private DecodedModbusValue(
        DecodedValueKind kind,
        bool boolValue = false,
        long signedValue = 0,
        ulong unsignedValue = 0,
        decimal decimalValue = 0m,
        float float32Value = 0f,
        double float64Value = 0d,
        string? hexFormatted = null)
    {
        Kind = kind;
        _boolValue = boolValue;
        _signedValue = signedValue;
        _unsignedValue = unsignedValue;
        _decimalValue = decimalValue;
        _float32Value = float32Value;
        _float64Value = float64Value;
        _hexFormatted = hexFormatted;
    }

    public static DecodedModbusValue FromBool(bool value) => new(DecodedValueKind.Bool, boolValue: value);
    public static DecodedModbusValue FromSignedInt(long value) => new(DecodedValueKind.SignedInt, signedValue: value);
    public static DecodedModbusValue FromUnsignedInt(ulong value) => new(DecodedValueKind.UnsignedInt, unsignedValue: value);
    public static DecodedModbusValue FromDecimal(decimal value) => new(DecodedValueKind.Decimal, decimalValue: value);
    public static DecodedModbusValue FromFloat32(float value) => new(DecodedValueKind.Float32, float32Value: value);
    public static DecodedModbusValue FromFloat64(double value) => new(DecodedValueKind.Float64, float64Value: value);
    public static DecodedModbusValue FromHex(string formattedHex, uint rawValue) =>
        new(DecodedValueKind.Hex, unsignedValue: rawValue, hexFormatted: formattedHex);

    public bool AsBool() => Kind == DecodedValueKind.Bool ? _boolValue : throw new InvalidOperationException($"Value is {Kind}, not Bool.");
    public long AsSignedInt() => Kind == DecodedValueKind.SignedInt ? _signedValue : throw new InvalidOperationException($"Value is {Kind}, not SignedInt.");
    public ulong AsUnsignedInt() => Kind is DecodedValueKind.UnsignedInt or DecodedValueKind.Hex ? _unsignedValue : throw new InvalidOperationException($"Value is {Kind}, not UnsignedInt.");
    public decimal AsDecimal() => Kind == DecodedValueKind.Decimal ? _decimalValue : throw new InvalidOperationException($"Value is {Kind}, not Decimal.");
    public float AsFloat32() => Kind == DecodedValueKind.Float32 ? _float32Value : throw new InvalidOperationException($"Value is {Kind}, not Float32.");
    public double AsFloat64() => Kind == DecodedValueKind.Float64 ? _float64Value : throw new InvalidOperationException($"Value is {Kind}, not Float64.");
    public string AsHex() => Kind == DecodedValueKind.Hex ? _hexFormatted! : throw new InvalidOperationException($"Value is {Kind}, not Hex.");

    public string ToInvariantString() => Kind switch
    {
        DecodedValueKind.Bool => _boolValue ? "true" : "false",
        DecodedValueKind.SignedInt => _signedValue.ToString(CultureInfo.InvariantCulture),
        DecodedValueKind.UnsignedInt => _unsignedValue.ToString(CultureInfo.InvariantCulture),
        DecodedValueKind.Decimal => _decimalValue.ToString(CultureInfo.InvariantCulture),
        DecodedValueKind.Float32 => FormatFloat(_float32Value),
        DecodedValueKind.Float64 => FormatDouble(_float64Value),
        DecodedValueKind.Hex => _hexFormatted!,
        _ => string.Empty,
    };

    public override string ToString() => ToInvariantString();

    internal void WriteJsonValue(Utf8JsonWriter writer)
    {
        switch (Kind)
        {
            case DecodedValueKind.Bool:
                writer.WriteBooleanValue(_boolValue);
                break;
            case DecodedValueKind.SignedInt:
                writer.WriteNumberValue(_signedValue);
                break;
            case DecodedValueKind.UnsignedInt:
                writer.WriteNumberValue(_unsignedValue);
                break;
            case DecodedValueKind.Decimal:
                writer.WriteNumberValue(_decimalValue);
                break;
            case DecodedValueKind.Float32:
                if (float.IsNaN(_float32Value) || float.IsInfinity(_float32Value))
                {
                    writer.WriteStringValue(FormatFloat(_float32Value));
                }
                else
                {
                    writer.WriteNumberValue(_float32Value);
                }

                break;
            case DecodedValueKind.Float64:
                if (double.IsNaN(_float64Value) || double.IsInfinity(_float64Value))
                {
                    writer.WriteStringValue(FormatDouble(_float64Value));
                }
                else
                {
                    writer.WriteNumberValue(_float64Value);
                }

                break;
            case DecodedValueKind.Hex:
                writer.WriteStringValue(_hexFormatted);
                break;
            default:
                writer.WriteNullValue();
                break;
        }
    }

    private static string FormatFloat(float value)
    {
        if (float.IsNaN(value))
        {
            return "NaN";
        }

        if (float.IsPositiveInfinity(value))
        {
            return "Infinity";
        }

        if (float.IsNegativeInfinity(value))
        {
            return "-Infinity";
        }

        return value.ToString("G", CultureInfo.InvariantCulture);
    }

    private static string FormatDouble(double value)
    {
        if (double.IsNaN(value))
        {
            return "NaN";
        }

        if (double.IsPositiveInfinity(value))
        {
            return "Infinity";
        }

        if (double.IsNegativeInfinity(value))
        {
            return "-Infinity";
        }

        return value.ToString("G", CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// Trim-safe JSON converter for <see cref="DecodedModbusValue"/> supporting named floating-point literals.
/// </summary>
public sealed class DecodedModbusValueJsonConverter : JsonConverter<DecodedModbusValue>
{
    public override DecodedModbusValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException("Deserializing DecodedModbusValue is not supported.");

    public override void Write(Utf8JsonWriter writer, DecodedModbusValue value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        value.WriteJsonValue(writer);
    }
}
