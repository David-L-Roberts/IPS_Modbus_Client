using Ips.Modbus.Client.Core.Bench;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class BenchLatencyRecorderTests
{
    [Fact]
    public void CreateSnapshotReturnsNullWhenEmpty()
    {
        var recorder = new BenchLatencyRecorder();

        Assert.Null(recorder.CreateSnapshot());
    }

    [Fact]
    public void SingleSampleProducesExactStatsForAllPercentiles()
    {
        var recorder = new BenchLatencyRecorder();
        recorder.Record(12.34);

        var stats = recorder.CreateSnapshot();

        Assert.NotNull(stats);
        Assert.True(stats.IsExact);
        Assert.Equal(1, stats.SampleCount);
        Assert.Equal(12.34, stats.MinMs, precision: 6);
        Assert.Equal(12.34, stats.AvgMs, precision: 6);
        Assert.Equal(12.34, stats.P50Ms, precision: 6);
        Assert.Equal(12.34, stats.P95Ms, precision: 6);
        Assert.Equal(12.34, stats.P99Ms, precision: 6);
        Assert.Equal(12.34, stats.MaxMs, precision: 6);
    }

    [Fact]
    public void ExactModeComputesNearestRankPercentilesOnKnownDistribution()
    {
        var recorder = new BenchLatencyRecorder();
        for (var i = 100; i >= 1; i--)
        {
            recorder.Record(i);
        }

        var stats = recorder.CreateSnapshot();

        Assert.NotNull(stats);
        Assert.True(stats.IsExact);
        Assert.Equal(100, stats.SampleCount);
        Assert.Equal(1.0, stats.MinMs, precision: 6);
        Assert.Equal(50.5, stats.AvgMs, precision: 6);
        Assert.Equal(50.0, stats.P50Ms, precision: 6);
        Assert.Equal(95.0, stats.P95Ms, precision: 6);
        Assert.Equal(99.0, stats.P99Ms, precision: 6);
        Assert.Equal(100.0, stats.MaxMs, precision: 6);
    }

    [Fact]
    public void ExactModeHandlesNegativeValuesByClampingToZero()
    {
        var recorder = new BenchLatencyRecorder();
        recorder.Record(-5.0);
        recorder.Record(10.0);

        var stats = recorder.CreateSnapshot();

        Assert.NotNull(stats);
        Assert.Equal(0.0, stats.MinMs, precision: 6);
        Assert.Equal(5.0, stats.AvgMs, precision: 6);
        Assert.Equal(10.0, stats.MaxMs, precision: 6);
    }

    [Fact]
    public void TransitionsFromExactToHistogramWhenCrossingConfiguredLimit()
    {
        var recorder = new BenchLatencyRecorder(exactSampleLimit: 100);
        for (var i = 1; i <= 100; i++)
        {
            recorder.Record(i);
        }

        var exactSnapshot = recorder.CreateSnapshot();
        Assert.NotNull(exactSnapshot);
        Assert.True(exactSnapshot.IsExact);
        Assert.Equal(100, exactSnapshot.SampleCount);

        recorder.Record(101);

        var histogramSnapshot = recorder.CreateSnapshot();
        Assert.NotNull(histogramSnapshot);
        Assert.False(histogramSnapshot.IsExact);
        Assert.Equal(101, histogramSnapshot.SampleCount);
        Assert.Equal(1.0, histogramSnapshot.MinMs, precision: 6);
        Assert.Equal(51.0, histogramSnapshot.AvgMs, precision: 6);
        Assert.Equal(101.0, histogramSnapshot.MaxMs, precision: 6);
        AssertRelativeErrorUnderOnePercent(51.0, histogramSnapshot.P50Ms);
        AssertRelativeErrorUnderOnePercent(96.0, histogramSnapshot.P95Ms);
        AssertRelativeErrorUnderOnePercent(100.0, histogramSnapshot.P99Ms);
        AssertMonotonic(histogramSnapshot);
    }

    [Fact]
    public void HistogramPreservesUnderOnePercentRelativeErrorAcrossSubMsMsAndMultiSecondValues()
    {
        var recorder = new BenchLatencyRecorder(exactSampleLimit: 10);

        // 0.1 ms..0.5 ms (sub-ms), 1 ms..100 ms (ms), 1000 ms..5000 ms (multi-second)
        var samples = new List<double>();
        for (var i = 1; i <= 100; i++)
        {
            samples.Add(i * 0.005); // 0.005..0.5 ms
        }

        for (var i = 1; i <= 700; i++)
        {
            samples.Add(i * 0.25); // 0.25..175 ms
        }

        for (var i = 1; i <= 200; i++)
        {
            samples.Add(1000.0 + (i * 20.0)); // 1020..5000 ms
        }

        foreach (var sample in samples)
        {
            recorder.Record(sample);
        }

        samples.Sort();
        var expectedP50 = samples[(int)Math.Ceiling(0.50 * samples.Count) - 1];
        var expectedP95 = samples[(int)Math.Ceiling(0.95 * samples.Count) - 1];
        var expectedP99 = samples[(int)Math.Ceiling(0.99 * samples.Count) - 1];
        var expectedAvg = samples.Average();

        var stats = recorder.CreateSnapshot();
        Assert.NotNull(stats);
        Assert.False(stats.IsExact);
        Assert.Equal(samples.Count, stats.SampleCount);
        Assert.Equal(samples[0], stats.MinMs, precision: 6);
        Assert.Equal(expectedAvg, stats.AvgMs, precision: 6);
        Assert.Equal(samples[^1], stats.MaxMs, precision: 6);
        AssertRelativeErrorUnderOnePercent(expectedP50, stats.P50Ms);
        AssertRelativeErrorUnderOnePercent(expectedP95, stats.P95Ms);
        AssertRelativeErrorUnderOnePercent(expectedP99, stats.P99Ms);
        AssertMonotonic(stats);
    }

    [Fact]
    public void HistogramHandlesVeryLargeValuesViaOverflowBin()
    {
        var recorder = new BenchLatencyRecorder(exactSampleLimit: 2);
        recorder.Record(1.0);
        recorder.Record(2.0);
        recorder.Record(5_000_000.0); // > 2^32 microseconds

        var stats = recorder.CreateSnapshot();
        Assert.NotNull(stats);
        Assert.False(stats.IsExact);
        Assert.Equal(3, stats.SampleCount);
        Assert.Equal(1.0, stats.MinMs, precision: 6);
        Assert.Equal(5_000_000.0, stats.MaxMs, precision: 6);
        Assert.Equal(5_000_000.0, stats.P99Ms, precision: 6);
        AssertMonotonic(stats);
    }

    [Fact]
    public void DefaultLimitIs250000AndTransitionsAt250001()
    {
        Assert.Equal(250_000, BenchLatencyRecorder.DefaultExactSampleLimit);

        var recorder = new BenchLatencyRecorder();
        for (var i = 1; i <= 250_000; i++)
        {
            recorder.Record((i % 100) + 1);
        }

        var atLimit = recorder.CreateSnapshot();
        Assert.NotNull(atLimit);
        Assert.True(atLimit.IsExact);
        Assert.Equal(250_000, atLimit.SampleCount);
        Assert.Equal(50.0, atLimit.P50Ms, precision: 6);
        Assert.Equal(95.0, atLimit.P95Ms, precision: 6);
        Assert.Equal(99.0, atLimit.P99Ms, precision: 6);

        recorder.Record(100.0);

        var pastLimit = recorder.CreateSnapshot();
        Assert.NotNull(pastLimit);
        Assert.False(pastLimit.IsExact);
        Assert.Equal(250_001, pastLimit.SampleCount);
        AssertRelativeErrorUnderOnePercent(51.0, pastLimit.P50Ms);
        AssertRelativeErrorUnderOnePercent(96.0, pastLimit.P95Ms);
        AssertRelativeErrorUnderOnePercent(100.0, pastLimit.P99Ms);
        AssertMonotonic(pastLimit);
    }

    [Fact]
    public void ConstructorRejectsNonPositiveLimit()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BenchLatencyRecorder(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BenchLatencyRecorder(-10));
    }

    private static void AssertRelativeErrorUnderOnePercent(double expected, double actual)
    {
        var relativeError = Math.Abs(actual - expected) / Math.Max(expected, 1e-9);
        Assert.True(
            relativeError < 0.01,
            $"Expected {actual:F4} ms to be within 1% of {expected:F4} ms (relative error {relativeError:P4}).");
    }

    private static void AssertMonotonic(BenchLatencyStats stats)
    {
        Assert.True(stats.MinMs <= stats.P50Ms, $"min {stats.MinMs} > p50 {stats.P50Ms}");
        Assert.True(stats.P50Ms <= stats.P95Ms, $"p50 {stats.P50Ms} > p95 {stats.P95Ms}");
        Assert.True(stats.P95Ms <= stats.P99Ms, $"p95 {stats.P95Ms} > p99 {stats.P99Ms}");
        Assert.True(stats.P99Ms <= stats.MaxMs, $"p99 {stats.P99Ms} > max {stats.MaxMs}");
    }
}
