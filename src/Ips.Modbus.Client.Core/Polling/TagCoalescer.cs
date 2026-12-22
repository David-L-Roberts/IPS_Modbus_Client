using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core.Polling;

/// <summary>
/// Area-based greedy Tag coalescer ignoring <c>PollMultiplier</c> during merge and scheduling each
/// block at <c>min(PollMultiplier)</c> across its member Tags (spec §5.2).
/// </summary>
public static class TagCoalescer
{
    private static readonly ModbusArea[] AreaOrder =
    [
        ModbusArea.Coil,
        ModbusArea.DiscreteInput,
        ModbusArea.HoldingRegister,
        ModbusArea.InputRegister,
    ];

    public static IReadOnlyList<PollReadBlock> Coalesce(
        IEnumerable<PollTagSpec> tags,
        CoalescingOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(tags);
        var effectiveOptions = options ?? new CoalescingOptions();

        if (effectiveOptions.MaxGap < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), effectiveOptions.MaxGap, "coalesce_max_gap must be >= 0.");
        }

        if (effectiveOptions.MaxRegistersPerRead is < 1 or > ModbusPduCodec.MaxRegisterQuantity)
        {
            throw new ArgumentOutOfRangeException(nameof(options), effectiveOptions.MaxRegistersPerRead, $"max_registers_per_read must be between 1 and {ModbusPduCodec.MaxRegisterQuantity}.");
        }

        if (effectiveOptions.MaxCoilsPerRead is < 1 or > ModbusPduCodec.MaxBitQuantity)
        {
            throw new ArgumentOutOfRangeException(nameof(options), effectiveOptions.MaxCoilsPerRead, $"max_coils_per_read must be between 1 and {ModbusPduCodec.MaxBitQuantity}.");
        }

        var readableByArea = tags
            .Where(static t => t.IsReadable)
            .GroupBy(static t => t.Address.Area)
            .ToDictionary(static g => g.Key, static g => g.ToList());

        var blocks = new List<PollReadBlock>();
        var blockIndex = 1;

        foreach (var area in AreaOrder)
        {
            if (!readableByArea.TryGetValue(area, out var areaTags) || areaTags.Count == 0)
            {
                continue;
            }

            var maxSpan = area is ModbusArea.Coil or ModbusArea.DiscreteInput
                ? effectiveOptions.MaxCoilsPerRead
                : effectiveOptions.MaxRegistersPerRead;

            // Sort by start address ascending, tie-break by larger end address descending (spec §5.2).
            areaTags.Sort(static (a, b) =>
            {
                var startComparison = a.Address.Offset.CompareTo(b.Address.Offset);
                if (startComparison != 0)
                {
                    return startComparison;
                }

                return b.EndOffsetExclusive.CompareTo(a.EndOffsetExclusive);
            });

            var currentStart = areaTags[0].Address.Offset;
            var currentEndExclusive = areaTags[0].EndOffsetExclusive;
            var currentTags = new List<PollTagSpec> { areaTags[0] };

            for (var i = 1; i < areaTags.Count; i++)
            {
                var next = areaTags[i];
                var gap = Math.Max(0, next.Address.Offset - currentEndExclusive);
                var mergedEndExclusive = Math.Max(currentEndExclusive, next.EndOffsetExclusive);
                var mergedSpan = mergedEndExclusive - currentStart;

                if (gap <= effectiveOptions.MaxGap && mergedSpan <= maxSpan)
                {
                    currentEndExclusive = mergedEndExclusive;
                    currentTags.Add(next);
                }
                else
                {
                    blocks.Add(BuildBlock($"block-{blockIndex++}", area, currentStart, currentEndExclusive, currentTags));
                    currentStart = next.Address.Offset;
                    currentEndExclusive = next.EndOffsetExclusive;
                    currentTags = [next];
                }
            }

            blocks.Add(BuildBlock($"block-{blockIndex++}", area, currentStart, currentEndExclusive, currentTags));
        }

        return blocks;
    }

    private static PollReadBlock BuildBlock(
        string blockId,
        ModbusArea area,
        ushort startOffset,
        int endOffsetExclusive,
        List<PollTagSpec> tags)
    {
        var quantity = (ushort)(endOffsetExclusive - startOffset);
        var minMultiplier = tags.Min(static t => Math.Max(1, t.PollMultiplier));
        return new PollReadBlock(blockId, area, startOffset, quantity, minMultiplier, [.. tags], IsPinnedSingleSpan: false);
    }
}
