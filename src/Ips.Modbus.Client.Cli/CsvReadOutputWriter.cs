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

        WriteSamples(outputWriter, result.Items, includeHeader: true, flush: true);
    }

    public static void WriteHeader(TextWriter outputWriter, bool flush = false)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        outputWriter.WriteLine(Header);
        if (flush)
        {
            outputWriter.Flush();
        }
    }

    public static void WriteSamples(
        TextWriter outputWriter,
        IReadOnlyList<ReadSampleItem> items,
        bool includeHeader,
        bool flush = true)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(items);

        if (includeHeader)
        {
            outputWriter.WriteLine(Header);
        }

        foreach (var item in items)
        {
            WriteSampleRow(outputWriter, item);
        }

        if (flush)
        {
            outputWriter.Flush();
        }
    }

    public static void WriteSampleRow(TextWriter outputWriter, ReadSampleItem item)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(item);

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

        outputWriter.WriteLine(string.Join(',', fields.Select(CliParsingHelpers.EscapeCsvField)));
    }
}
