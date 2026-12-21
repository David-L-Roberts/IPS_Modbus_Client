using System.Globalization;
using Ips.Modbus.Client.Core;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Shared formatting helpers for CLI outputs and diagnostics.
/// </summary>
internal static class CliOutputFormatting
{
    public static string FormatUtcTimestamp(DateTimeOffset timestamp) =>
        timestamp.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    public static string FormatValueList(IReadOnlyList<DecodedModbusValue>? values) =>
        values switch
        {
            null or { Count: 0 } => string.Empty,
            { Count: 1 } single => single[0].ToInvariantString(),
            { } multiple => string.Join(' ', multiple.Select(static v => v.ToInvariantString())),
        };
}
