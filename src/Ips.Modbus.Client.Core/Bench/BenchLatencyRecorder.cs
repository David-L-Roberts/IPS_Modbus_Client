using System.Numerics;

namespace Ips.Modbus.Client.Core.Bench;

/// <summary>
/// Thread-safe latency recorder storing exact samples up to <see cref="DefaultExactSampleLimit"/>
/// (default <c>250,000</c>) and automatically transitioning to a fixed-memory log-linear histogram
/// beyond that threshold with zero external dependencies (spec §7.6).
/// </summary>
public sealed class BenchLatencyRecorder
{
    public const int DefaultExactSampleLimit = 250_000;

    private readonly object _gate = new();
    private readonly int _exactSampleLimit;

    private List<double>? _exactSamples;
    private LogLinearLatencyHistogram? _histogram;
    private long _count;
    private double _min = double.PositiveInfinity;
    private double _max = double.NegativeInfinity;
    private double _sum;

    public BenchLatencyRecorder(int exactSampleLimit = DefaultExactSampleLimit)
    {
        if (exactSampleLimit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(exactSampleLimit), exactSampleLimit, "Exact sample limit must be >= 1.");
        }

        _exactSampleLimit = exactSampleLimit;
        _exactSamples = [];
    }

    public void Record(double latencyMs)
    {
        if (!double.IsFinite(latencyMs))
        {
            throw new ArgumentOutOfRangeException(nameof(latencyMs), latencyMs, "Latency must be finite.");
        }

        if (latencyMs < 0.0)
        {
            latencyMs = 0.0;
        }

        lock (_gate)
        {
            _count++;
            if (latencyMs < _min)
            {
                _min = latencyMs;
            }

            if (latencyMs > _max)
            {
                _max = latencyMs;
            }

            _sum += latencyMs;

            if (_exactSamples is not null)
            {
                if (_exactSamples.Count < _exactSampleLimit)
                {
                    _exactSamples.Add(latencyMs);
                    return;
                }

                var histogram = new LogLinearLatencyHistogram();
                foreach (var sample in _exactSamples)
                {
                    histogram.Record(sample);
                }

                _exactSamples = null;
                _histogram = histogram;
            }

            _histogram!.Record(latencyMs);
        }
    }

    public BenchLatencyStats? CreateSnapshot()
    {
        lock (_gate)
        {
            if (_count == 0)
            {
                return null;
            }

            var avg = _sum / _count;

            if (_exactSamples is not null)
            {
                var sorted = _exactSamples.ToArray();
                Array.Sort(sorted);

                var p50 = SelectNearestRank(sorted, 0.50);
                var p95 = SelectNearestRank(sorted, 0.95);
                var p99 = SelectNearestRank(sorted, 0.99);

                return new BenchLatencyStats(_min, avg, p50, p95, p99, _max, _count, IsExact: true);
            }

            var (hp50, hp95, hp99) = _histogram!.ComputePercentiles(_count, _min, _max);
            return new BenchLatencyStats(_min, avg, hp50, hp95, hp99, _max, _count, IsExact: false);
        }
    }

    private static double SelectNearestRank(double[] sorted, double percentile)
    {
        var rank = Math.Clamp((int)Math.Ceiling(percentile * sorted.Length), 1, sorted.Length);
        return sorted[rank - 1];
    }

    /// <summary>
    /// Fixed-memory (~51 KB) log-linear histogram with microsecond precision:
    /// 512 linear 1-µs bins (0..511 µs), 23 power-of-2 groups × 256 sub-buckets (512 µs..2³²−1 µs,
    /// ≤0.2% worst-case relative error), and 1 overflow bin (6,401 <see cref="long"/> bins total).
    /// </summary>
    private sealed class LogLinearLatencyHistogram
    {
        private const int LinearBins = 512;
        private const int LogGroups = 23;
        private const int SubBuckets = 256;
        private const int OverflowBin = LinearBins + (LogGroups * SubBuckets);
        private const int TotalBins = OverflowBin + 1;
        private const long MaxRepresentableUs = (1L << 32) - 1;
        private const double MaxRepresentableMs = MaxRepresentableUs / 1000.0;

        private readonly long[] _bins = new long[TotalBins];

        public void Record(double latencyMs)
        {
            var index = GetBinIndex(latencyMs);
            _bins[index]++;
        }

        public (double P50, double P95, double P99) ComputePercentiles(long totalCount, double minMs, double maxMs)
        {
            var rank50 = Math.Clamp((long)Math.Ceiling(0.50 * totalCount), 1, totalCount);
            var rank95 = Math.Clamp((long)Math.Ceiling(0.95 * totalCount), 1, totalCount);
            var rank99 = Math.Clamp((long)Math.Ceiling(0.99 * totalCount), 1, totalCount);

            var p50 = double.NaN;
            var p95 = double.NaN;
            var p99 = double.NaN;
            long cumulative = 0;

            for (var i = 0; i < _bins.Length; i++)
            {
                var binCount = _bins[i];
                if (binCount == 0)
                {
                    continue;
                }

                cumulative += binCount;
                if (double.IsNaN(p50) && cumulative >= rank50)
                {
                    p50 = Math.Clamp(GetRepresentativeMs(i, maxMs), minMs, maxMs);
                }

                if (double.IsNaN(p95) && cumulative >= rank95)
                {
                    p95 = Math.Clamp(GetRepresentativeMs(i, maxMs), minMs, maxMs);
                }

                if (double.IsNaN(p99) && cumulative >= rank99)
                {
                    p99 = Math.Clamp(GetRepresentativeMs(i, maxMs), minMs, maxMs);
                    break;
                }
            }

            p50 = double.IsNaN(p50) ? maxMs : p50;
            p95 = double.IsNaN(p95) ? maxMs : Math.Max(p95, p50);
            p99 = double.IsNaN(p99) ? maxMs : Math.Max(p99, p95);
            return (p50, p95, p99);
        }

        private static int GetBinIndex(double latencyMs)
        {
            if (latencyMs <= 0.0)
            {
                return 0;
            }

            if (latencyMs > MaxRepresentableMs)
            {
                return OverflowBin;
            }

            var us = (long)Math.Round(latencyMs * 1000.0, MidpointRounding.AwayFromZero);
            if (us < LinearBins)
            {
                return (int)us;
            }

            if (us > MaxRepresentableUs)
            {
                return OverflowBin;
            }

            var exp = 63 - BitOperations.LeadingZeroCount((ulong)us);
            var group = exp - 9;
            var shift = exp - 8;
            var sub = (int)((us >> shift) & 0xFF);
            return LinearBins + (group * SubBuckets) + sub;
        }

        private static double GetRepresentativeMs(int binIndex, double maxMs)
        {
            if (binIndex < LinearBins)
            {
                return binIndex / 1000.0;
            }

            if (binIndex == OverflowBin)
            {
                return maxMs;
            }

            var offset = binIndex - LinearBins;
            var group = offset / SubBuckets;
            var sub = offset % SubBuckets;
            var exp = group + 9;
            var shift = exp - 8;
            var low = (1L << exp) | ((long)sub << shift);
            var high = low + (1L << shift) - 1;
            return (low + high) / 2.0 / 1000.0;
        }
    }
}
