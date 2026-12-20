using System.Globalization;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Writes structured <c>--verbose</c> diagnostic summaries exclusively to <c>stderr</c>.
/// </summary>
public sealed class VerboseDiagnosticsSink(TextWriter errorWriter) : IModbusDiagnosticsSink
{
    public void OnTransactionCompleted(ModbusTransactionDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);

        var timestamp = CliOutputFormatting.FormatUtcTimestamp(diagnostics.RxTimestamp);
        var tid = diagnostics.TransactionId == 0
            ? "<none>"
            : $"0x{diagnostics.TransactionId.ToString("X4", CultureInfo.InvariantCulture)}";
        var fc = ((byte)diagnostics.FunctionCode).ToString("X2", CultureInfo.InvariantCulture);
        var rttMs = diagnostics.Rtt.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture);

        var detail = diagnostics.Outcome switch
        {
            ModbusOutcomeKind.Success => $"tx={diagnostics.TxAdu.Length}B rx={diagnostics.RxAdu.Length}B",
            ModbusOutcomeKind.ModbusException when diagnostics.ExceptionCode is { } code =>
                $"exception={ModbusExceptionCodes.Format(code)}",
            _ => $"error=\"{diagnostics.ErrorMessage}\"",
        };

        errorWriter.WriteLine(
            $"[{timestamp}] [DBG] Modbus transaction {diagnostics.Outcome} target={diagnostics.Target} tid={tid} uid={diagnostics.UnitId} fc=0x{fc} rtt={rttMs}ms {detail}");
        errorWriter.Flush();
    }
}
