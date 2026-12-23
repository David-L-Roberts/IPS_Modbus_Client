using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.Protocol;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class TagHistoryFilterTests
{
    private static readonly Guid SessionId = Guid.Parse("0193a000-0000-7000-8000-000000000001");
    private static readonly DateTimeOffset T0 = new(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void EnableTagHistoryFalseDisablesAllSamplesWhileTrueObeysPerTagHistoryMode()
    {
        var rules = new[]
        {
            new TagHistoryRule(1, "Disabled.A", EnableTagHistory: false, TagDataType.UInt16, HistoryMode.EveryPoll, null, null, null),
            new TagHistoryRule(2, "Enabled.None", EnableTagHistory: true, TagDataType.UInt16, HistoryMode.None, null, null, null),
            new TagHistoryRule(3, "Enabled.Every", EnableTagHistory: true, TagDataType.UInt16, HistoryMode.EveryPoll, 100, 5000, 10000),
        };
        var filter = new TagHistoryFilter(SessionId, rules);

        var batch1 = new[]
        {
            GoodSample("Disabled.A", T0, DecodedModbusValue.FromUnsignedInt(10)),
            GoodSample("Enabled.None", T0, DecodedModbusValue.FromUnsignedInt(20)),
            GoodSample("Enabled.Every", T0, DecodedModbusValue.FromUnsignedInt(30)),
        };
        var emitted1 = filter.Filter(batch1);
        Assert.Single(emitted1);
        Assert.Equal(3, emitted1[0].TagId);
        Assert.Equal(30L, emitted1[0].ValueInt);

        // EveryPoll ignores deadband/min/max and still logs identical value immediately.
        var batch2 = new[]
        {
            GoodSample("Disabled.A", T0.AddMilliseconds(100), DecodedModbusValue.FromUnsignedInt(999)),
            GoodSample("Enabled.None", T0.AddMilliseconds(100), DecodedModbusValue.FromUnsignedInt(888)),
            GoodSample("Enabled.Every", T0.AddMilliseconds(100), DecodedModbusValue.FromUnsignedInt(30)),
            BadSample("Disabled.A", T0.AddMilliseconds(100), SampleQuality.BadTimeout, "timeout"),
            BadSample("Enabled.None", T0.AddMilliseconds(100), SampleQuality.BadTimeout, "timeout"),
        };
        var emitted2 = filter.Filter(batch2);
        Assert.Single(emitted2);
        Assert.Equal(3, emitted2[0].TagId);
    }

    [Fact]
    public void OnChangeLogsFirstGoodSuppressesBelowMinComparesAgainstLastLoggedAndForcesHeartbeatAtMax()
    {
        var rule = new TagHistoryRule(
            TagId: 1,
            TagName: "Temp",
            EnableTagHistory: true,
            DataType: TagDataType.Float64,
            HistoryMode: HistoryMode.OnChange,
            HistoryDeadband: 2.0,
            HistoryMinSampleTimeMs: 1000,
            HistoryMaxSampleTimeMs: 5000);
        var filter = new TagHistoryFilter(SessionId, [rule]);

        // First Good establishes baseline (10.0 @ 0ms) immediately.
        Assert.NotNull(filter.Evaluate(GoodSample("Temp", T0, DecodedModbusValue.FromFloat64(10.0))));

        // At 500ms (< min 1000ms), large jump to 20.0 is suppressed and MUST NOT update lastLoggedValue.
        Assert.Null(filter.Evaluate(GoodSample("Temp", T0.AddMilliseconds(500), DecodedModbusValue.FromFloat64(20.0))));

        // At 1000ms (== min), 11.9 vs lastLoggedValue 10.0 => diff 1.9 < deadband 2.0 => suppressed.
        Assert.Null(filter.Evaluate(GoodSample("Temp", T0.AddMilliseconds(1000), DecodedModbusValue.FromFloat64(11.9))));

        // At 1500ms, 12.0 vs lastLoggedValue 10.0 => diff 2.0 >= deadband 2.0 => logged! Resets baseline to (12.0, 1500ms).
        var logged2 = filter.Evaluate(GoodSample("Temp", T0.AddMilliseconds(1500), DecodedModbusValue.FromFloat64(12.0)));
        Assert.NotNull(logged2);
        Assert.Equal(12.0, logged2.ValueDouble);

        // At 6499ms (elapsed 4999ms < max 5000ms), diff 0.5 < deadband => suppressed.
        Assert.Null(filter.Evaluate(GoodSample("Temp", T0.AddMilliseconds(6499), DecodedModbusValue.FromFloat64(12.5))));

        // At 6500ms (elapsed 5000ms >= max 5000ms), still within deadband => forced heartbeat! Resets lastLoggedTime to 6500ms.
        var heartbeat = filter.Evaluate(GoodSample("Temp", T0.AddMilliseconds(6500), DecodedModbusValue.FromFloat64(12.5)));
        Assert.NotNull(heartbeat);
        Assert.Equal(12.5, heartbeat.ValueDouble);
        Assert.Equal(T0.AddMilliseconds(6500), heartbeat.Time);

        // At 7000ms (elapsed 500ms since heartbeat < min 1000ms), jump is suppressed.
        Assert.Null(filter.Evaluate(GoodSample("Temp", T0.AddMilliseconds(7000), DecodedModbusValue.FromFloat64(50.0))));
    }

    [Fact]
    public void OnChangeComparesInt64AndUInt64BeyondDoublePrecisionLosslessly()
    {
        var i64Rule = new TagHistoryRule(1, "BigI64", true, TagDataType.Int64, HistoryMode.OnChange, 1.0, null, null);
        var u64Rule = new TagHistoryRule(2, "BigU64", true, TagDataType.UInt64, HistoryMode.OnChange, 2.0, null, null);
        var filter = new TagHistoryFilter(SessionId, [i64Rule, u64Rule]);

        const long i64Base = 9_007_199_254_740_992L; // 2^53
        const ulong u64Base = 18_446_744_073_709_551_600UL;

        Assert.NotNull(filter.Evaluate(GoodSample("BigI64", T0, DecodedModbusValue.FromSignedInt(i64Base))));
        Assert.NotNull(filter.Evaluate(GoodSample("BigU64", T0, DecodedModbusValue.FromUnsignedInt(u64Base))));

        // +1 on INT64 exceeds double precision (both cast to same double), yet exact deadband 1.0 logs it!
        var i64Next = filter.Evaluate(GoodSample("BigI64", T0.AddSeconds(1), DecodedModbusValue.FromSignedInt(i64Base + 1)));
        Assert.NotNull(i64Next);
        Assert.Equal(i64Base + 1, i64Next.ValueInt);
        Assert.Null(i64Next.ValueDouble);

        // +1 on UINT64 < deadband 2.0 => suppressed; +2 >= deadband 2.0 => logged in value_numeric!
        Assert.Null(filter.Evaluate(GoodSample("BigU64", T0.AddSeconds(1), DecodedModbusValue.FromUnsignedInt(u64Base + 1))));
        var u64Next = filter.Evaluate(GoodSample("BigU64", T0.AddSeconds(2), DecodedModbusValue.FromUnsignedInt(u64Base + 2)));
        Assert.NotNull(u64Next);
        Assert.Equal((decimal)(u64Base + 2), u64Next.ValueNumeric);
        Assert.Null(u64Next.ValueInt);
        Assert.Null(u64Next.ValueDouble);
    }

    [Fact]
    public void OnChangeHandlesSubDecimalDeadbandWithoutThrowingOrUnderflowingToZero()
    {
        // 1e-29 underflows Convert.ToDecimal to 0m; guard falls back to double comparison.
        var rule = new TagHistoryRule(1, "Dec", true, TagDataType.Int32, HistoryMode.OnChange, 1e-29, null, null);
        var filter = new TagHistoryFilter(SessionId, [rule]);

        Assert.NotNull(filter.Evaluate(GoodSample("Dec", T0, DecodedModbusValue.FromDecimal(1.0m))));
        Assert.Null(filter.Evaluate(GoodSample("Dec", T0.AddSeconds(1), DecodedModbusValue.FromDecimal(1.0m))));
        Assert.NotNull(filter.Evaluate(GoodSample("Dec", T0.AddSeconds(2), DecodedModbusValue.FromDecimal(1.0000000000000000000000000001m))));
    }

    [Fact]
    public void OnChangeHandlesNanTransitionsAndIgnoresDeadbandForBoolHex16AndHex32()
    {
        var rules = new[]
        {
            new TagHistoryRule(1, "F32", true, TagDataType.Float32, HistoryMode.OnChange, 10.0, null, null),
            new TagHistoryRule(2, "F64", true, TagDataType.Float64, HistoryMode.OnChange, 10.0, null, null),
            new TagHistoryRule(3, "Flag", true, TagDataType.Bool, HistoryMode.OnChange, 999.0, null, null),
            new TagHistoryRule(4, "H16", true, TagDataType.Hex16, HistoryMode.OnChange, 999.0, null, null),
            new TagHistoryRule(5, "H32", true, TagDataType.Hex32, HistoryMode.OnChange, 999.0, null, null),
        };
        var filter = new TagHistoryFilter(SessionId, rules);

        // Initial NaN logged, repeat NaN suppressed, NaN -> finite logged, finite -> NaN logged.
        var nan1 = filter.Evaluate(GoodSample("F32", T0, DecodedModbusValue.FromFloat32(float.NaN)));
        Assert.NotNull(nan1);
        Assert.True(double.IsNaN(nan1.ValueDouble!.Value));
        Assert.Null(filter.Evaluate(GoodSample("F32", T0.AddSeconds(1), DecodedModbusValue.FromFloat32(float.NaN))));
        Assert.NotNull(filter.Evaluate(GoodSample("F32", T0.AddSeconds(2), DecodedModbusValue.FromFloat32(1.0f))));
        Assert.NotNull(filter.Evaluate(GoodSample("F32", T0.AddSeconds(3), DecodedModbusValue.FromFloat32(float.NaN))));

        Assert.NotNull(filter.Evaluate(GoodSample("F64", T0, DecodedModbusValue.FromFloat64(5.0))));
        Assert.NotNull(filter.Evaluate(GoodSample("F64", T0.AddSeconds(1), DecodedModbusValue.FromFloat64(double.NaN))));
        Assert.Null(filter.Evaluate(GoodSample("F64", T0.AddSeconds(2), DecodedModbusValue.FromFloat64(double.NaN))));
        Assert.NotNull(filter.Evaluate(GoodSample("F64", T0.AddSeconds(3), DecodedModbusValue.FromFloat64(5.0))));

        // BOOL, HEX16, HEX32 ignore deadband (999.0) and log any != change.
        Assert.NotNull(filter.Evaluate(GoodSample("Flag", T0, DecodedModbusValue.FromBool(false))));
        Assert.Null(filter.Evaluate(GoodSample("Flag", T0.AddSeconds(1), DecodedModbusValue.FromBool(false))));
        Assert.NotNull(filter.Evaluate(GoodSample("Flag", T0.AddSeconds(2), DecodedModbusValue.FromBool(true))));

        Assert.NotNull(filter.Evaluate(GoodSample("H16", T0, DecodedModbusValue.FromHex("0x0001", 1))));
        Assert.Null(filter.Evaluate(GoodSample("H16", T0.AddSeconds(1), DecodedModbusValue.FromHex("0x0001", 1))));
        Assert.NotNull(filter.Evaluate(GoodSample("H16", T0.AddSeconds(2), DecodedModbusValue.FromHex("0x0002", 2))));

        Assert.NotNull(filter.Evaluate(GoodSample("H32", T0, DecodedModbusValue.FromHex("0x0000000A", 10))));
        Assert.Null(filter.Evaluate(GoodSample("H32", T0.AddSeconds(1), DecodedModbusValue.FromHex("0x0000000A", 10))));
        Assert.NotNull(filter.Evaluate(GoodSample("H32", T0.AddSeconds(2), DecodedModbusValue.FromHex("0x0000000B", 11))));
    }

    [Fact]
    public void BadQualityClearsOnChangeBaselineAndEmitsTransitionOnlyNullValues()
    {
        var rule = new TagHistoryRule(1, "Volt", true, TagDataType.UInt16, HistoryMode.OnChange, 10.0, 60_000, null);
        var filter = new TagHistoryFilter(SessionId, [rule]);

        Assert.NotNull(filter.Evaluate(GoodSample("Volt", T0, DecodedModbusValue.FromUnsignedInt(230))));

        // Good -> Bad emits once with all 4 value columns null.
        var bad1 = filter.Evaluate(BadSample("Volt", T0.AddSeconds(1), SampleQuality.BadTimeout, "timed out"));
        Assert.NotNull(bad1);
        Assert.Equal(SampleQuality.BadTimeout, bad1.Quality);
        Assert.Equal("timed out", bad1.QualityDetail);
        Assert.Null(bad1.ValueDouble);
        Assert.Null(bad1.ValueInt);
        Assert.Null(bad1.ValueNumeric);
        Assert.Null(bad1.ValueBool);

        // Repeat identical Bad is suppressed.
        Assert.Null(filter.Evaluate(BadSample("Volt", T0.AddSeconds(2), SampleQuality.BadTimeout, "timed out")));

        // Different Bad reason emits transition.
        var bad2 = filter.Evaluate(BadSample("Volt", T0.AddSeconds(3), SampleQuality.BadModbusException, "0x02 Illegal Data Address"));
        Assert.NotNull(bad2);
        Assert.Equal(SampleQuality.BadModbusException, bad2.Quality);

        // Different detail on BadModbusException emits transition; identical detail suppresses.
        Assert.Null(filter.Evaluate(BadSample("Volt", T0.AddSeconds(4), SampleQuality.BadModbusException, "0x02 Illegal Data Address")));
        Assert.NotNull(filter.Evaluate(BadSample("Volt", T0.AddSeconds(5), SampleQuality.BadModbusException, "0x06 Server Device Busy")));

        // First Good after Bad logs immediately EVEN with identical value and elapsed < minSampleTimeMs!
        var recovered = filter.Evaluate(GoodSample("Volt", T0.AddSeconds(6), DecodedModbusValue.FromUnsignedInt(230)));
        Assert.NotNull(recovered);
        Assert.Equal(SampleQuality.Good, recovered.Quality);
        Assert.Equal(230L, recovered.ValueInt);
    }

    [Fact]
    public void TagSampleValueMapperCoversAllElevenDataTypesAndDecimalScaling()
    {
        Assert.Equal((null, null, null, true), TagSampleValueMapper.Map(TagDataType.Bool, SampleQuality.Good, DecodedModbusValue.FromBool(true)));
        Assert.Equal((null, -12L, null, null), TagSampleValueMapper.Map(TagDataType.Int16, SampleQuality.Good, DecodedModbusValue.FromSignedInt(-12)));
        Assert.Equal((null, 42L, null, null), TagSampleValueMapper.Map(TagDataType.UInt16, SampleQuality.Good, DecodedModbusValue.FromUnsignedInt(42)));
        Assert.Equal((null, -1000L, null, null), TagSampleValueMapper.Map(TagDataType.Int32, SampleQuality.Good, DecodedModbusValue.FromSignedInt(-1000)));
        Assert.Equal((null, 1000L, null, null), TagSampleValueMapper.Map(TagDataType.UInt32, SampleQuality.Good, DecodedModbusValue.FromUnsignedInt(1000)));
        Assert.Equal((null, long.MinValue, null, null), TagSampleValueMapper.Map(TagDataType.Int64, SampleQuality.Good, DecodedModbusValue.FromSignedInt(long.MinValue)));
        Assert.Equal((null, null, (decimal)ulong.MaxValue, null), TagSampleValueMapper.Map(TagDataType.UInt64, SampleQuality.Good, DecodedModbusValue.FromUnsignedInt(ulong.MaxValue)));
        Assert.Equal((null, null, 230.5m, null), TagSampleValueMapper.Map(TagDataType.UInt16, SampleQuality.Good, DecodedModbusValue.FromDecimal(230.5m)));
        Assert.Equal((null, null, -12.25m, null), TagSampleValueMapper.Map(TagDataType.Int32, SampleQuality.Good, DecodedModbusValue.FromDecimal(-12.25m)));
        Assert.Equal((1.5d, null, null, null), TagSampleValueMapper.Map(TagDataType.Float32, SampleQuality.Good, DecodedModbusValue.FromFloat32(1.5f)));
        Assert.Equal((2.25d, null, null, null), TagSampleValueMapper.Map(TagDataType.Float64, SampleQuality.Good, DecodedModbusValue.FromFloat64(2.25d)));
        Assert.Equal((null, 0x12ABL, null, null), TagSampleValueMapper.Map(TagDataType.Hex16, SampleQuality.Good, DecodedModbusValue.FromHex("0x12AB", 0x12AB)));
        Assert.Equal((null, 0xDEADBEEFL, null, null), TagSampleValueMapper.Map(TagDataType.Hex32, SampleQuality.Good, DecodedModbusValue.FromHex("0xDEADBEEF", 0xDEADBEEF)));
        Assert.Equal((null, null, null, null), TagSampleValueMapper.Map(TagDataType.UInt16, SampleQuality.BadTimeout, DecodedModbusValue.FromUnsignedInt(42)));
    }

    private static ReadSampleItem GoodSample(string tag, DateTimeOffset ts, DecodedModbusValue value) =>
        new(ts, SessionId.ToString("D"), "PLC_A", 1, tag, "HR:0", "UINT16", "0x0000", value, null, SampleQuality.Good, null);

    private static ReadSampleItem BadSample(string tag, DateTimeOffset ts, SampleQuality quality, string detail) =>
        new(ts, SessionId.ToString("D"), "PLC_A", 1, tag, "HR:0", "UINT16", null, null, null, quality, detail);
}
