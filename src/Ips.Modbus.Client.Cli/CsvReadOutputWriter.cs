using System.Globalization;
using Ips.Modbus.Client.Core;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Writes canonical RFC 4180 CSV output directly to a plain <see cref="TextWriter"/> (spec §7.4).
/// </summary>
public static class CsvReadOutputWriter
{
    private const string Header =
        "timestamp,session_id,target,unit_id,tag,address,data_type,raw_hex,value,units,quality,quality_detail";

    public static void Write(TextWriter outputWriter, RawReadResult result)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(result);

        outputWriter.WriteLine(Header);
        foreach (var item in result.Items)
        {
            string[] fields =
            [
                CliOutputFormatting.FormatUtcTimestamp(item.Timestamp),
                item.SessionId ?? string.Empty,
                item.Target,
                item.UnitId.ToString(CultureInfo.InvariantCulture),
                item.Tag ?? string.Empty,
                item.Address,
                item.DataType,
                item.RawHex ?? string.Empty,
                item.Value?.ToInvariantString() ?? string.Empty,
                item.Units ?? string.Empty,
                item.Quality.ToString(),
                item.QualityDetail ?? string.Empty,
            ];

            outputWriter.WriteLine(string.Join(',', fields.Select(EscapeField)));
        }

        outputWriter.Flush();
    }

    private static string EscapeField(string field)
    {
        if (field.IndexOfAny([',', '"', '\r', '\n']) < 0)
        {
            return field;
        }

        return $"\"{field.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }
}
