using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core.Persistence;

/// <summary>
/// Per-Tag history logging configuration consumed by <see cref="TagHistoryFilter"/> (spec §4.6, §6.4).
/// </summary>
public sealed record TagHistoryRule(
    int TagId,
    string TagName,
    bool EnableTagHistory,
    TagDataType DataType,
    HistoryMode HistoryMode,
    double? HistoryDeadband,
    double? HistoryMinSampleTimeMs,
    double? HistoryMaxSampleTimeMs);

/// <summary>
/// Runtime <c>tag_samples</c> history filter enforcing Target Server <c>enable_tag_history</c>,
/// per-Tag <see cref="HistoryMode"/>, <c>OnChange</c> min/deadband/max semantics against
/// <c>lastLoggedValue</c>, <c>NaN</c> and <c>BOOL</c>/<c>HEX</c> rules, exact 64-bit integer
/// comparisons, and transition-only Bad-quality baseline resets (spec §4.6, §6.3–§6.4).
/// </summary>
public sealed class TagHistoryFilter
{
    private readonly Guid _sessionId;
    private readonly Dictionary<string, TagEntry> _entries;

    public TagHistoryFilter(Guid sessionId, IEnumerable<TagHistoryRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);

        _sessionId = sessionId;
        _entries = new Dictionary<string, TagEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in rules)
        {
            _entries[rule.TagName] = new TagEntry(rule);
        }
    }

    public static TagHistoryFilter FromCatalog(Guid sessionId, SessionTagCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        var rules = catalog.ByTagName.Values.Select(static binding =>
        {
            var def = binding.ResolvedTag.Definition;
            return new TagHistoryRule(
                binding.Record.TagId,
                binding.Record.TagName,
                binding.ResolvedTag.TargetServer.EnableTagHistory,
                def.DataType,
                def.HistoryMode,
                def.HistoryDeadband,
                def.HistoryMinSampleTimeMs,
                def.HistoryMaxSampleTimeMs);
        });

        return new TagHistoryFilter(sessionId, rules);
    }

    public IReadOnlyList<TagSampleRecord> Filter(IEnumerable<ReadSampleItem> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);

        var results = new List<TagSampleRecord>();
        foreach (var sample in samples)
        {
            if (Evaluate(sample) is { } record)
            {
                results.Add(record);
            }
        }

        return results;
    }

    public TagSampleRecord? Evaluate(ReadSampleItem sample)
    {
        ArgumentNullException.ThrowIfNull(sample);

        if (string.IsNullOrWhiteSpace(sample.Tag) || !_entries.TryGetValue(sample.Tag, out var entry))
        {
            return null;
        }

        var rule = entry.Rule;
        if (!rule.EnableTagHistory || rule.HistoryMode == HistoryMode.None)
        {
            return null;
        }

        var timestamp = sample.Timestamp.ToUniversalTime();

        if (sample.Quality != SampleQuality.Good)
        {
            var suppressBad = entry.HasPrevious
                && entry.LastQuality == sample.Quality
                && (sample.Quality != SampleQuality.BadModbusException
                    || string.Equals(entry.LastQualityDetail, sample.QualityDetail, StringComparison.Ordinal));

            entry.HasPrevious = true;
            entry.LastQuality = sample.Quality;
            entry.LastQualityDetail = sample.QualityDetail;
            entry.HasGoodBaseline = false;
            entry.LastLoggedValue = null;
            entry.LastLoggedTime = null;

            return suppressBad
                ? null
                : new TagSampleRecord(
                    timestamp,
                    _sessionId,
                    rule.TagId,
                    sample.Quality,
                    sample.QualityDetail,
                    ValueDouble: null,
                    ValueInt: null,
                    ValueNumeric: null,
                    ValueBool: null);
        }

        if (sample.Value is not { } currentValue)
        {
            return null;
        }

        if (rule.HistoryMode == HistoryMode.EveryPoll)
        {
            return CommitGood(entry, timestamp, currentValue);
        }

        // HistoryMode.OnChange
        if (!entry.HasGoodBaseline || entry.LastLoggedValue is not { } lastValue || entry.LastLoggedTime is not { } lastTime)
        {
            return CommitGood(entry, timestamp, currentValue);
        }

        var elapsedMs = (timestamp - lastTime).TotalMilliseconds;
        if (rule.HistoryMinSampleTimeMs is > 0 && elapsedMs < rule.HistoryMinSampleTimeMs.Value)
        {
            return null;
        }

        var changed = HasChanged(rule.DataType, lastValue, currentValue, rule.HistoryDeadband);
        if (changed)
        {
            return CommitGood(entry, timestamp, currentValue);
        }

        if (rule.HistoryMaxSampleTimeMs is { } maxMs && elapsedMs >= maxMs)
        {
            return CommitGood(entry, timestamp, currentValue);
        }

        return null;
    }

    private TagSampleRecord CommitGood(TagEntry entry, DateTimeOffset timestamp, DecodedModbusValue value)
    {
        entry.HasPrevious = true;
        entry.LastQuality = SampleQuality.Good;
        entry.LastQualityDetail = null;
        entry.HasGoodBaseline = true;
        entry.LastLoggedValue = value;
        entry.LastLoggedTime = timestamp;

        var (valDouble, valInt, valNumeric, valBool) = TagSampleValueMapper.Map(entry.Rule.DataType, SampleQuality.Good, value);
        return new TagSampleRecord(
            timestamp,
            _sessionId,
            entry.Rule.TagId,
            SampleQuality.Good,
            QualityDetail: null,
            valDouble,
            valInt,
            valNumeric,
            valBool);
    }

    private static bool HasChanged(
        TagDataType dataType,
        DecodedModbusValue previous,
        DecodedModbusValue current,
        double? deadband)
    {
        if (dataType is TagDataType.Bool or TagDataType.Hex16 or TagDataType.Hex32)
        {
            return !NonNumericEqual(previous, current);
        }

        if (previous.Kind != current.Kind)
        {
            return !CrossKindEqual(previous, current, deadband);
        }

        var hasDeadband = deadband is > 0;
        var threshold = deadband ?? 0.0;

        return current.Kind switch
        {
            DecodedValueKind.Float32 => FloatChanged(previous.AsFloat32(), current.AsFloat32(), hasDeadband, threshold),
            DecodedValueKind.Float64 => FloatChanged(previous.AsFloat64(), current.AsFloat64(), hasDeadband, threshold),
            DecodedValueKind.SignedInt => SignedChanged(previous.AsSignedInt(), current.AsSignedInt(), hasDeadband, threshold),
            DecodedValueKind.UnsignedInt => UnsignedChanged(previous.AsUnsignedInt(), current.AsUnsignedInt(), hasDeadband, threshold),
            DecodedValueKind.Decimal => DecimalChanged(previous.AsDecimal(), current.AsDecimal(), hasDeadband, threshold),
            _ => !NonNumericEqual(previous, current),
        };
    }

    private static bool NonNumericEqual(DecodedModbusValue a, DecodedModbusValue b)
    {
        if (a.Kind != b.Kind)
        {
            return false;
        }

        return a.Kind switch
        {
            DecodedValueKind.Bool => a.AsBool() == b.AsBool(),
            DecodedValueKind.Hex => string.Equals(a.AsHex(), b.AsHex(), StringComparison.Ordinal),
            _ => false,
        };
    }

    private static bool FloatChanged(double previous, double current, bool hasDeadband, double deadband)
    {
        if (double.IsNaN(previous) && double.IsNaN(current))
        {
            return false;
        }

        if (double.IsNaN(previous) || double.IsNaN(current))
        {
            return true;
        }

        if (previous == current)
        {
            return false;
        }

        if (!hasDeadband)
        {
            return true;
        }

        return Math.Abs(current - previous) >= deadband;
    }

    private static bool SignedChanged(long previous, long current, bool hasDeadband, double deadband)
    {
        if (previous == current)
        {
            return false;
        }

        if (!hasDeadband)
        {
            return true;
        }

        var diff = Int128.Abs((Int128)current - (Int128)previous);
        if (TryConvertDeadbandToDecimal(deadband, out var decimalDeadband))
        {
            return (decimal)diff >= decimalDeadband;
        }

        return (double)diff >= deadband;
    }

    private static bool UnsignedChanged(ulong previous, ulong current, bool hasDeadband, double deadband)
    {
        if (previous == current)
        {
            return false;
        }

        if (!hasDeadband)
        {
            return true;
        }

        var diff = current >= previous ? current - previous : previous - current;
        if (TryConvertDeadbandToDecimal(deadband, out var decimalDeadband))
        {
            return (decimal)diff >= decimalDeadband;
        }

        return (double)diff >= deadband;
    }

    private static bool DecimalChanged(decimal previous, decimal current, bool hasDeadband, double deadband)
    {
        if (previous == current)
        {
            return false;
        }

        if (!hasDeadband)
        {
            return true;
        }

        var diff = Math.Abs(current - previous);
        if (TryConvertDeadbandToDecimal(deadband, out var decimalDeadband))
        {
            return diff >= decimalDeadband;
        }

        return (double)diff >= deadband;
    }

    private static bool CrossKindEqual(DecodedModbusValue previous, DecodedModbusValue current, double? deadband)
    {
        var a = ToDouble(previous);
        var b = ToDouble(current);
        return !FloatChanged(a, b, deadband is > 0, deadband ?? 0.0);
    }

    private static double ToDouble(DecodedModbusValue value) => value.Kind switch
    {
        DecodedValueKind.SignedInt => value.AsSignedInt(),
        DecodedValueKind.UnsignedInt => value.AsUnsignedInt(),
        DecodedValueKind.Decimal => (double)value.AsDecimal(),
        DecodedValueKind.Float32 => value.AsFloat32(),
        DecodedValueKind.Float64 => value.AsFloat64(),
        _ => double.NaN,
    };

    private static bool TryConvertDeadbandToDecimal(double deadband, out decimal result)
    {
        if (double.IsFinite(deadband) && deadband <= (double)decimal.MaxValue && deadband >= (double)decimal.MinValue)
        {
            try
            {
                result = Convert.ToDecimal(deadband);
                // Prevent tiny positive doubles (e.g. 1e-30) from underflowing to 0m; fall back to double comparison.
                if (deadband > 0.0 && result == 0m)
                {
                    return false;
                }

                return true;
            }
            catch (OverflowException)
            {
            }
        }

        result = 0m;
        return false;
    }

    private sealed class TagEntry(TagHistoryRule rule)
    {
        public TagHistoryRule Rule { get; } = rule;
        public bool HasPrevious { get; set; }
        public SampleQuality LastQuality { get; set; }
        public string? LastQualityDetail { get; set; }
        public bool HasGoodBaseline { get; set; }
        public DecodedModbusValue? LastLoggedValue { get; set; }
        public DateTimeOffset? LastLoggedTime { get; set; }
    }
}
