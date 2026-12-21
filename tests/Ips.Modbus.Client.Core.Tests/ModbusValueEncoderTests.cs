using Ips.Modbus.Client.Core;
using Ips.Modbus.Protocol;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class ModbusValueEncoderTests
{
    [Fact]
    public void IdentityBypassPreservesFull64BitIntegerPrecisionAndExactFloatBits()
    {
        Assert.True(ModbusValueEncoder.TryEncodeRegisterValue(
            long.MinValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TagDataType.Int64,
            RegisterEndianness.Abcd,
            LinearScale.Identity,
            rawBypass: false,
            out var int64Words,
            out var int64Req,
            out var int64Err), int64Err);
        Assert.Equal(new ushort[] { 0x8000, 0x0000, 0x0000, 0x0000 }, int64Words);
        Assert.Equal(long.MinValue, int64Req.AsSignedInt());

        Assert.True(ModbusValueEncoder.TryEncodeRegisterValue(
            ulong.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TagDataType.UInt64,
            RegisterEndianness.Abcd,
            LinearScale.Identity,
            rawBypass: false,
            out var uint64Words,
            out var uint64Req,
            out var uint64Err), uint64Err);
        Assert.Equal(new ushort[] { 0xFFFF, 0xFFFF, 0xFFFF, 0xFFFF }, uint64Words);
        Assert.Equal(ulong.MaxValue, uint64Req.AsUnsignedInt());

        Assert.True(ModbusValueEncoder.TryEncodeRegisterValue(
            "123.45",
            TagDataType.Float32,
            RegisterEndianness.Abcd,
            LinearScale.Identity,
            rawBypass: false,
            out var f32Words,
            out var f32Req,
            out var f32Err), f32Err);
        Assert.Equal(new ushort[] { 0x42F6, 0xE666 }, f32Words);
        Assert.Equal(123.45f, f32Req.AsFloat32());

        Assert.True(ModbusValueEncoder.TryEncodeRegisterValue(
            "-12.5",
            TagDataType.Float64,
            RegisterEndianness.Abcd,
            LinearScale.Identity,
            rawBypass: false,
            out var f64Words,
            out var f64Req,
            out var f64Err), f64Err);
        Assert.Equal(new ushort[] { 0xC029, 0x0000, 0x0000, 0x0000 }, f64Words);
        Assert.Equal(-12.5d, f64Req.AsFloat64());
    }

    [Theory]
    [InlineData("5", 2.0, 0.0, TagDataType.Int16, 0x0003)] // 5 / 2 = 2.5 -> 3 AwayFromZero
    [InlineData("-5", 2.0, 0.0, TagDataType.Int16, 0xFFFD)] // -5 / 2 = -2.5 -> -3 AwayFromZero
    [InlineData("24.0", 0.1, 0.5, TagDataType.UInt16, 235)] // exact decimal (24.0 - 0.5) / 0.1 = 235
    [InlineData("0.35", 0.1, 0.0, TagDataType.UInt16, 4)] // 3.5 -> 4 AwayFromZero (no binary float drift!)
    [InlineData("-0.35", 0.1, 0.0, TagDataType.Int16, unchecked((ushort)(short)-4))] // -3.5 -> -4 AwayFromZero
    [InlineData("10", 2.0, 1.0, TagDataType.Int16, 5)] // (10 - 1) / 2 = 4.5 -> 5 AwayFromZero
    public void InverseScalingForIntegersUsesLosslessDecimalWithAwayFromZeroRounding(
        string input,
        double m,
        double c,
        TagDataType dataType,
        ushort expectedWord)
    {
        var scale = new LinearScale((decimal)m, (decimal)c);

        var ok = ModbusValueEncoder.TryEncodeRegisterValue(
            input,
            dataType,
            RegisterEndianness.Abcd,
            scale,
            rawBypass: false,
            out var words,
            out _,
            out var error);

        Assert.True(ok, error);
        Assert.Equal([expectedWord], words);
    }

    [Fact]
    public void InverseScalingForFloatingPointUsesDoubleArithmetic()
    {
        // y = 0.5 * x + 10.0 => for y = 71.725, x = (71.725 - 10.0) / 0.5 = 123.45
        var scale = new LinearScale(0.5m, 10.0m);

        var ok = ModbusValueEncoder.TryEncodeRegisterValue(
            "71.725",
            TagDataType.Float32,
            RegisterEndianness.Abcd,
            scale,
            rawBypass: false,
            out var words,
            out var req,
            out var error);

        Assert.True(ok, error);
        Assert.Equal(new ushort[] { 0x42F6, 0xE666 }, words);
        Assert.Equal(71.725d, req.AsFloat64());
    }

    [Fact]
    public void RawBypassIgnoresNonIdentityScaleAndAllowsDirectWireValue()
    {
        var scale = new LinearScale(0.1m, 5.0m);

        var ok = ModbusValueEncoder.TryEncodeRegisterValue(
            "235",
            TagDataType.UInt16,
            RegisterEndianness.Abcd,
            scale,
            rawBypass: true,
            out var words,
            out var req,
            out var error);

        Assert.True(ok, error);
        Assert.Equal(new ushort[] { 235 }, words);
        Assert.Equal(235UL, req.AsUnsignedInt());
    }

    [Theory]
    [InlineData(RegisterEndianness.Abcd, new ushort[] { 0x0102, 0x0304 })]
    [InlineData(RegisterEndianness.Cdab, new ushort[] { 0x0304, 0x0102 })]
    [InlineData(RegisterEndianness.Badc, new ushort[] { 0x0201, 0x0403 })]
    [InlineData(RegisterEndianness.Dcba, new ushort[] { 0x0403, 0x0201 })]
    public void Hex32AcceptsHexAndUnsignedIntegerInputsAcrossAllEndiannesses(
        RegisterEndianness endianness,
        ushort[] expectedWords)
    {
        Assert.True(ModbusValueEncoder.TryEncodeRegisterValue(
            "0x01020304",
            TagDataType.Hex32,
            endianness,
            LinearScale.Identity,
            rawBypass: false,
            out var fromHex,
            out var hexReq,
            out var hexErr), hexErr);
        Assert.Equal(expectedWords, fromHex);
        Assert.Equal("0x01020304", hexReq.AsHex());

        Assert.True(ModbusValueEncoder.TryEncodeRegisterValue(
            "16909060", // 0x01020304
            TagDataType.Hex32,
            endianness,
            LinearScale.Identity,
            rawBypass: false,
            out var fromDec,
            out var decReq,
            out var decErr), decErr);
        Assert.Equal(expectedWords, fromDec);
        Assert.Equal("0x01020304", decReq.AsHex());
    }

    [Fact]
    public void Hex16AndBoolEncodeProperlyAndTryParseMaskAcceptsHexOrUInt16()
    {
        Assert.True(ModbusValueEncoder.TryEncodeRegisterValue(
            "0x00FF",
            TagDataType.Hex16,
            RegisterEndianness.Badc,
            LinearScale.Identity,
            rawBypass: false,
            out var hex16Words,
            out var hex16Req,
            out _));
        Assert.Equal(new ushort[] { 0xFF00 }, hex16Words);
        Assert.Equal("0x00FF", hex16Req.AsHex());

        Assert.True(ModbusValueEncoder.TryEncodeRegisterValue(
            "255",
            TagDataType.Hex16,
            RegisterEndianness.Abcd,
            LinearScale.Identity,
            rawBypass: false,
            out var hex16DecWords,
            out _,
            out _));
        Assert.Equal(new ushort[] { 0x00FF }, hex16DecWords);

        Assert.True(ModbusValueEncoder.TryEncodeRegisterValue(
            "true",
            TagDataType.Bool,
            RegisterEndianness.Abcd,
            LinearScale.Identity,
            rawBypass: false,
            out var boolTrueWords,
            out var boolTrueReq,
            out _));
        Assert.Equal(new ushort[] { 0x0001 }, boolTrueWords);
        Assert.True(boolTrueReq.AsBool());

        Assert.True(ModbusValueEncoder.TryEncodeRegisterValue(
            "false",
            TagDataType.Bool,
            RegisterEndianness.Abcd,
            LinearScale.Identity,
            rawBypass: false,
            out var boolFalseWords,
            out _,
            out _));
        Assert.Equal(new ushort[] { 0x0000 }, boolFalseWords);

        Assert.True(ModbusValueEncoder.TryParseUInt16Mask("0xFFFE", out var hexMask, out _));
        Assert.Equal((ushort)0xFFFE, hexMask);
        Assert.True(ModbusValueEncoder.TryParseUInt16Mask("65534", out var decMask, out _));
        Assert.Equal((ushort)0xFFFE, decMask);
        Assert.False(ModbusValueEncoder.TryParseUInt16Mask("0x10000", out _, out _));
        Assert.False(ModbusValueEncoder.TryParseUInt16Mask("-1", out _, out _));
    }

    [Theory]
    [InlineData("NaN", TagDataType.Float32, 1.0, 0.0)]
    [InlineData("Infinity", TagDataType.Float32, 1.0, 0.0)]
    [InlineData("-Infinity", TagDataType.Float64, 1.0, 0.0)]
    [InlineData("1e40", TagDataType.Float32, 1.0, 0.0)] // overflows float32
    [InlineData("1e400", TagDataType.Float64, 1.0, 0.0)] // overflows float64
    [InlineData("NaN", TagDataType.Int16, 0.1, 0.0)]
    [InlineData("Infinity", TagDataType.UInt16, 1.0, 0.0)]
    [InlineData("-1", TagDataType.UInt16, 1.0, 0.0)]
    [InlineData("65536", TagDataType.UInt16, 1.0, 0.0)]
    [InlineData("32768", TagDataType.Int16, 1.0, 0.0)]
    [InlineData("-32769", TagDataType.Int16, 1.0, 0.0)]
    [InlineData("10000", TagDataType.Int16, 0.1, 0.0)] // inverse = 100000 > Int16.MaxValue
    [InlineData("1.5", TagDataType.UInt16, 1.0, 0.0)] // identity integer rejects fractional
    [InlineData("0x10000", TagDataType.Hex16, 1.0, 0.0)]
    [InlineData("-1", TagDataType.Hex16, 1.0, 0.0)]
    public void EncoderRejectsNonFiniteAndOverflowValues(
        string input,
        TagDataType dataType,
        double m,
        double c)
    {
        var scale = new LinearScale((decimal)m, (decimal)c);

        var ok = ModbusValueEncoder.TryEncodeRegisterValue(
            input,
            dataType,
            RegisterEndianness.Abcd,
            scale,
            rawBypass: false,
            out _,
            out _,
            out var error);

        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void ScaleValidationRejectsNonIdentityScaleOnHexAndBoolWhenNotRaw()
    {
        var scale = new LinearScale(2.0m, 0.0m);

        Assert.False(ModbusValueEncoder.TryEncodeRegisterValue(
            "0x0001",
            TagDataType.Hex16,
            RegisterEndianness.Abcd,
            scale,
            rawBypass: false,
            out _,
            out _,
            out var err));
        Assert.Contains("Non-identity", err, StringComparison.OrdinalIgnoreCase);

        Assert.True(ModbusValueEncoder.TryEncodeRegisterValue(
            "0x0001",
            TagDataType.Hex16,
            RegisterEndianness.Abcd,
            scale,
            rawBypass: true,
            out var words,
            out _,
            out var rawErr), rawErr);
        Assert.Equal(new ushort[] { 1 }, words);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("1", true)]
    [InlineData("false", false)]
    [InlineData("False", false)]
    [InlineData("0", false)]
    public void TryEncodeBoolAcceptsCanonicalLiterals(string input, bool expected)
    {
        Assert.True(ModbusValueEncoder.TryEncodeBool(input, out var value, out var error), error);
        Assert.Equal(expected, value);
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("2")]
    [InlineData("")]
    public void TryEncodeBoolRejectsInvalidLiterals(string input)
    {
        Assert.False(ModbusValueEncoder.TryEncodeBool(input, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }
}
