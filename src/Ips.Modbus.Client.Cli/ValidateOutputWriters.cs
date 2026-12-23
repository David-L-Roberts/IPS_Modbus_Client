using System.Globalization;
using System.Text.Json;
using Ips.Modbus.Client.Core.Batch;
using Ips.Modbus.Client.Core.Configuration;
using Spectre.Console;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Unified validation report covering both <c>validate --manifest</c> and <c>validate --batch</c> (spec §7.4, §9.1).
/// </summary>
public sealed record ValidateReport(
    bool IsValid,
    string? ManifestPath,
    string? BatchPath,
    int? StepsValidated,
    int EnabledTargetServerCount,
    int TagsLoadedCount,
    string? ManifestSha256,
    IReadOnlyList<ValidationError> Errors)
{
    public static ValidateReport FromManifest(SessionManifestLoadResult result) => new(
        result.IsValid,
        result.ManifestPath,
        BatchPath: null,
        StepsValidated: null,
        result.EnabledTargetServerCount,
        result.TagsLoadedCount,
        result.Manifest?.ManifestSha256,
        result.Errors);

    public static ValidateReport FromBatch(BatchScriptLoadResult result) => new(
        result.IsValid,
        result.ManifestPath,
        result.BatchPath,
        result.StepsValidated,
        result.ManifestResult?.EnabledTargetServerCount ?? 0,
        result.ManifestResult?.TagsLoadedCount ?? 0,
        result.ManifestResult?.Manifest?.ManifestSha256,
        result.Errors);
}

/// <summary>
/// Writes canonical <c>snake_case</c> JSON validation output directly to a plain <see cref="TextWriter"/>
/// (spec §7.4): <c>valid</c>, <c>manifest</c>, <c>batch</c>, <c>steps_validated</c>,
/// <c>target_servers_enabled</c>, <c>tags_loaded</c>, and <c>errors</c>.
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
        Write(outputWriter, ValidateReport.FromManifest(result));
    }

    public static void Write(TextWriter outputWriter, ValidateReport report)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(report);

        var dto = new ValidateEnvelopeDto(
            report.IsValid,
            report.ManifestPath,
            report.BatchPath,
            report.StepsValidated,
            report.EnabledTargetServerCount,
            report.TagsLoadedCount,
            report.Errors.Select(static e => new ValidateErrorDto(e.File, e.Line, e.Column, e.Value, e.Message)).ToArray());

        outputWriter.WriteLine(JsonSerializer.Serialize(dto, SerializerOptions));
        outputWriter.Flush();
    }

    private sealed record ValidateEnvelopeDto(
        bool Valid,
        string? Manifest,
        string? Batch,
        int? StepsValidated,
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
        Write(outputWriter, ValidateReport.FromManifest(result));
    }

    public static void Write(TextWriter outputWriter, ValidateReport report)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(report);

        outputWriter.WriteLine(Header);
        foreach (var error in report.Errors)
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
        Write(outputWriter, ValidateReport.FromManifest(result), stripAnsi);
    }

    public static void Write(TextWriter outputWriter, ValidateReport report, bool stripAnsi)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(report);

        var settings = new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(outputWriter),
            Ansi = stripAnsi ? AnsiSupport.No : AnsiSupport.Yes,
            ColorSystem = stripAnsi ? ColorSystemSupport.NoColors : ColorSystemSupport.Detect,
            Interactive = InteractionSupport.No,
        };

        var console = AnsiConsole.Create(settings);

        if (report.IsValid)
        {
            var summary = new Table
            {
                Border = stripAnsi ? TableBorder.Ascii : TableBorder.Rounded,
            };
            summary.AddColumn("Field");
            summary.AddColumn("Value");
            summary.AddRow("Status", "VALID");
            if (report.BatchPath is not null)
            {
                summary.AddRow("Batch Script", Markup.Escape(report.BatchPath));
                summary.AddRow("Steps Validated", (report.StepsValidated ?? 0).ToString(CultureInfo.InvariantCulture));
            }

            summary.AddRow("Manifest", Markup.Escape(report.ManifestPath ?? string.Empty));
            summary.AddRow("Enabled Target Servers", report.EnabledTargetServerCount.ToString(CultureInfo.InvariantCulture));
            summary.AddRow("Tags Loaded", report.TagsLoadedCount.ToString(CultureInfo.InvariantCulture));
            summary.AddRow("Manifest SHA-256", Markup.Escape(report.ManifestSha256 ?? string.Empty));
            console.Write(summary);
            outputWriter.Flush();
            return;
        }

        var subject = report.BatchPath ?? report.ManifestPath ?? "<unset>";
        console.WriteLine($"INVALID: {subject} ({report.Errors.Count} error(s))");

        var errorTable = new Table
        {
            Border = stripAnsi ? TableBorder.Ascii : TableBorder.Rounded,
        };
        errorTable.AddColumn("File");
        errorTable.AddColumn("Line");
        errorTable.AddColumn("Column");
        errorTable.AddColumn("Value");
        errorTable.AddColumn("Message");

        foreach (var error in report.Errors)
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
