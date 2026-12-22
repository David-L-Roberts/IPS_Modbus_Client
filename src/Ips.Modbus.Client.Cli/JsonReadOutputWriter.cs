using System.Text.Json;
using System.Text.Json.Serialization;
using Ips.Modbus.Client.Core;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Writes canonical <c>snake_case</c> JSON and NDJSON outputs directly to a plain <see cref="TextWriter"/>
/// (bypassing <c>Spectre.Console</c> so zero ANSI sequences ever leak into pipes).
/// </summary>
public static class JsonReadOutputWriter
{
    private static readonly JsonSerializerOptions SerializerOptions = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            WriteIndented = false,
        };
        options.Converters.Add(new DecodedModbusValueJsonConverter());
        return options;
    }

    public static void WriteEnvelope(TextWriter outputWriter, RawReadResult result)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(result);

        var envelope = new ReadEnvelopeDto(
            CliOutputFormatting.FormatUtcTimestamp(result.Diagnostics.RxTimestamp),
            result.Diagnostics.Target,
            result.Diagnostics.UnitId,
            $"0x{(byte)result.Diagnostics.FunctionCode:X2}",
            Math.Round(result.Diagnostics.Rtt.TotalMilliseconds, 3),
            result.Items.Select(ToSampleDto).ToArray());

        outputWriter.WriteLine(JsonSerializer.Serialize(envelope, SerializerOptions));
        outputWriter.Flush();
    }

    public static void WriteNdjson(TextWriter outputWriter, RawReadResult result)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(result);

        WriteSamplesNdjson(outputWriter, result.Items, flush: true);
    }

    public static void WriteSamplesNdjson(TextWriter outputWriter, IReadOnlyList<ReadSampleItem> items, bool flush = true)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(items);

        foreach (var item in items)
        {
            outputWriter.WriteLine(JsonSerializer.Serialize(ToSampleDto(item), SerializerOptions));
        }

        if (flush)
        {
            outputWriter.Flush();
        }
    }

    private static SampleRecordDto ToSampleDto(ReadSampleItem item) => new(
        CliOutputFormatting.FormatUtcTimestamp(item.Timestamp),
        item.SessionId,
        item.Target,
        item.UnitId,
        item.Tag,
        item.Address,
        item.DataType,
        item.RawHex,
        item.Value,
        item.Units,
        item.Quality.ToString(),
        item.QualityDetail);

    private sealed record ReadEnvelopeDto(
        string Timestamp,
        string Target,
        byte UnitId,
        string FunctionCode,
        double RttMs,
        SampleRecordDto[] Items);

    private sealed record SampleRecordDto(
        string Timestamp,
        string? SessionId,
        string Target,
        byte UnitId,
        string? Tag,
        string Address,
        string DataType,
        string? RawHex,
        DecodedModbusValue? Value,
        string? Units,
        string Quality,
        string? QualityDetail);
}
