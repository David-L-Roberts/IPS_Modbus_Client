using System.Net.Sockets;

namespace Ips.Modbus.Protocol;

/// <summary>
/// Wire-level diagnostics captured for every Modbus transaction (success or failure).
/// </summary>
public sealed record ModbusTransactionDiagnostics(
    string Target,
    ushort TransactionId,
    byte UnitId,
    ModbusFunctionCode FunctionCode,
    ReadOnlyMemory<byte> TxAdu,
    ReadOnlyMemory<byte> RxAdu,
    TimeSpan Rtt,
    DateTimeOffset TxTimestamp,
    DateTimeOffset RxTimestamp,
    ModbusOutcomeKind Outcome,
    ModbusExceptionCode? ExceptionCode = null,
    string? ErrorMessage = null,
    SocketError? SocketErrorCode = null);
