namespace Ips.Modbus.Protocol;

/// <summary>
/// Result of validating a response PDU without decoding its payload values.
/// </summary>
public readonly record struct PduValidationResult(
    ModbusOutcomeKind Kind,
    ModbusExceptionCode? ExceptionCode,
    string? ErrorMessage)
{
    public bool IsSuccess => Kind == ModbusOutcomeKind.Success;

    public static PduValidationResult Success() =>
        new(ModbusOutcomeKind.Success, null, null);

    public static PduValidationResult Exception(ModbusExceptionCode code) =>
        new(ModbusOutcomeKind.ModbusException, code, $"Modbus exception {ModbusExceptionCodes.Format(code)}.");

    public static PduValidationResult ProtocolError(string message) =>
        new(ModbusOutcomeKind.ProtocolError, null, message);
}

/// <summary>
/// Result of decoding a response PDU into a typed value.
/// </summary>
public readonly record struct PduDecodeResult<T>(
    ModbusOutcomeKind Kind,
    T? Value,
    ModbusExceptionCode? ExceptionCode,
    string? ErrorMessage)
{
    public bool IsSuccess => Kind == ModbusOutcomeKind.Success;
}

/// <summary>
/// Factory helpers for <see cref="PduDecodeResult{T}"/>.
/// </summary>
public static class PduDecodeResult
{
    public static PduDecodeResult<T> Success<T>(T value) =>
        new(ModbusOutcomeKind.Success, value, null, null);

    public static PduDecodeResult<T> Exception<T>(ModbusExceptionCode code) =>
        new(ModbusOutcomeKind.ModbusException, default, code, $"Modbus exception {ModbusExceptionCodes.Format(code)}.");

    public static PduDecodeResult<T> ProtocolError<T>(string message) =>
        new(ModbusOutcomeKind.ProtocolError, default, null, message);
}
