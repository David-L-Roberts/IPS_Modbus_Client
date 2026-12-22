using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Polling;
using Ips.Modbus.Protocol;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class TagCoalescerTests
{
    [Fact]
    public void CoalesceExcludesWoTagsAndPartitionsByModbusArea()
    {
        PollTagSpec[] tags =
        [
            MakeTag("coil_1", "COIL:0", TagAccess.Ro, TagDataType.Bool),
            MakeTag("di_1", "DI:0", TagAccess.Rw, TagDataType.Bool),
            MakeTag("hr_1", "HR:0", TagAccess.Ro, TagDataType.UInt16),
            MakeTag("ir_1", "IR:0", TagAccess.Rw, TagDataType.UInt16),
            MakeTag("hr_wo", "HR:1", TagAccess.Wo, TagDataType.UInt16),
            MakeTag("coil_wo", "COIL:1", TagAccess.Wo, TagDataType.Bool),
        ];

        var blocks = TagCoalescer.Coalesce(tags, new CoalescingOptions(MaxGap: 10));

        Assert.Equal(4, blocks.Count);
        Assert.Equal(ModbusArea.Coil, blocks[0].Area);
        Assert.Equal(["coil_1"], blocks[0].Tags.Select(static t => t.TagName));
        Assert.Equal(ModbusArea.DiscreteInput, blocks[1].Area);
        Assert.Equal(["di_1"], blocks[1].Tags.Select(static t => t.TagName));
        Assert.Equal(ModbusArea.HoldingRegister, blocks[2].Area);
        Assert.Equal(["hr_1"], blocks[2].Tags.Select(static t => t.TagName));
        Assert.Equal(ModbusArea.InputRegister, blocks[3].Area);
        Assert.Equal(["ir_1"], blocks[3].Tags.Select(static t => t.TagName));
    }

    [Fact]
    public void CoalesceIgnoresPollMultiplierAndUsesMinMultiplierPerBlock()
    {
        PollTagSpec[] tags =
        [
            MakeTag("slow_a", "HR:10", pollMultiplier: 5),
            MakeTag("fast_b", "HR:12", pollMultiplier: 2),
            MakeTag("slow_c", "HR:15", pollMultiplier: 10),
            MakeTag("separate", "HR:50", pollMultiplier: 3),
        ];

        var blocks = TagCoalescer.Coalesce(tags, new CoalescingOptions(MaxGap: 5));

        Assert.Equal(2, blocks.Count);
        Assert.Equal(10, blocks[0].StartOffset);
        Assert.Equal(6, blocks[0].Quantity);
        Assert.Equal(2, blocks[0].PollMultiplier);
        Assert.Equal(["slow_a", "fast_b", "slow_c"], blocks[0].Tags.Select(static t => t.TagName));

        Assert.Equal(50, blocks[1].StartOffset);
        Assert.Equal(1, blocks[1].Quantity);
        Assert.Equal(3, blocks[1].PollMultiplier);

        // Tick 0 polls all blocks; subsequent tick k polls where k % blockPollMultiplier == 0.
        Assert.True(blocks[0].ShouldPollOnTick(0));
        Assert.True(blocks[1].ShouldPollOnTick(0));
        Assert.False(blocks[0].ShouldPollOnTick(1));
        Assert.False(blocks[1].ShouldPollOnTick(1));
        Assert.True(blocks[0].ShouldPollOnTick(2));
        Assert.False(blocks[1].ShouldPollOnTick(2));
        Assert.False(blocks[0].ShouldPollOnTick(3));
        Assert.True(blocks[1].ShouldPollOnTick(3));
        Assert.True(blocks[0].ShouldPollOnTick(6));
        Assert.True(blocks[1].ShouldPollOnTick(6));
    }

    [Fact]
    public void CoalesceRespectsMaxGapBoundaryExactly()
    {
        PollTagSpec[] tags =
        [
            MakeTag("a", "HR:0", dataType: TagDataType.UInt16),  // [0, 1)
            MakeTag("b", "HR:5", dataType: TagDataType.UInt16),  // gap = 4 <= 4 -> merge
            MakeTag("c", "HR:11", dataType: TagDataType.UInt16), // gap = 5 > 4 -> split
        ];

        var blocks = TagCoalescer.Coalesce(tags, new CoalescingOptions(MaxGap: 4));

        Assert.Equal(2, blocks.Count);
        Assert.Equal(0, blocks[0].StartOffset);
        Assert.Equal(6, blocks[0].Quantity);
        Assert.Equal(11, blocks[1].StartOffset);
        Assert.Equal(1, blocks[1].Quantity);
    }

    [Fact]
    public void CoalesceRespectsMaxRegistersAndMaxCoilsPerRead()
    {
        PollTagSpec[] regTags =
        [
            MakeTag("r1", "HR:0", dataType: TagDataType.UInt16),
            MakeTag("r2", "HR:3", dataType: TagDataType.Float32), // [3, 5) -> span 5 <= 5 -> merge
            MakeTag("r3", "HR:5", dataType: TagDataType.UInt16),  // [5, 6) -> span 6 > 5 -> split
        ];

        var regBlocks = TagCoalescer.Coalesce(regTags, new CoalescingOptions(MaxGap: 10, MaxRegistersPerRead: 5));
        Assert.Equal(2, regBlocks.Count);
        Assert.Equal(0, regBlocks[0].StartOffset);
        Assert.Equal(5, regBlocks[0].Quantity);
        Assert.Equal(5, regBlocks[1].StartOffset);
        Assert.Equal(1, regBlocks[1].Quantity);

        PollTagSpec[] coilTags =
        [
            MakeTag("c1", "COIL:0", dataType: TagDataType.Bool),
            MakeTag("c2", "COIL:3", dataType: TagDataType.Bool), // span 4 <= 4 -> merge
            MakeTag("c3", "COIL:4", dataType: TagDataType.Bool), // span 5 > 4 -> split
        ];

        var coilBlocks = TagCoalescer.Coalesce(coilTags, new CoalescingOptions(MaxGap: 10, MaxCoilsPerRead: 4));
        Assert.Equal(2, coilBlocks.Count);
        Assert.Equal(0, coilBlocks[0].StartOffset);
        Assert.Equal(4, coilBlocks[0].Quantity);
        Assert.Equal(4, coilBlocks[1].StartOffset);
        Assert.Equal(1, coilBlocks[1].Quantity);
    }

    [Fact]
    public void CoalesceSortsByStartAscendingTieBreakLargerEndDescendingAndMergesOverlapsAndBits()
    {
        PollTagSpec[] tags =
        [
            MakeTag("short_at_10", "HR:10", dataType: TagDataType.UInt16),
            MakeTag("bit_1", "HR:10.1", dataType: TagDataType.Bool),
            MakeTag("wide_at_10", "HR:10", dataType: TagDataType.Float64), // [10, 14) must sort first
            MakeTag("overlap_at_12", "HR:12", dataType: TagDataType.Float32), // [12, 14) gap = 0
            MakeTag("bit_0", "HR:10.0", dataType: TagDataType.Bool),
        ];

        var blocks = TagCoalescer.Coalesce(tags, new CoalescingOptions(MaxGap: 0));

        Assert.Single(blocks);
        Assert.Equal(10, blocks[0].StartOffset);
        Assert.Equal(4, blocks[0].Quantity);
        Assert.Equal("wide_at_10", blocks[0].Tags[0].TagName);
        Assert.Equal("overlap_at_12", blocks[0].Tags[^1].TagName);
    }

    [Fact]
    public void SplitBlockOnIllegalDataAddressGroupsIdenticalSpansRevertsMultiplierAndPinsUnits()
    {
        PollTagSpec[] tags =
        [
            MakeTag("bit_0", "HR:10.0", dataType: TagDataType.Bool, pollMultiplier: 6),
            MakeTag("bit_1", "HR:10.1", dataType: TagDataType.Bool, pollMultiplier: 4),
            MakeTag("float_val", "HR:10", dataType: TagDataType.Float32, pollMultiplier: 2), // [10, 2) distinct from [10, 1)
            MakeTag("reg_15", "HR:15", dataType: TagDataType.UInt16, pollMultiplier: 1),
        ];

        var plan = new PollReadPlan(tags, new CoalescingOptions(MaxGap: 10));
        Assert.Single(plan.Blocks);
        var original = plan.Blocks[0];
        Assert.True(original.CanSplitOnIllegalDataAddress);
        Assert.Equal(1, original.PollMultiplier);

        var split = plan.SplitBlockOnIllegalDataAddress(original);

        Assert.Equal(3, split.Count);
        Assert.Equal(3, plan.Blocks.Count);

        // [10, 2) sorts before [10, 1) on tie-break by larger end address.
        Assert.Equal(10, split[0].StartOffset);
        Assert.Equal(2, split[0].Quantity);
        Assert.Equal(2, split[0].PollMultiplier);
        Assert.Equal(["float_val"], split[0].Tags.Select(static t => t.TagName));
        Assert.True(split[0].IsPinnedSingleSpan);
        Assert.False(split[0].CanSplitOnIllegalDataAddress);

        // Both bit tags on HR:10 share exact span [10, 1) -> grouped into one read with min(6, 4) = 4.
        Assert.Equal(10, split[1].StartOffset);
        Assert.Equal(1, split[1].Quantity);
        Assert.Equal(4, split[1].PollMultiplier);
        Assert.Equal(["bit_0", "bit_1"], split[1].Tags.Select(static t => t.TagName));
        Assert.True(split[1].IsPinnedSingleSpan);
        Assert.False(split[1].CanSplitOnIllegalDataAddress);

        Assert.Equal(15, split[2].StartOffset);
        Assert.Equal(1, split[2].Quantity);
        Assert.Equal(1, split[2].PollMultiplier);
        Assert.Equal(["reg_15"], split[2].Tags.Select(static t => t.TagName));
        Assert.True(split[2].IsPinnedSingleSpan);
        Assert.False(split[2].CanSplitOnIllegalDataAddress);

        // Tick 2 polls only [10, 2) and [15, 1), not [10, 1).
        var dueTick2 = plan.GetDueBlocks(2);
        Assert.Equal(2, dueTick2.Count);
        Assert.DoesNotContain(dueTick2, b => b.StartOffset == 10 && b.Quantity == 1);
    }

    [Fact]
    public void MultipleBitTagsOnSingleRegisterCannotSplitOnIllegalDataAddress()
    {
        PollTagSpec[] tags =
        [
            MakeTag("bit_0", "HR:10.0", dataType: TagDataType.Bool),
            MakeTag("bit_2", "HR:10.2", dataType: TagDataType.Bool),
        ];

        var plan = new PollReadPlan(tags, new CoalescingOptions(MaxGap: 10));
        Assert.Single(plan.Blocks);
        Assert.Equal(1, plan.Blocks[0].DistinctSpanCount);
        Assert.False(plan.Blocks[0].CanSplitOnIllegalDataAddress);
    }

    [Fact]
    public void CoalesceHandlesTopOfAddressSpaceWithoutOverflow()
    {
        PollTagSpec[] tags =
        [
            MakeTag("top_reg", "HR:65535", dataType: TagDataType.UInt16),
        ];

        var blocks = TagCoalescer.Coalesce(tags, new CoalescingOptions(MaxGap: 10));
        Assert.Single(blocks);
        Assert.Equal(65535, blocks[0].StartOffset);
        Assert.Equal(1, blocks[0].Quantity);
        Assert.Equal(65536, blocks[0].EndOffsetExclusive);
    }

    private static PollTagSpec MakeTag(
        string name,
        string address,
        TagAccess access = TagAccess.Ro,
        TagDataType dataType = TagDataType.UInt16,
        int pollMultiplier = 1) =>
        new(
            name,
            ModbusAddress.Parse(address),
            access,
            dataType,
            RegisterEndianness.Abcd,
            LinearScale.Identity,
            Units: null,
            pollMultiplier);
}
