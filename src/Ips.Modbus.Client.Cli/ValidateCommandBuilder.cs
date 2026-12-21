using System.CommandLine;
using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Client.Core.Observability;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Builds and executes the offline, zero-network <c>validate</c> subcommand (spec §7.1, §7.4–§7.5).
/// </summary>
internal static class ValidateCommandBuilder
{
    public static Command Build(GlobalCliOptions globalOptions, CliRuntimeContext runtime)
    {
        var manifestOption = new Option<string>("--manifest")
        {
            Description = "Path to the JSONC Session Manifest file to validate offline.",
            Required = true,
        };

        var command = new Command("validate", "Validate a Session Manifest and all enabled Tag Mapping CSVs offline without opening any network connections.")
        {
            manifestOption,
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
            if (string.IsNullOrWhiteSpace(manifestPath))
            {
                const string msg = "--manifest path cannot be empty.";
                IpsLogMessages.CliValidationFailed(obs.CommandLogger, msg);
                errorWriter.WriteLine($"Error: {msg}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            var result = SessionManifestLoader.LoadFromFile(manifestPath.Trim());
            var stripAnsi = runtime.IsOutputRedirected
                || parseResult.GetValue(globalOptions.NoColor)
                || !string.IsNullOrEmpty(runtime.GetNoColorValue());

            switch (format)
            {
                case OutputFormat.Table:
                    TableValidateOutputWriter.Write(outputWriter, result, stripAnsi);
                    break;
                case OutputFormat.Json:
                case OutputFormat.Ndjson:
                    JsonValidateOutputWriter.Write(outputWriter, result);
                    break;
                case OutputFormat.Csv:
                    CsvValidateOutputWriter.Write(outputWriter, result);
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported output format '{format}'.");
            }

            return result.IsValid ? ExitCodes.Success : ExitCodes.ValidationError;
        });

        return command;
    }
}
