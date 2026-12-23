using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core.Persistence;

/// <summary>
/// Maps decoded engineering values into the sparse exact columns of <c>tag_samples</c>
/// (spec §6.3, ADR 0001).
/// </summary>
public static class TagSampleValueMapper
{
    public static (double? ValueDouble, long? ValueInt, decimal? ValueNumeric, bool? ValueBool) Map(
        TagDataType dataType,
        SampleQuality quality,
        DecodedModbusValue? value)
    {
        if (quality != SampleQuality.Good || value is null)
        {
            return (null, null, null, null);
        }

        var v = value.Value;
        return dataType switch
        {
            TagDataType.Bool => (null, null, null, v.AsBool()),
            TagDataType.Float32 => (v.Kind == DecodedValueKind.Float32 ? (double)v.AsFloat32() : v.AsFloat64(), null, null, null),
            TagDataType.Float64 => (v.AsFloat64(), null, null, null),
            TagDataType.Hex16 or TagDataType.Hex32 => (null, (long)v.AsUnsignedInt(), null, null),
            TagDataType.Int16 or TagDataType.Int32 or TagDataType.Int64 => MapSigned(v),
            TagDataType.UInt16 or TagDataType.UInt32 => MapUnsigned32(v),
            TagDataType.UInt64 => MapUnsigned64(v),
            _ => throw new ArgumentOutOfRangeException(nameof(dataType), dataType, "Unsupported TagDataType."),
        };
    }

    private static (double? ValueDouble, long? ValueInt, decimal? ValueNumeric, bool? ValueBool) MapSigned(DecodedModbusValue v) =>
        v.Kind switch
        {
            DecodedValueKind.SignedInt => (null, v.AsSignedInt(), null, null),
            DecodedValueKind.Decimal => (null, null, v.AsDecimal(), null),
            DecodedValueKind.Float64 => (v.AsFloat64(), null, null, null),
            _ => throw new InvalidOperationException($"Unexpected decoded value kind '{v.Kind}' for signed integer Tag."),
        };

    private static (double? ValueDouble, long? ValueInt, decimal? ValueNumeric, bool? ValueBool) MapUnsigned32(DecodedModbusValue v) =>
        v.Kind switch
        {
            DecodedValueKind.UnsignedInt => (null, (long)v.AsUnsignedInt(), null, null),
            DecodedValueKind.Decimal => (null, null, v.AsDecimal(), null),
            DecodedValueKind.Float64 => (v.AsFloat64(), null, null, null),
            _ => throw new InvalidOperationException($"Unexpected decoded value kind '{v.Kind}' for unsigned 16/32-bit Tag."),
        };

    private static (double? ValueDouble, long? ValueInt, decimal? ValueNumeric, bool? ValueBool) MapUnsigned64(DecodedModbusValue v) =>
        v.Kind switch
        {
            DecodedValueKind.UnsignedInt => (null, null, (decimal)v.AsUnsignedInt(), null),
            DecodedValueKind.Decimal => (null, null, v.AsDecimal(), null),
            DecodedValueKind.Float64 => (v.AsFloat64(), null, null, null),
            _ => throw new InvalidOperationException($"Unexpected decoded value kind '{v.Kind}' for UINT64 Tag."),
        };
}
