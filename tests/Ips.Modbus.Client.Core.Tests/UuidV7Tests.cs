using Ips.Modbus.Client.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class UuidV7Tests
{
    // RFC 9562 Appendix A.6 timestamp: 2022-02-22T19:22:22.000Z => 0x017F22E279B0
    private static readonly DateTimeOffset Rfc9562Timestamp = new(2022, 2, 22, 19, 22, 22, TimeSpan.Zero);

    [Fact]
    public void NewGuidWithFakeTimeProviderEncodesRfc9562TimestampVersionAndVariant()
    {
        var timeProvider = new FakeTimeProvider(Rfc9562Timestamp);

        var id = UuidV7.NewGuid(timeProvider);
        var formatted = id.ToString("D");

        Assert.StartsWith("017f22e2-79b0-7", formatted, StringComparison.Ordinal);
        Assert.Equal('7', formatted[14]);
        Assert.True(formatted[19] is '8' or '9' or 'a' or 'b', $"Expected RFC 9562 variant nibble, got '{formatted[19]}'.");
        Assert.Equal(Rfc9562Timestamp, UuidV7.GetTimestamp(id));

        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out var written);
        Assert.Equal(16, written);
        Assert.Equal(0x01, bytes[0]);
        Assert.Equal(0x7F, bytes[1]);
        Assert.Equal(0x22, bytes[2]);
        Assert.Equal(0xE2, bytes[3]);
        Assert.Equal(0x79, bytes[4]);
        Assert.Equal(0xB0, bytes[5]);
        Assert.Equal(0x70, bytes[6] & 0xF0);
        Assert.Equal(0x80, bytes[8] & 0xC0);
    }

    [Fact]
    public void NewGuidWithExplicitRandomBytesProducesExactDeterministicUuid()
    {
        ReadOnlySpan<byte> random = [0x0C, 0xC3, 0x18, 0xC4, 0x0D, 0xC0, 0xC1, 0xC2, 0xC3, 0xC4];

        var id = UuidV7.NewGuid(Rfc9562Timestamp, random);

        // random[0]=0x0C -> version nibble 0x7 => 0x7C, random[1]=0xC3
        // random[2]=0x18 -> variant 0b10 => (0x18 & 0x3F) | 0x80 = 0x98, random[3]=0xC4
        Assert.Equal("017f22e2-79b0-7cc3-98c4-0dc0c1c2c3c4", id.ToString("D"));
        Assert.Equal("c1c2c3c4", UuidV7.ToShortId(id));
    }

    [Fact]
    public void AdvancingFakeTimeProviderProducesMonotonicallyOrderedStrings()
    {
        var timeProvider = new FakeTimeProvider(Rfc9562Timestamp);

        var first = UuidV7.NewGuid(timeProvider).ToString("D");
        timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        var second = UuidV7.NewGuid(timeProvider).ToString("D");
        timeProvider.Advance(TimeSpan.FromSeconds(5));
        var third = UuidV7.NewGuid(timeProvider).ToString("D");

        Assert.True(string.CompareOrdinal(first, second) < 0);
        Assert.True(string.CompareOrdinal(second, third) < 0);
    }

    [Fact]
    public void NewGuidRejectsPreEpochTimestamps()
    {
        var beforeEpoch = DateTimeOffset.UnixEpoch.AddMilliseconds(-1);
        var timeProvider = new FakeTimeProvider(beforeEpoch);

        Assert.Throws<ArgumentOutOfRangeException>(() => UuidV7.NewGuid(timeProvider));
    }
}
