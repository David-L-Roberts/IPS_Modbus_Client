using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Batch;
using Ips.Modbus.Protocol;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class BatchConditionEvaluatorTests
{
    [Theory]
    [InlineData(BatchConditionOperator.Eq, true, true, true)]
    [InlineData(BatchConditionOperator.Eq, true, false, false)]
    [InlineData(BatchConditionOperator.Ne, true, false, true)]
    [InlineData(BatchConditionOperator.Ne, false, false, false)]
    public void EvaluatesBoolEqualityAndInequality(BatchConditionOperator op, bool actual, bool expected, bool shouldMatch)
    {
        var spec = new BatchConditionSpec(op, TagDataType.Bool, $"{BatchTokens.ToOperatorToken(op)} {expected}", ExpectedBool: expected);
        var result = BatchConditionEvaluator.Evaluate(DecodedModbusValue.FromBool(actual), spec);
        Assert.Equal(shouldMatch, result.Matched);
    }

    [Fact]
    public void EvaluatesHexEqualityAndInequality()
    {
        var eqSpec = new BatchConditionSpec(BatchConditionOperator.Eq, TagDataType.Hex16, "eq 0x00FF", ExpectedHex: 0x00FF);
        Assert.True(BatchConditionEvaluator.Evaluate(DecodedModbusValue.FromHex("0x00FF", 0x00FF), eqSpec).Matched);
        Assert.False(BatchConditionEvaluator.Evaluate(DecodedModbusValue.FromHex("0x0100", 0x0100), eqSpec).Matched);

        var neSpec = new BatchConditionSpec(BatchConditionOperator.Ne, TagDataType.Hex32, "ne 0xDEADBEEF", ExpectedHex: 0xDEADBEEF);
        Assert.True(BatchConditionEvaluator.Evaluate(DecodedModbusValue.FromHex("0x00000001", 1), neSpec).Matched);
    }

    [Theory]
    [InlineData(BatchConditionOperator.Eq, 100.4, 100.0, 0.5, true)]
    [InlineData(BatchConditionOperator.Eq, 100.6, 100.0, 0.5, false)]
    [InlineData(BatchConditionOperator.Ne, 100.4, 100.0, 0.5, false)]
    [InlineData(BatchConditionOperator.Ne, 100.6, 100.0, 0.5, true)]
    public void EvaluatesNumericToleranceInclusively(BatchConditionOperator op, double actual, double expected, double tolerance, bool shouldMatch)
    {
        var spec = new BatchConditionSpec(
            op,
            TagDataType.Float64,
            "tol",
            ExpectedDecimal: (decimal)expected,
            ExpectedDouble: expected,
            ToleranceDecimal: (decimal)tolerance,
            ToleranceDouble: tolerance);
        var result = BatchConditionEvaluator.Evaluate(DecodedModbusValue.FromFloat64(actual), spec);
        Assert.Equal(shouldMatch, result.Matched);
    }

    [Fact]
    public void EvaluatesInclusiveRangeAndOrderingWithExact64BitPrecision()
    {
        var range = new BatchConditionSpec(
            BatchConditionOperator.Range,
            TagDataType.UInt64,
            "range [10, 20]",
            MinDecimal: 10m,
            MinDouble: 10.0,
            MaxDecimal: 20m,
            MaxDouble: 20.0);
        Assert.True(BatchConditionEvaluator.Evaluate(DecodedModbusValue.FromUnsignedInt(10), range).Matched);
        Assert.True(BatchConditionEvaluator.Evaluate(DecodedModbusValue.FromUnsignedInt(20), range).Matched);
        Assert.False(BatchConditionEvaluator.Evaluate(DecodedModbusValue.FromUnsignedInt(9), range).Matched);
        Assert.False(BatchConditionEvaluator.Evaluate(DecodedModbusValue.FromUnsignedInt(21), range).Matched);

        const ulong bigA = 9007199254740993UL; // 2^53 + 1 (loses precision in double!)
        const ulong bigB = 9007199254740992UL; // 2^53
        var eqBig = new BatchConditionSpec(BatchConditionOperator.Eq, TagDataType.UInt64, "eq big", ExpectedDecimal: bigB, ExpectedDouble: bigB);
        Assert.False(BatchConditionEvaluator.Evaluate(DecodedModbusValue.FromUnsignedInt(bigA), eqBig).Matched);
    }

    [Theory]
    [InlineData(BatchConditionOperator.Eq, false)]
    [InlineData(BatchConditionOperator.Ne, true)]
    [InlineData(BatchConditionOperator.Gt, false)]
    [InlineData(BatchConditionOperator.Gte, false)]
    [InlineData(BatchConditionOperator.Lt, false)]
    [InlineData(BatchConditionOperator.Lte, false)]
    [InlineData(BatchConditionOperator.Range, false)]
    public void EvaluatesNaNPerSpecSemantics(BatchConditionOperator op, bool shouldMatch)
    {
        var spec = op == BatchConditionOperator.Range
            ? new BatchConditionSpec(op, TagDataType.Float32, "range [0, 10]", MinDecimal: 0m, MinDouble: 0, MaxDecimal: 10m, MaxDouble: 10)
            : new BatchConditionSpec(op, TagDataType.Float32, "cond 0", ExpectedDecimal: 0m, ExpectedDouble: 0);

        var result = BatchConditionEvaluator.Evaluate(DecodedModbusValue.FromFloat32(float.NaN), spec);
        Assert.Equal(shouldMatch, result.Matched);
        Assert.Equal("NaN", result.ActualDisplay);
        if (!shouldMatch)
        {
            Assert.Contains("actual: \"NaN\"", result.MismatchDetail, StringComparison.Ordinal);
        }
    }
}
