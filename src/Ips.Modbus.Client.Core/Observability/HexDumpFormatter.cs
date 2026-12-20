using System.Globalization;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core.Observability;

/// <summary>
/// Formats single-line TX/RX wire hex traces matching spec §7.3, retaining partial RX bytes
/// (or <c>&lt;none&gt;</c> when zero arrived) and skipping pre-TX connect failures.
/// </summary>
public static class HexDumpFormatter
{
    public static bool TryFormatPair(
        ModbusTransactionDiagnostics diagnostics,
        out string txLine,
        out string rxLine)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);

        if (diagnostics.TxAdu.IsEmpty)
        {
            txLine = string.Empty;
            rxLine = string.Empty;
            return false;
        }

        var txTime = IpsLogLineFormatter.FormatUtcTimestamp(diagnostics.TxTimestamp);
        var rxTime = IpsLogLineFormatter.FormatUtcTimestamp(diagnostics.RxTimestamp);
        var tid = diagnostics.TransactionId.ToString("X4", CultureInfo.InvariantCulture);
        var fc = ((byte)diagnostics.FunctionCode).ToString("X2", CultureInfo.InvariantCulture);
        var txHex = FormatHexBytes(diagnostics.TxAdu.Span);
        var rxHex = diagnostics.RxAdu.IsEmpty ? "<none>" : FormatHexBytes(diagnostics.RxAdu.Span);
        var rttMs = diagnostics.Rtt.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture);

        txLine = $"[{txTime}] TX target={diagnostics.Target} tid=0x{tid} uid={diagnostics.UnitId} fc=0x{fc} len={diagnostics.TxAdu.Length}: {txHex}";
        rxLine = $"[{rxTime}] RX target={diagnostics.Target} tid=0x{tid} uid={diagnostics.UnitId} fc=0x{fc} len={diagnostics.RxAdu.Length} rtt={rttMs}ms: {rxHex}";
        return true;
    }

    private static string FormatHexBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        return string.Create(bytes.Length * 3 - 1, bytes.ToArray(), static (span, data) =>
        {
            const string hexDigits = "0123456789ABCDEF";
            var pos = 0;
            for (var i = 0; i < data.Length; i++)
            {
                if (i > 0)
                {
                    span[pos++] = ' ';
                }

                var b = data[i];
                span[pos++] = hexDigits[b >> 4];
                span[pos++] = hexDigits[b & 0x0F];
            }
        });
    }
}
