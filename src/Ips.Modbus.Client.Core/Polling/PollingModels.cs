using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core.Polling;

/// <summary>
/// Readable or write-only Tag specification consumed by <see cref="TagCoalescer"/> and <see cref="TargetPoller"/>.
/// </summary>
public sealed record PollTagSpec(
    string? TagName,
    ModbusAddress Address,
    TagAccess Access,
    TagDataType DataType,
    RegisterEndianness Endianness,
    LinearScale Scale,
    string? Units,
    int PollMultiplier)
{
    public bool IsReadable => Access != TagAccess.Wo;

    public bool IsBitArea => Address.Area is ModbusArea.Coil or ModbusArea.DiscreteInput;

    public bool IsBitIndexed => Address.BitIndex is not null;

    public ushort ElementWidth => IsBitArea ? (ushort)1 : RegisterWireCodec.GetRegisterWidth(DataType);

    public ushort SpanWidth => IsBitArea || IsBitIndexed ? (ushort)1 : RegisterWireCodec.GetRegisterWidth(DataType);

    public int EndOffsetExclusive => Address.Offset + SpanWidth;

    public string DisplayName => TagName ?? Address.ToString();

    public static PollTagSpec FromTagDefinition(TagDefinition tag, string? effectiveTagName = null)
    {
        ArgumentNullException.ThrowIfNull(tag);
        return new PollTagSpec(
            effectiveTagName ?? tag.BaseTagName,
            tag.Address,
            tag.Access,
            tag.DataType,
            tag.Endianness,
            tag.Scale,
            tag.Units,
            tag.PollMultiplier);
    }
}

/// <summary>
/// Coalescing boundaries for <see cref="TagCoalescer"/> (spec §5.2).
/// </summary>
public sealed record CoalescingOptions(
    int MaxGap = TargetServerDefaults.CoalesceMaxGap,
    int MaxRegistersPerRead = TargetServerDefaults.MaxRegistersPerRead,
    int MaxCoilsPerRead = TargetServerDefaults.MaxCoilsPerRead);

/// <summary>
/// Single contiguous wire read block produced by <see cref="TagCoalescer"/> or adaptive <c>0x02</c> fallback.
/// </summary>
public sealed record PollReadBlock(
    string BlockId,
    ModbusArea Area,
    ushort StartOffset,
    ushort Quantity,
    int PollMultiplier,
    IReadOnlyList<PollTagSpec> Tags,
    bool IsPinnedSingleSpan = false)
{
    public int EndOffsetExclusive => StartOffset + Quantity;

    public ModbusFunctionCode ReadFunctionCode => new ModbusAddress(Area, StartOffset).ReadFunctionCode;

    public int DistinctSpanCount => Tags.Select(static t => (t.Address.Offset, t.SpanWidth)).Distinct().Count();

    public bool CanSplitOnIllegalDataAddress => !IsPinnedSingleSpan && DistinctSpanCount > 1;

    public string AddressRangeDisplay
    {
        get
        {
            var areaToken = new ModbusAddress(Area, StartOffset).AreaToken;
            return Quantity == 1
                ? $"{areaToken}:{StartOffset}"
                : $"{areaToken}:{StartOffset}..{EndOffsetExclusive - 1}";
        }
    }

    public bool ShouldPollOnTick(long tickIndex) =>
        tickIndex == 0 || PollMultiplier <= 1 || (tickIndex % PollMultiplier == 0);
}

/// <summary>
/// Configuration for <see cref="TargetPoller"/> (spec §5.2–§5.4).
/// </summary>
public sealed record TargetPollerOptions(
    TcpConnectionOptions ConnectionOptions,
    byte UnitId,
    TimeSpan PollPeriod,
    TimeSpan PollTimeout,
    int PollRetries,
    TimeSpan ReconnectDelay,
    CoalescingOptions? Coalescing = null,
    bool OnChangeOnly = false,
    long? MaxCycles = null,
    TimeSpan? Duration = null,
    string? SessionId = null,
    string? SessionName = null,
    string? TargetName = null,
    bool ProbeInitialConnect = false);

/// <summary>
/// Samples emitted by a single executed poll cycle.
/// </summary>
public sealed record PollCycleEvent(
    long TickIndex,
    DateTimeOffset Timestamp,
    IReadOnlyList<ReadSampleItem> Samples,
    bool IsOfflineTransition);

/// <summary>
/// Outcome summary returned when <see cref="TargetPoller.RunAsync"/> terminates.
/// </summary>
public sealed record PollRunSummary(
    long CyclesCompleted,
    long SamplesEmitted,
    long OverrunCount,
    bool CompletedByLimit);

/// <summary>
/// Poll cycle emitted by one enabled Target Server inside <see cref="SessionRunner"/>.
/// </summary>
public sealed record SessionPollEvent(
    string TargetServerName,
    PollCycleEvent Cycle);

/// <summary>
/// Aggregated outcome summary returned when <see cref="SessionRunner.RunAsync"/> terminates.
/// </summary>
public sealed record SessionRunSummary(
    string SessionId,
    string SessionName,
    long TotalCyclesCompleted,
    long TotalSamplesEmitted,
    long TotalOverruns);
