using System.Text.Json;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Protocol;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class ModbusValueDecoderTests
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions();
        options.Converters.Add(new DecodedModbusValueJsonConverter());
        return options;
    }

    [Theory]
    [InlineData(RegisterEndianness.Abcd, new ushort[] { 0x0102, 0x0304 }, 0x01020304u)]
    [InlineData(RegisterEndianness.Cdab, new ushort[] { 0x0304, 0x0102 }, 0x01020304u)]
    [InlineData(RegisterEndianness.Badc, new ushort[] { 0x0201, 0x0403 }, 0x01020304u)]
    [InlineData(RegisterEndianness.Dcba, new ushort[] { 0x0403, 0x0201 }, 0x01020304u)]
    public void DecodeUInt32RespectsAllFourEndiannesses(RegisterEndianness endianness, ushort[] words, uint expected)
    {
        var result = ModbusValueDecoder.DecodeRegisters(
            words,
            TagDataType.UInt32,
            endianness,
            LinearScale.Identity,
            bitIndex: null);

        Assert.Equal(expected, result.AsUnsignedInt());
        Assert.Equal($"0x{words[0]:X4} 0x{words[1]:X4}", RegisterWireCodec.FormatRawHex(words));
    }

    [Theory]
    [InlineData(RegisterEndianness.Abcd, new ushort[] { 0x0102, 0x0304, 0x0506, 0x0708 }, 0x0102030405060708UL)]
    [InlineData(RegisterEndianness.Cdab, new ushort[] { 0x0708, 0x0506, 0x0304, 0x0102 }, 0x0102030405060708UL)]
    [InlineData(RegisterEndianness.Badc, new ushort[] { 0x0201, 0x0403, 0x0605, 0x0807 }, 0x0102030405060708UL)]
    [InlineData(RegisterEndianness.Dcba, new ushort[] { 0x0807, 0x0605, 0x0403, 0x0201 }, 0x0102030405060708UL)]
    public void DecodeUInt64RespectsAllFourEndiannesses(RegisterEndianness endianness, ushort[] words, ulong expected)
    {
        var result = ModbusValueDecoder.DecodeRegisters(
            words,
            TagDataType.UInt64,
            endianness,
            LinearScale.Identity,
            bitIndex: null);

        Assert.Equal(expected, result.AsUnsignedInt());
    }

    [Fact]
    public void DecodeInt16UInt16Int32Int64Float32Float64Hex16Hex32MatchKnownLiterals()
    {
        // INT16 -2 = 0xFFFE
        Assert.Equal(-2L, ModbusValueDecoder.DecodeRegisters([0xFFFE], TagDataType.Int16, RegisterEndianness.Abcd, LinearScale.Identity, null).AsSignedInt());
        // INT16 BADC byte swap: wire 0xFEFF -> canonical 0xFFFE = -2
        Assert.Equal(-2L, ModbusValueDecoder.DecodeRegisters([0xFEFF], TagDataType.Int16, RegisterEndianness.Badc, LinearScale.Identity, null).AsSignedInt());
        // UINT16 = 65535
        Assert.Equal(65535UL, ModbusValueDecoder.DecodeRegisters([0xFFFF], TagDataType.UInt16, RegisterEndianness.Abcd, LinearScale.Identity, null).AsUnsignedInt());
        // INT32 -123456 = 0xFFFE1DC0
        Assert.Equal(-123456L, ModbusValueDecoder.DecodeRegisters([0xFFFE, 0x1DC0], TagDataType.Int32, RegisterEndianness.Abcd, LinearScale.Identity, null).AsSignedInt());
        // INT64 MinValue preserves full 64-bit precision with identity bypass
        Assert.Equal(long.MinValue, ModbusValueDecoder.DecodeRegisters([0x8000, 0x0000, 0x0000, 0x0000], TagDataType.Int64, RegisterEndianness.Abcd, LinearScale.Identity, null).AsSignedInt());
        // UINT64 MaxValue preserves full 64-bit precision with identity bypass
        Assert.Equal(ulong.MaxValue, ModbusValueDecoder.DecodeRegisters([0xFFFF, 0xFFFF, 0xFFFF, 0xFFFF], TagDataType.UInt64, RegisterEndianness.Abcd, LinearScale.Identity, null).AsUnsignedInt());
        // FLOAT32 123.45 = 0x42F6E666 (Ryu shortest round-trip formats as "123.45")
        var f32 = ModbusValueDecoder.DecodeRegisters([0x42F6, 0xE666], TagDataType.Float32, RegisterEndianness.Abcd, LinearScale.Identity, null);
        Assert.Equal(123.45f, f32.AsFloat32());
        Assert.Equal("123.45", f32.ToInvariantString());
        // FLOAT64 -12.5 = 0xC029000000000000
        Assert.Equal(-12.5d, ModbusValueDecoder.DecodeRegisters([0xC029, 0x0000, 0x0000, 0x0000], TagDataType.Float64, RegisterEndianness.Abcd, LinearScale.Identity, null).AsFloat64());
        // HEX16 zero-padded uppercase
        Assert.Equal("0x00FF", ModbusValueDecoder.DecodeRegisters([0x00FF], TagDataType.Hex16, RegisterEndianness.Abcd, LinearScale.Identity, null).ToInvariantString());
        // HEX32 zero-padded uppercase respecting endianness
        Assert.Equal("0x0000ABCD", ModbusValueDecoder.DecodeRegisters([0xABCD, 0x0000], TagDataType.Hex32, RegisterEndianness.Cdab, LinearScale.Identity, null).ToInvariantString());
    }

    [Theory]
    [InlineData(0x0000, false)]
    [InlineData(0x0001, true)]
    [InlineData(0x8000, true)]
    public void WholeRegisterBoolTreatsZeroAsFalseAndNonZeroAsTrue(ushort word, bool expected)
    {
        var value = ModbusValueDecoder.DecodeRegisters([word], TagDataType.Bool, RegisterEndianness.Abcd, LinearScale.Identity, bitIndex: null);

        Assert.Equal(expected, value.AsBool());
    }

    [Theory]
    [InlineData(0x0001, 0, true)]
    [InlineData(0x0001, 1, false)]
    [InlineData(0x8000, 15, true)]
    [InlineData(0x7FFF, 15, false)]
    public void BitIndexedRegisterExtractsLsbFirstBit(ushort word, byte bitIndex, bool expected)
    {
        var value = ModbusValueDecoder.DecodeRegisters([word], TagDataType.Bool, RegisterEndianness.Abcd, LinearScale.Identity, bitIndex);

        Assert.Equal(expected, value.AsBool());
    }

    [Fact]
    public void BitIndexedRegisterRejectsByteSwappedEndianness()
    {
        Assert.Throws<ArgumentException>(() =>
            ModbusValueDecoder.DecodeRegisters([0x0002], TagDataType.Bool, RegisterEndianness.Badc, LinearScale.Identity, bitIndex: 1));
        Assert.Throws<ArgumentException>(() =>
            ModbusValueDecoder.DecodeRegisters([0x0002], TagDataType.Bool, RegisterEndianness.Dcba, LinearScale.Identity, bitIndex: 1));
    }

    [Fact]
    public void LinearScalingUsesLosslessDecimalForIntegersAndDoubleForFloats()
    {
        Assert.True(LinearScale.TryParse("0.1", "0.5", out var scale, out var err), err);
        var scaledInt = ModbusValueDecoder.DecodeRegisters([235], TagDataType.UInt16, RegisterEndianness.Abcd, scale, bitIndex: null);
        Assert.Equal(24.0m, scaledInt.AsDecimal());
        Assert.Equal("24.0", scaledInt.ToInvariantString());

        Assert.True(LinearScale.TryParse("0.1", "0", out var decScale, out err), err);
        var exactTenths = ModbusValueDecoder.DecodeRegisters([3], TagDataType.Int16, RegisterEndianness.Abcd, decScale, bitIndex: null);
        Assert.Equal(0.3m, exactTenths.AsDecimal());
        Assert.Equal("0.3", exactTenths.ToInvariantString());

        Assert.True(LinearScale.TryParse("2.0", "1.5", out var floatScale, out err), err);
        var scaledFloat = ModbusValueDecoder.DecodeRegisters([0x4120, 0x0000], TagDataType.Float32, RegisterEndianness.Abcd, floatScale, bitIndex: null);
        Assert.Equal(21.5d, scaledFloat.AsFloat64());

        Assert.True(LinearScale.TryParse("1.00000000000000001", "0", out var nearOne, out err), err);
        Assert.False(nearOne.IsIdentity);
        Assert.Equal(1.00000000000000001m, ModbusValueDecoder.DecodeRegisters([1], TagDataType.UInt16, RegisterEndianness.Abcd, nearOne, bitIndex: null).AsDecimal());

        var decimalCtor = new LinearScale(0.1m, 0.5m);
        Assert.Equal(24.0m, ModbusValueDecoder.DecodeRegisters([235], TagDataType.UInt16, RegisterEndianness.Abcd, decimalCtor, bitIndex: null).AsDecimal());
    }

    [Fact]
    public void IdentityScalingPreservesNegativeZeroAndNaNBitPatterns()
    {
        var negZero = ModbusValueDecoder.DecodeRegisters([0x8000, 0x0000, 0x0000, 0x0000], TagDataType.Float64, RegisterEndianness.Abcd, LinearScale.Identity, null);
        Assert.True(double.IsNegative(negZero.AsFloat64()));
        Assert.Equal(0.0d, negZero.AsFloat64());

        var nan = ModbusValueDecoder.DecodeRegisters([0x7FC0, 0x0000], TagDataType.Float32, RegisterEndianness.Abcd, LinearScale.Identity, null);
        Assert.True(float.IsNaN(nan.AsFloat32()));
        Assert.Equal("\"NaN\"", JsonSerializer.Serialize(nan, JsonOptions));
    }

    [Theory]
    [InlineData("0", "0")]
    [InlineData("NaN", "0")]
    [InlineData("1", "Infinity")]
    public void LinearScaleTryParseRejectsZeroMultiplierAndNonFiniteValues(string mult, string offset)
    {
        Assert.False(LinearScale.TryParse(mult, offset, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData(TagDataType.Bool)]
    [InlineData(TagDataType.Hex16)]
    [InlineData(TagDataType.Hex32)]
    public void LinearScaleRejectsNonIdentityScalingOnBoolAndHexTypes(TagDataType dataType)
    {
        Assert.True(LinearScale.TryParse("2", "0", out var scale, out _));
        Assert.NotNull(scale.ValidateForDataType(dataType));
        Assert.Null(LinearScale.Identity.ValidateForDataType(dataType));
    }

    [Fact]
    public void CoilRawHexFormatsAs0x01Or0x00()
    {
        Assert.Equal("0x01", RegisterWireCodec.FormatCoilRawHex(true));
        Assert.Equal("0x00", RegisterWireCodec.FormatCoilRawHex(false));
    }

    [Fact]
    public async Task RawReadServiceDecodesMultipleFloat32ElementsAdvancingAddressesByWidth()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero));
        await using var server = new InMemoryModbusTcpServer(time);
        // HR:100 = 123.45f (0x42F6 0xE666), HR:102 = -10.5f (0xC128 0x0000)
        server.HoldingRegisters[100] = 0x42F6;
        server.HoldingRegisters[101] = 0xE666;
        server.HoldingRegisters[102] = 0xC128;
        server.HoldingRegisters[103] = 0x0000;

        var request = new RawReadRequest(
            new TcpConnectionOptions("10.0.1.20", 502),
            UnitId: 1,
            new ModbusAddress(ModbusArea.HoldingRegister, 100),
            Quantity: 4,
            TagDataType.Float32,
            RegisterEndianness.Abcd,
            LinearScale.Identity,
            TimeSpan.FromSeconds(2));

        var result = await RawReadService.ExecuteAsync(request, server, time, NullModbusDiagnosticsSink.Instance);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.Items.Count);
        Assert.Equal("HR:100", result.Items[0].Address);
        Assert.Equal("0x42F6 0xE666", result.Items[0].RawHex);
        Assert.Equal("123.45", result.Items[0].Value!.Value.ToInvariantString());
        Assert.Equal("HR:102", result.Items[1].Address);
        Assert.Equal("0xC128 0x0000", result.Items[1].RawHex);
        Assert.Equal("-10.5", result.Items[1].Value!.Value.ToInvariantString());
    }
}
