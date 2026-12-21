using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ips.Modbus.Client.Core;
using Spectre.Console;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Writes canonical one-shot <c>write</c> JSON/NDJSON envelopes directly to a plain <see cref="TextWriter"/>
/// (spec §7.4): <c>timestamp</c>, <c>target</c>, <c>unit_id</c>, <c>tag</c>, <c>address</c>,
/// <c>function_code</c>, <c>requested_value</c>, <c>raw_hex</c>, <c>rtt_ms</c>, <c>verified</c>,
/// <c>read_back_value</c>, <c>succeeded</c>, <c>error</c>.
/// </summary>
public static class JsonWriteOutputWriter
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

    public static void Write(TextWriter outputWriter, RawWriteResult result)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(result);

        object? requestedValue = result.RequestedMaskText is not null
            ? result.RequestedMaskText
            : result.RequestedValues switch
            {
                null or { Count: 0 } => null,
                { Count: 1 } single => single[0],
                { } multiple => multiple.ToArray(),
            };

        object? readBackValue = result.ReadBackValues switch
        {
            null or { Count: 0 } => null,
            { Count: 1 } single => single[0],
            { } multiple => multiple.ToArray(),
        };

        var envelope = new WriteEnvelopeDto(
            CliOutputFormatting.FormatUtcTimestamp(result.Timestamp),
            result.Target,
            result.UnitId,
            result.Tag,
            result.Address,
            $"0x{(byte)result.FunctionCode:X2}",
            requestedValue,
            result.RawHex,
            Math.Round(result.Rtt.TotalMilliseconds, 3),
            result.Verified,
            readBackValue,
            result.Succeeded,
            result.ErrorMessage);

        outputWriter.WriteLine(JsonSerializer.Serialize(envelope, SerializerOptions));
        outputWriter.Flush();
    }

    private sealed record WriteEnvelopeDto(
        string Timestamp,
        string Target,
        byte UnitId,
        string? Tag,
        string Address,
        string FunctionCode,
        object? RequestedValue,
        string RawHex,
        double RttMs,
        bool? Verified,
        object? ReadBackValue,
        bool Succeeded,
        string? Error);
}

/// <summary>
/// Writes canonical RFC 4180 CSV output for one-shot <c>write</c> results.
/// </summary>
public static class CsvWriteOutputWriter
{
    private const string Header =
        "timestamp,target,unit_id,tag,address,function_code,requested_value,raw_hex,rtt_ms,verified,read_back_value,succeeded,error";

    public static void Write(TextWriter outputWriter, RawWriteResult result)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(result);

        var requestedText = result.RequestedMaskText
            ?? CliOutputFormatting.FormatValueList(result.RequestedValues);
        var readBackText = CliOutputFormatting.FormatValueList(result.ReadBackValues);
        var verifiedText = result.Verified switch
        {
            true => "true",
            false => "false",
            null => string.Empty,
        };

        outputWriter.WriteLine(Header);
        string[] fields =
        [
            CliOutputFormatting.FormatUtcTimestamp(result.Timestamp),
            result.Target,
            result.UnitId.ToString(CultureInfo.InvariantCulture),
            result.Tag ?? string.Empty,
            result.Address,
            $"0x{(byte)result.FunctionCode:X2}",
            requestedText,
            result.RawHex,
            Math.Round(result.Rtt.TotalMilliseconds, 3).ToString(CultureInfo.InvariantCulture),
            verifiedText,
            readBackText,
            result.Succeeded ? "true" : "false",
            result.ErrorMessage ?? string.Empty,
        ];

        outputWriter.WriteLine(string.Join(',', fields.Select(CliParsingHelpers.EscapeCsvField)));
        outputWriter.Flush();
    }
}

/// <summary>
/// Renders one-shot <c>write</c> results as a <see cref="Spectre.Console"/> table,
/// automatically stripping ANSI escape codes and Unicode box-drawing when redirected or color is disabled.
/// </summary>
public static class TableWriteOutputWriter
{
    public static void Write(TextWriter outputWriter, RawWriteResult result, bool stripAnsi)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(result);

        var settings = new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(outputWriter),
            Ansi = stripAnsi ? AnsiSupport.No : AnsiSupport.Yes,
            ColorSystem = stripAnsi ? ColorSystemSupport.NoColors : ColorSystemSupport.Detect,
            Interactive = InteractionSupport.No,
        };

        var console = AnsiConsole.Create(settings);
        var table = new Table
        {
            Border = stripAnsi ? TableBorder.Ascii : TableBorder.Rounded,
        };

        var showTag = result.Tag is not null;
        table.AddColumn("Target");
        if (showTag)
        {
            table.AddColumn("Tag");
        }

        table.AddColumn("Address");
        table.AddColumn("FC");
        table.AddColumn("Requested");
        table.AddColumn("Raw Hex");
        table.AddColumn("Verified");
        table.AddColumn("Read Back");
        table.AddColumn("Result");

        var requestedText = result.RequestedMaskText ?? CliOutputFormatting.FormatValueList(result.RequestedValues);
        var verifiedText = result.Verified switch
        {
            true => "PASS",
            false => "FAIL",
            null => "-",
        };
        var readBackText = result.ReadBackValues is { Count: > 0 }
            ? $"{CliOutputFormatting.FormatValueList(result.ReadBackValues)} ({result.ReadBackRawHex})"
            : result.ReadBackRawHex ?? "-";
        var outcomeText = result.Succeeded ? "OK" : $"FAILED: {result.ErrorMessage}";

        if (showTag)
        {
            table.AddRow(
                Markup.Escape(result.Target),
                Markup.Escape(result.Tag!),
                Markup.Escape(result.Address),
                Markup.Escape($"0x{(byte)result.FunctionCode:X2}"),
                Markup.Escape(requestedText),
                Markup.Escape(result.RawHex),
                Markup.Escape(verifiedText),
                Markup.Escape(readBackText),
                Markup.Escape(outcomeText));
        }
        else
        {
            table.AddRow(
                Markup.Escape(result.Target),
                Markup.Escape(result.Address),
                Markup.Escape($"0x{(byte)result.FunctionCode:X2}"),
                Markup.Escape(requestedText),
                Markup.Escape(result.RawHex),
                Markup.Escape(verifiedText),
                Markup.Escape(readBackText),
                Markup.Escape(outcomeText));
        }

        console.Write(table);
        outputWriter.Flush();
    }
}
