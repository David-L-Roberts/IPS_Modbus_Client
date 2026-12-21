using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core.Configuration;

/// <summary>
/// Validated Tag definition parsed from a 15-column Tag Mapping CSV (spec §4.2).
/// </summary>
public sealed record TagDefinition(
    ProtocolKind Protocol,
    ModbusAddress Address,
    string BaseTagName,
    TagAccess Access,
    TagDataType DataType,
    RegisterEndianness Endianness,
    LinearScale Scale,
    string? Units,
    int PollMultiplier,
    HistoryMode HistoryMode,
    double? HistoryDeadband,
    double? HistoryMinSampleTimeMs,
    double? HistoryMaxSampleTimeMs,
    string? Description,
    string SourceFile,
    int SourceLine);

/// <summary>
/// Collect-all result of loading and validating a Tag Mapping CSV file.
/// </summary>
public sealed record TagMappingCsvResult(
    string SourceFile,
    IReadOnlyList<TagDefinition> Tags,
    IReadOnlyList<ValidationError> Errors)
{
    public bool IsValid => Errors.Count == 0;
}
