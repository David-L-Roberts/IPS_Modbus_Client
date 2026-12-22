namespace Ips.Modbus.Client.Core.Polling;

/// <summary>
/// Filters emitted poll samples for transition-only Bad quality markers (always active) and optional
/// <c>--on-change</c> suppression with <c>NaN</c>-safe float comparison and Bad-quality baseline resets
/// (spec §5.4, §6.4, §7.2).
/// </summary>
public sealed class PollSampleFilter
{
    private readonly bool _onChangeOnly;
    private readonly Dictionary<string, SampleState> _states = new(StringComparer.OrdinalIgnoreCase);

    public PollSampleFilter(bool onChangeOnly)
    {
        _onChangeOnly = onChangeOnly;
    }

    public IReadOnlyList<ReadSampleItem> Filter(IEnumerable<ReadSampleItem> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);

        var emitted = new List<ReadSampleItem>();
        foreach (var sample in samples)
        {
            if (ShouldEmit(sample))
            {
                emitted.Add(sample);
            }
        }

        return emitted;
    }

    public bool ShouldEmit(ReadSampleItem sample)
    {
        ArgumentNullException.ThrowIfNull(sample);

        var key = sample.Tag ?? sample.Address;
        var hasPrevious = _states.TryGetValue(key, out var previous);

        if (sample.Quality != SampleQuality.Good)
        {
            var nextBadState = new SampleState(
                sample.Quality,
                sample.QualityDetail,
                HasGoodBaseline: false,
                LastGoodValue: null);
            _states[key] = nextBadState;

            if (hasPrevious && IsSameBadReason(previous, sample))
            {
                return false;
            }

            return true;
        }

        // Good quality sample.
        if (!_onChangeOnly)
        {
            _states[key] = new SampleState(SampleQuality.Good, QualityDetail: null, HasGoodBaseline: true, sample.Value);
            return true;
        }

        var shouldEmit = !hasPrevious
            || !previous.HasGoodBaseline
            || !ValuesEqual(previous.LastGoodValue, sample.Value);

        _states[key] = new SampleState(SampleQuality.Good, QualityDetail: null, HasGoodBaseline: true, sample.Value);
        return shouldEmit;
    }

    private static bool IsSameBadReason(SampleState previous, ReadSampleItem current)
    {
        if (previous.Quality != current.Quality)
        {
            return false;
        }

        return current.Quality != SampleQuality.BadModbusException
            || string.Equals(previous.QualityDetail, current.QualityDetail, StringComparison.Ordinal);
    }

    private static bool ValuesEqual(DecodedModbusValue? previous, DecodedModbusValue? current)
    {
        if (previous is null && current is null)
        {
            return true;
        }

        if (previous is null || current is null)
        {
            return false;
        }

        var a = previous.Value;
        var b = current.Value;
        if (a.Kind != b.Kind)
        {
            return false;
        }

        return a.Kind switch
        {
            DecodedValueKind.Bool => a.AsBool() == b.AsBool(),
            DecodedValueKind.SignedInt => a.AsSignedInt() == b.AsSignedInt(),
            DecodedValueKind.UnsignedInt => a.AsUnsignedInt() == b.AsUnsignedInt(),
            DecodedValueKind.Decimal => a.AsDecimal() == b.AsDecimal(),
            DecodedValueKind.Float32 => FloatsEqual(a.AsFloat32(), b.AsFloat32()),
            DecodedValueKind.Float64 => DoublesEqual(a.AsFloat64(), b.AsFloat64()),
            DecodedValueKind.Hex => string.Equals(a.AsHex(), b.AsHex(), StringComparison.Ordinal),
            _ => false,
        };
    }

    private static bool FloatsEqual(float a, float b) =>
        float.IsNaN(a) && float.IsNaN(b) || a == b;

    private static bool DoublesEqual(double a, double b) =>
        double.IsNaN(a) && double.IsNaN(b) || a == b;

    private readonly record struct SampleState(
        SampleQuality Quality,
        string? QualityDetail,
        bool HasGoodBaseline,
        DecodedModbusValue? LastGoodValue);
}
