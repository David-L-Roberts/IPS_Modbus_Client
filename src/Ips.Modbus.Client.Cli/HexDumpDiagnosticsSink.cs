using System.Globalization;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Writes single-line TX/RX wire traces exclusively to <c>stderr</c> (spec §7.3).
/// </summary>
public sealed class HexDumpDiagnosticsSink(TextWriter errorWriter) : IModbusDiagnosticsSink
{
    public void OnTransactionCompleted(ModbusTransactionDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);

        // Skip connect-phase failures where no TX frame was ever emitted.
        if (diagnostics.TxAdu.IsEmpty)
        {
            return;
        }

        var txTime = CliOutputFormatting.FormatUtcTimestamp(diagnostics.TxTimestamp);
        var rxTime = CliOutputFormatting.FormatUtcTimestamp(diagnostics.RxTimestamp);
        var tid = diagnostics.TransactionId.ToString("X4", CultureInfo.InvariantCulture);
        var fc = ((byte)diagnostics.FunctionCode).ToString("X2", CultureInfo.InvariantCulture);
        var txHex = FormatHexBytes(diagnostics.TxAdu.Span);
        var rxHex = diagnostics.RxAdu.IsEmpty ? "<none>" : FormatHexBytes(diagnostics.RxAdu.Span);
        var rttMs = diagnostics.Rtt.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture);

        errorWriter.WriteLine(
            $"[{txTime}] TX target={diagnostics.Target} tid=0x{tid} uid={diagnostics.UnitId} fc=0x{fc} len={diagnostics.TxAdu.Length}: {txHex}");
        errorWriter.WriteLine(
            $"[{rxTime}] RX target={diagnostics.Target} tid=0x{tid} uid={diagnostics.UnitId} fc=0x{fc} len={diagnostics.RxAdu.Length} rtt={rttMs}ms: {rxHex}");
        errorWriter.Flush();
    }

    private static string FormatHexBytes(ReadOnlySpan<byte> bytes) =>
        string.Join(' ', bytes.ToArray().Select(static b => b.ToString("X2", CultureInfo.InvariantCulture)));
}
