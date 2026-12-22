using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Polling;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class PollSampleFilterTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void DefaultModeEmitsAllGoodAndTransitionOnlyBadMarkers()
    {
        var filter = new PollSampleFilter(onChangeOnly: false);

        Assert.True(filter.ShouldEmit(Good("temp", DecodedModbusValue.FromFloat32(25.0f))));
        Assert.True(filter.ShouldEmit(Good("temp", DecodedModbusValue.FromFloat32(25.0f))));
        Assert.True(filter.ShouldEmit(Bad("temp", SampleQuality.BadTimeout, "timeout 1")));
        Assert.False(filter.ShouldEmit(Bad("temp", SampleQuality.BadTimeout, "timeout 1")));
        Assert.True(filter.ShouldEmit(Bad("temp", SampleQuality.BadDisconnected, "reset")));
        Assert.False(filter.ShouldEmit(Bad("temp", SampleQuality.BadDisconnected, "reset")));
        Assert.True(filter.ShouldEmit(Good("temp", DecodedModbusValue.FromFloat32(25.0f))));
    }

    [Fact]
    public void OnChangeModeSuppressesUnchangedAndClearsBaselineOnBadQuality()
    {
        var filter = new PollSampleFilter(onChangeOnly: true);

        Assert.True(filter.ShouldEmit(Good("pressure", DecodedModbusValue.FromDecimal(10.5m))));
        Assert.False(filter.ShouldEmit(Good("pressure", DecodedModbusValue.FromDecimal(10.5m))));
        Assert.True(filter.ShouldEmit(Good("pressure", DecodedModbusValue.FromDecimal(11.0m))));
        Assert.False(filter.ShouldEmit(Good("pressure", DecodedModbusValue.FromDecimal(11.0m))));

        Assert.True(filter.ShouldEmit(Bad("pressure", SampleQuality.BadTimeout, "timed out")));
        Assert.False(filter.ShouldEmit(Bad("pressure", SampleQuality.BadTimeout, "timed out")));

        // Recovery to the exact same value as before the outage MUST emit immediately.
        Assert.True(filter.ShouldEmit(Good("pressure", DecodedModbusValue.FromDecimal(11.0m))));
        Assert.False(filter.ShouldEmit(Good("pressure", DecodedModbusValue.FromDecimal(11.0m))));
    }

    [Fact]
    public void OnChangeModeHandlesNanBoolAndHexTransitions()
    {
        var filter = new PollSampleFilter(onChangeOnly: true);

        Assert.True(filter.ShouldEmit(Good("f32", DecodedModbusValue.FromFloat32(float.NaN))));
        Assert.False(filter.ShouldEmit(Good("f32", DecodedModbusValue.FromFloat32(float.NaN))));
        Assert.True(filter.ShouldEmit(Good("f32", DecodedModbusValue.FromFloat32(1.5f))));
        Assert.True(filter.ShouldEmit(Good("f32", DecodedModbusValue.FromFloat32(float.NaN))));

        Assert.True(filter.ShouldEmit(Good("flag", DecodedModbusValue.FromBool(false))));
        Assert.False(filter.ShouldEmit(Good("flag", DecodedModbusValue.FromBool(false))));
        Assert.True(filter.ShouldEmit(Good("flag", DecodedModbusValue.FromBool(true))));

        Assert.True(filter.ShouldEmit(Good("word", DecodedModbusValue.FromHex("0x00FF", 0x00FF))));
        Assert.False(filter.ShouldEmit(Good("word", DecodedModbusValue.FromHex("0x00FF", 0x00FF))));
        Assert.True(filter.ShouldEmit(Good("word", DecodedModbusValue.FromHex("0x0100", 0x0100))));
    }

    [Fact]
    public void BadTimeoutDeduplicatesAcrossVaryingDetailWhileBadModbusExceptionTracksCodeChange()
    {
        var filter = new PollSampleFilter(onChangeOnly: false);

        Assert.True(filter.ShouldEmit(Bad("temp", SampleQuality.BadTimeout, "timed out after 200ms")));
        Assert.False(filter.ShouldEmit(Bad("temp", SampleQuality.BadTimeout, "timed out after 205ms")));
        Assert.True(filter.ShouldEmit(Bad("temp", SampleQuality.BadModbusException, "0x02 (IllegalDataAddress)")));
        Assert.False(filter.ShouldEmit(Bad("temp", SampleQuality.BadModbusException, "0x02 (IllegalDataAddress)")));
        Assert.True(filter.ShouldEmit(Bad("temp", SampleQuality.BadModbusException, "0x04 (ServerDeviceFailure)")));
    }

    [Fact]
    public void RawModeUsesAddressAsDistinctKeyWhenTagIsNull()
    {
        var filter = new PollSampleFilter(onChangeOnly: true);

        Assert.True(filter.ShouldEmit(Good(null, DecodedModbusValue.FromUnsignedInt(10), address: "HR:100")));
        Assert.True(filter.ShouldEmit(Good(null, DecodedModbusValue.FromUnsignedInt(10), address: "HR:101")));
        Assert.False(filter.ShouldEmit(Good(null, DecodedModbusValue.FromUnsignedInt(10), address: "HR:100")));
        Assert.True(filter.ShouldEmit(Good(null, DecodedModbusValue.FromUnsignedInt(11), address: "HR:101")));
    }

    private static ReadSampleItem Good(string? tag, DecodedModbusValue value, string address = "HR:0") =>
        new(BaseTime, null, "10.0.1.20:502", 1, tag, address, "UINT16", "0x0000", value, null, SampleQuality.Good, null);

    private static ReadSampleItem Bad(string? tag, SampleQuality quality, string detail, string address = "HR:0") =>
        new(BaseTime, null, "10.0.1.20:502", 1, tag, address, "UINT16", null, null, null, quality, detail);
}
