using System.CommandLine;
using Ips.Modbus.Client.Core.Batch;
using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Client.Core.Observability;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Builds and executes the offline, zero-network <c>validate</c> subcommand supporting both
/// <c>--manifest</c> and <c>--batch</c> (spec §7.1, §7.4–§7.5, §9.1).
/// </summary>
internal static class ValidateCommandBuilder
{
    public static Command Build(GlobalCliOptions globalOptions, CliRuntimeContext runtime)
    {
        var manifestOption = new Option<string?>("--manifest")
        {
            Description = "Path to the JSONC Session Manifest file to validate offline (overrides \"manifest\" in --batch when both are supplied).",
        };

        var batchOption = new Option<string?>("--batch")
        {
            Description = "Path to the JSONC Batch Script file to validate offline alongside its paired Session Manifest and CSVs.",
        };

        var command = new Command("validate", "Validate a Session Manifest, Tag Mapping CSVs, and optional Batch Script offline without opening any network connections.")
        {
            manifestOption,
            batchOption,
        };

        command.SetAction(async (parseResult, _) =>
        {
            var outputWriter = parseResult.InvocationConfiguration.Output;
            var errorWriter = parseResult.InvocationConfiguration.Error;
            var obsValues = globalOptions.GetObservabilityValues(parseResult);

            if (!ObservabilityHost.TryCreate("validate", obsValues, runtime, errorWriter, out var observability, out var obsError))
            {
                var redactor = ObservabilityHost.CreateRedactor(runtime, obsValues.RawArgs);
                errorWriter.WriteLine($"Error: {redactor.Redact(obsError)}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            await using var obs = observability!;

            var formatText = parseResult.GetValue(globalOptions.Format);
            if (!CliParsingHelpers.TryParseOutputFormat(formatText, out var format))
            {
                var msg = $"Invalid --format '{formatText}'. Expected table, json, ndjson, or csv.";
                IpsLogMessages.CliValidationFailed(obs.CommandLogger, msg);
                errorWriter.WriteLine($"Error: {msg}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            var manifestPath = parseResult.GetValue(manifestOption);
            var batchPath = parseResult.GetValue(batchOption);

            if (string.IsNullOrWhiteSpace(manifestPath) && string.IsNullOrWhiteSpace(batchPath))
            {
                const string msg = "Specify --manifest <path> or --batch <path> to validate.";
                IpsLogMessages.CliValidationFailed(obs.CommandLogger, msg);
                errorWriter.WriteLine($"Error: {msg}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            ValidateReport report;
            if (!string.IsNullOrWhiteSpace(batchPath))
            {
                var batchResult = BatchScriptLoader.LoadFromFile(
                    batchPath.Trim(),
                    string.IsNullOrWhiteSpace(manifestPath) ? null : manifestPath.Trim(),
                    new BatchPolicyOptions(GlobalReadOnly: parseResult.GetValue(globalOptions.ReadOnly)));
                report = ValidateReport.FromBatch(batchResult);
            }
            else
            {
                var manifestResult = SessionManifestLoader.LoadFromFile(manifestPath!.Trim());
                report = ValidateReport.FromManifest(manifestResult);
            }

            var stripAnsi = runtime.IsOutputRedirected
                || parseResult.GetValue(globalOptions.NoColor)
                || !string.IsNullOrEmpty(runtime.GetNoColorValue());

            switch (format)
            {
                case OutputFormat.Table:
                    TableValidateOutputWriter.Write(outputWriter, report, stripAnsi);
                    break;
                case OutputFormat.Json:
                case OutputFormat.Ndjson:
                    JsonValidateOutputWriter.Write(outputWriter, report);
                    break;
                case OutputFormat.Csv:
                    CsvValidateOutputWriter.Write(outputWriter, report);
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported output format '{format}'.");
            }

            return report.IsValid ? ExitCodes.Success : ExitCodes.ValidationError;
        });

        return command;
    }
}
