using System.Net.Sockets;

namespace Ips.Modbus.Protocol;

/// <summary>
/// Result of an eager <see cref="ModbusTcpTransport.ConnectAsync"/> attempt.
/// </summary>
public readonly record struct ModbusConnectResult(
    bool Succeeded,
    ModbusOutcomeKind FailureKind,
    string? ErrorMessage,
    SocketError? SocketErrorCode)
{
    public static ModbusConnectResult Ok() => new(true, ModbusOutcomeKind.Success, null, null);
}

/// <summary>
/// Discriminated transport-layer outcome returned by <see cref="IModbusTransport"/>.
/// </summary>
public sealed record ModbusTransportOutcome(
    ModbusOutcomeKind Kind,
    ReadOnlyMemory<byte> ResponsePdu,
    ModbusTransactionDiagnostics Diagnostics,
    ModbusExceptionCode? ExceptionCode = null,
    string? ErrorMessage = null)
{
    public bool IsSuccess => Kind == ModbusOutcomeKind.Success;

    public static ModbusTransportOutcome Success(ReadOnlyMemory<byte> responsePdu, ModbusTransactionDiagnostics diagnostics) =>
        new(ModbusOutcomeKind.Success, responsePdu, diagnostics);

    public static ModbusTransportOutcome ModbusException(ModbusExceptionCode code, ModbusTransactionDiagnostics diagnostics, string? message = null) =>
        new(ModbusOutcomeKind.ModbusException, ReadOnlyMemory<byte>.Empty, diagnostics, code, message ?? $"Modbus exception {ModbusExceptionCodes.Format(code)}.");

    public static ModbusTransportOutcome Timeout(ModbusTransactionDiagnostics diagnostics, string message) =>
        new(ModbusOutcomeKind.Timeout, ReadOnlyMemory<byte>.Empty, diagnostics, null, message);

    public static ModbusTransportOutcome TransportError(ModbusTransactionDiagnostics diagnostics, string message) =>
        new(ModbusOutcomeKind.TransportError, ReadOnlyMemory<byte>.Empty, diagnostics, null, message);

    public static ModbusTransportOutcome ProtocolError(ModbusTransactionDiagnostics diagnostics, string message) =>
        new(ModbusOutcomeKind.ProtocolError, ReadOnlyMemory<byte>.Empty, diagnostics, null, message);
}

/// <summary>
/// Discriminated typed outcome returned by <see cref="IModbusClient"/>.
/// </summary>
public sealed record ModbusTransactionOutcome<T>(
    ModbusOutcomeKind Kind,
    T? Value,
    ModbusTransactionDiagnostics Diagnostics,
    ModbusExceptionCode? ExceptionCode = null,
    string? ErrorMessage = null)
{
    public bool IsSuccess => Kind == ModbusOutcomeKind.Success;
}

/// <summary>
/// Factory helpers for <see cref="ModbusTransactionOutcome{T}"/>.
/// </summary>
public static class ModbusTransactionOutcome
{
    public static ModbusTransactionOutcome<T> Success<T>(T value, ModbusTransactionDiagnostics diagnostics) =>
        new(ModbusOutcomeKind.Success, value, diagnostics);

    public static ModbusTransactionOutcome<T> FromFailure<T>(ModbusTransportOutcome failure) =>
        new(failure.Kind, default, failure.Diagnostics, failure.ExceptionCode, failure.ErrorMessage);

    public static ModbusTransactionOutcome<T> ProtocolError<T>(ModbusTransactionDiagnostics diagnostics, string message) =>
        new(ModbusOutcomeKind.ProtocolError, default, diagnostics, null, message);

    public static ModbusTransactionOutcome<T> ModbusException<T>(ModbusExceptionCode code, ModbusTransactionDiagnostics diagnostics, string? message = null) =>
        new(ModbusOutcomeKind.ModbusException, default, diagnostics, code, message ?? $"Modbus exception {ModbusExceptionCodes.Format(code)}.");

    public static ModbusTransactionOutcome<T> PolicyError<T>(ModbusTransactionDiagnostics diagnostics, string message) =>
        new(ModbusOutcomeKind.PolicyError, default, diagnostics, null, message);
}
