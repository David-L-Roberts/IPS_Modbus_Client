using System.Globalization;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Shared formatting helpers for CLI outputs and diagnostics.
/// </summary>
internal static class CliOutputFormatting
{
    public static string FormatUtcTimestamp(DateTimeOffset timestamp) =>
        timestamp.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
}
