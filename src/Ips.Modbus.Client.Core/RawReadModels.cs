using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core;

/// <summary>
/// Validated parameters for a manifest-less raw Modbus read operation.
/// </summary>
public sealed record RawReadRequest(
    TcpConnectionOptions ConnectionOptions,
    byte UnitId,
    ModbusAddress StartAddress,
    ushort Quantity,
    TagDataType DataType,
    RegisterEndianness Endianness,
    LinearScale Scale,
    TimeSpan Timeout,
    string? Tag = null,
    string? Units = null);

/// <summary>
/// Single decoded element from a read operation, aligned with the canonical sample record schema.
/// </summary>
public sealed record ReadSampleItem(
    DateTimeOffset Timestamp,
    string? SessionId,
    string Target,
    byte UnitId,
    string? Tag,
    string Address,
    string DataType,
    string? RawHex,
    DecodedModbusValue? Value,
    string? Units,
    SampleQuality Quality,
    string? QualityDetail);

/// <summary>
/// Outcome of executing a <see cref="RawReadRequest"/>.
/// </summary>
public sealed record RawReadResult(
    ModbusOutcomeKind OutcomeKind,
    ModbusTransactionDiagnostics Diagnostics,
    IReadOnlyList<ReadSampleItem> Items,
    string? ErrorMessage)
{
    public bool IsSuccess => OutcomeKind == ModbusOutcomeKind.Success;
}
