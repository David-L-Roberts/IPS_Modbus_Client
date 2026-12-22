using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core;

/// <summary>
/// Discriminates the four supported raw write operation shapes.
/// </summary>
public enum RawWriteOperationKind
{
    Coil,
    Register,
    RegisterBit,
    MaskRegister,
}

/// <summary>
/// Outcome categories for a raw Modbus write operation (including safety blocks and <c>--verify</c>).
/// </summary>
public enum RawWriteOutcomeKind
{
    Success,
    PolicyBlocked,
    ModbusException,
    Timeout,
    TransportError,
    ProtocolError,
    VerifyMismatch,
    Offline,
}

/// <summary>
/// Validated parameters for a one-shot raw Modbus write operation.
/// </summary>
public sealed record RawWriteRequest(
    TcpConnectionOptions ConnectionOptions,
    byte UnitId,
    ModbusAddress Address,
    RawWriteOperationKind OperationKind,
    ModbusFunctionCode? ExplicitFunctionCode,
    ModbusFunctionCode EffectiveFunctionCode,
    TagDataType DataType,
    RegisterEndianness Endianness,
    LinearScale Scale,
    bool RawBypass,
    bool ForceMultipleWrites,
    bool ReadOnly,
    TimeSpan Timeout,
    bool Verify,
    TimeSpan VerifyDelay,
    int VerifyRetries,
    bool[]? Coils,
    ushort[]? Registers,
    ushort? AndMask,
    ushort? OrMask,
    IReadOnlyList<DecodedModbusValue>? RequestedValues,
    string? RequestedMaskText,
    string RawHex,
    string? Tag = null,
    string? Units = null);

/// <summary>
/// Outcome of executing a <see cref="RawWriteRequest"/>.
/// </summary>
public sealed record RawWriteResult(
    RawWriteOutcomeKind OutcomeKind,
    DateTimeOffset Timestamp,
    string Target,
    byte UnitId,
    string? Tag,
    string Address,
    ModbusFunctionCode FunctionCode,
    IReadOnlyList<DecodedModbusValue>? RequestedValues,
    string? RequestedMaskText,
    string RawHex,
    TimeSpan Rtt,
    bool? Verified,
    IReadOnlyList<DecodedModbusValue>? ReadBackValues,
    string? ReadBackRawHex,
    bool Succeeded,
    string? ErrorMessage,
    ModbusTransactionDiagnostics? WriteDiagnostics,
    int VerifyAttempts = 0);
