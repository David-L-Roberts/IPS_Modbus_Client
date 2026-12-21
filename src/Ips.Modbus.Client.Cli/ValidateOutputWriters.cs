using System.Globalization;
using System.Text.Json;
using Ips.Modbus.Client.Core.Configuration;
using Spectre.Console;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Writes canonical <c>snake_case</c> JSON validation output directly to a plain <see cref="TextWriter"/>
/// (spec §7.4): <c>valid</c>, <c>manifest</c>, <c>target_servers_enabled</c>, <c>tags_loaded</c>,
/// and <c>errors</c> (<c>file</c>, <c>line</c>, <c>column</c>, <c>value</c>, <c>message</c>).
/// </summary>
public static class JsonValidateOutputWriter
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false,
    };

    public static void Write(TextWriter outputWriter, SessionManifestLoadResult result)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(result);

        var dto = new ValidateEnvelopeDto(
            result.IsValid,
            result.ManifestPath,
            result.EnabledTargetServerCount,
            result.TagsLoadedCount,
            result.Errors.Select(static e => new ValidateErrorDto(e.File, e.Line, e.Column, e.Value, e.Message)).ToArray());

        outputWriter.WriteLine(JsonSerializer.Serialize(dto, SerializerOptions));
        outputWriter.Flush();
    }

    private sealed record ValidateEnvelopeDto(
        bool Valid,
        string Manifest,
        int TargetServersEnabled,
        int TagsLoaded,
        ValidateErrorDto[] Errors);

    private sealed record ValidateErrorDto(
        string File,
        int? Line,
        string? Column,
        string? Value,
        string Message);
}

/// <summary>
/// Writes RFC 4180 CSV error output for <c>ipsModbusClient validate --format csv</c>.
/// </summary>
public static class CsvValidateOutputWriter
{
    private const string Header = "file,line,column,value,message";

    public static void Write(TextWriter outputWriter, SessionManifestLoadResult result)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(result);

        outputWriter.WriteLine(Header);
        foreach (var error in result.Errors)
        {
            string[] fields =
            [
                error.File,
                error.Line?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                error.Column ?? string.Empty,
                error.Value ?? string.Empty,
                error.Message,
            ];
            outputWriter.WriteLine(string.Join(',', fields.Select(CliParsingHelpers.EscapeCsvField)));
        }

        outputWriter.Flush();
    }
}

/// <summary>
/// Renders <c>ipsModbusClient validate</c> results as a <see cref="Spectre.Console"/> table,
/// automatically stripping ANSI escape codes and Unicode box-drawing when redirected or color is disabled.
/// </summary>
public static class TableValidateOutputWriter
{
    public static void Write(TextWriter outputWriter, SessionManifestLoadResult result, bool stripAnsi)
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

        if (result.IsValid)
        {
            var summary = new Table
            {
                Border = stripAnsi ? TableBorder.Ascii : TableBorder.Rounded,
            };
            summary.AddColumn("Field");
            summary.AddColumn("Value");
            summary.AddRow("Status", "VALID");
            summary.AddRow("Manifest", Markup.Escape(result.ManifestPath));
            summary.AddRow("Enabled Target Servers", result.EnabledTargetServerCount.ToString(CultureInfo.InvariantCulture));
            summary.AddRow("Tags Loaded", result.TagsLoadedCount.ToString(CultureInfo.InvariantCulture));
            summary.AddRow("Manifest SHA-256", Markup.Escape(result.Manifest?.ManifestSha256 ?? string.Empty));
            console.Write(summary);
            outputWriter.Flush();
            return;
        }

        console.WriteLine($"INVALID: {result.ManifestPath} ({result.Errors.Count} error(s))");

        var errorTable = new Table
        {
            Border = stripAnsi ? TableBorder.Ascii : TableBorder.Rounded,
        };
        errorTable.AddColumn("File");
        errorTable.AddColumn("Line");
        errorTable.AddColumn("Column");
        errorTable.AddColumn("Value");
        errorTable.AddColumn("Message");

        foreach (var error in result.Errors)
        {
            errorTable.AddRow(
                Markup.Escape(error.File),
                Markup.Escape(error.Line?.ToString(CultureInfo.InvariantCulture) ?? string.Empty),
                Markup.Escape(error.Column ?? string.Empty),
                Markup.Escape(error.Value ?? string.Empty),
                Markup.Escape(error.Message));
        }

        console.Write(errorTable);
        outputWriter.Flush();
    }
}
