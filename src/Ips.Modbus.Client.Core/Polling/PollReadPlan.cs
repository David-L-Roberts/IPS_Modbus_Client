namespace Ips.Modbus.Client.Core.Polling;

/// <summary>
/// Mutable Target Server read plan supporting tick-based <c>PollMultiplier</c> selection and
/// permanent adaptive single-span splitting on Modbus Exception <c>0x02</c> (spec §5.2–§5.3).
/// </summary>
public sealed class PollReadPlan
{
    private readonly List<PollReadBlock> _blocks;
    private readonly List<PollTagSpec> _allMonitoredTags;

    public PollReadPlan(IEnumerable<PollTagSpec> tags, CoalescingOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(tags);
        var tagList = tags.Where(static t => t.IsReadable).ToList();
        _allMonitoredTags = tagList;
        _blocks = [.. TagCoalescer.Coalesce(tagList, options)];
    }

    public IReadOnlyList<PollReadBlock> Blocks => _blocks;

    public IReadOnlyList<PollTagSpec> AllMonitoredTags => _allMonitoredTags;

    public IReadOnlyList<PollReadBlock> GetDueBlocks(long tickIndex) =>
        _blocks.Where(b => b.ShouldPollOnTick(tickIndex)).ToList();

    /// <summary>
    /// Permanently replaces a multi-span coalesced block with pinned single-span read units,
    /// grouping Tags sharing the exact same <c>(StartOffset, SpanWidth)</c> and reverting each unit's
    /// effective multiplier to <c>min(PollMultiplier)</c> across its member Tags (spec §5.3).
    /// </summary>
    public IReadOnlyList<PollReadBlock> SplitBlockOnIllegalDataAddress(PollReadBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);

        var index = _blocks.FindIndex(b => string.Equals(b.BlockId, block.BlockId, StringComparison.Ordinal));
        if (index < 0)
        {
            return [];
        }

        var existing = _blocks[index];
        if (!existing.CanSplitOnIllegalDataAddress)
        {
            return [];
        }

        var groups = existing.Tags
            .GroupBy(static t => (t.Address.Offset, t.SpanWidth))
            .OrderBy(static g => g.Key.Offset)
            .ThenByDescending(static g => g.Key.Offset + g.Key.SpanWidth)
            .ToList();

        var splitBlocks = new List<PollReadBlock>(groups.Count);
        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            var groupTags = group.ToList();
            var minMultiplier = groupTags.Min(static t => Math.Max(1, t.PollMultiplier));
            splitBlocks.Add(new PollReadBlock(
                $"{existing.BlockId}.s{i + 1}",
                existing.Area,
                group.Key.Offset,
                group.Key.SpanWidth,
                minMultiplier,
                groupTags,
                IsPinnedSingleSpan: true));
        }

        _blocks.RemoveAt(index);
        _blocks.InsertRange(index, splitBlocks);
        return splitBlocks;
    }
}
