using System.CommandLine;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Polling;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Builds and executes the concurrent multi-server <c>run</c> collector subcommand in zero-DB
/// standalone mode (TimescaleDB persistence is added in a subsequent ticket; spec §1.1, §5.5, §6.2, §7.4–§7.5, §10.4).
/// </summary>
internal static class RunCommandBuilder
{
    public static Command Build(GlobalCliOptions globalOptions, CliRuntimeContext runtime)
    {
        var manifestOption = new Option<string?>("--manifest")
        {
            Description = "Path to the Session Manifest JSONC file defining Target Servers and Tag Mapping CSVs.",
            Required = true,
        };
        var outOption = new Option<string?>("--out")
        {
            Description = "Write canonical sample records to a file (.csv, .ndjson, .jsonl) independently of --format.",
        };
        var outFormatOption = new Option<string?>("--out-format")
        {
            Description = "Override --out file format: csv or ndjson.",
        };
        var outOverwriteOption = new Option<bool>("--out-overwrite")
        {
            Description = "Truncate and overwrite --out instead of appending.",
        };

        var command = new Command("run", "Run the Session Manifest multi-server Modbus collector.")
        {
            manifestOption,
            outOption,
            outFormatOption,
            outOverwriteOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var outputWriter = parseResult.InvocationConfiguration.Output;
            var errorWriter = parseResult.InvocationConfiguration.Error;
            var rawObsValues = globalOptions.GetObservabilityValues(parseResult);
            var fallbackRedactor = ObservabilityHost.CreateRedactor(runtime, rawObsValues.RawArgs);

            var manifestPath = parseResult.GetValue(manifestOption);
            if (string.IsNullOrWhiteSpace(manifestPath))
            {
                errorWriter.WriteLine("Error: --manifest cannot be empty.");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            var manifestResult = SessionManifestLoader.LoadFromFile(manifestPath.Trim());
            if (!manifestResult.IsValid)
            {
                var redactedError = fallbackRedactor.Redact(CliParsingHelpers.FormatValidationErrors(manifestResult.Errors));
                errorWriter.WriteLine($"Error: {redactedError}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            var manifest = manifestResult.Manifest!;
            var sessionGuid = UuidV7.NewGuid(runtime.TimeProvider);
            var sessionId = sessionGuid.ToString("D");

            // Wire manifest-level file logging defaults, overridable by explicit CLI flags (spec §10.4).
            var effectiveFileLogging = rawObsValues.NoFileLogging
                ? rawObsValues.FileLogging
                : rawObsValues.FileLogging ?? (manifest.FileLogging ? true : null);
            var effectiveMaxSizeMb = CliParsingHelpers.IsExplicitlySet(parseResult, globalOptions.LogMaxSizeMb)
                ? rawObsValues.LogMaxSizeMb
                : manifest.FileLoggingMaxFileSizeMb;
            var effectiveMaxFiles = CliParsingHelpers.IsExplicitlySet(parseResult, globalOptions.LogMaxFiles)
                ? rawObsValues.LogMaxFiles
                : manifest.FileLoggingMaxFiles;

            var effectiveObsValues = rawObsValues with
            {
                FileLogging = effectiveFileLogging,
                LogMaxSizeMb = effectiveMaxSizeMb,
                LogMaxFiles = effectiveMaxFiles,
            };

            if (!ObservabilityHost.TryCreate(
                "run",
                effectiveObsValues,
                runtime,
                errorWriter,
                out var observability,
                out var obsError,
                sessionId: sessionId,
                sessionName: manifest.SessionName))
            {
                errorWriter.WriteLine($"Error: {fallbackRedactor.Redact(obsError)}");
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

            var outPath = parseResult.GetValue(outOption);
            var outFormatText = parseResult.GetValue(outFormatOption);
            if (string.IsNullOrWhiteSpace(outPath) && !string.IsNullOrWhiteSpace(outFormatText))
            {
                const string msg = "--out-format requires --out <path>.";
                IpsLogMessages.CliValidationFailed(obs.CommandLogger, msg);
                errorWriter.WriteLine($"Error: {msg}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            // Fail fast with exit 6 when Tag history is active and database configuration is missing (spec §6.2, §7.5).
            if (manifest.HasActiveTagHistory)
            {
                const string dbErrorMsg =
                    "Tag history is enabled on one or more enabled Target Servers with non-None HistoryMode Tags, " +
                    "but database configuration is missing. Configure TimescaleDB or disable Tag history " +
                    "(enable_tag_history: false or HistoryMode=None) to run in zero-DB standalone mode.";
                IpsLogMessages.CliValidationFailed(obs.CommandLogger, dbErrorMsg);
                errorWriter.WriteLine($"Error: {dbErrorMsg}");
                errorWriter.Flush();
                return ExitCodes.DatabaseError;
            }

            if (!CliParsingHelpers.TryOpenOptionalOutFile(
                runtime,
                outPath,
                outFormatText,
                parseResult.GetValue(outOverwriteOption),
                out var outFile,
                out var outError))
            {
                var redactedOutError = obs.Redactor.Redact(outError);
                IpsLogMessages.CliValidationFailed(obs.CommandLogger, redactedOutError);
                errorWriter.WriteLine($"Error: {redactedOutError}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            var noColor = parseResult.GetValue(globalOptions.NoColor);
            var stripAnsi = runtime.IsOutputRedirected || noColor || !string.IsNullOrEmpty(runtime.GetNoColorValue());
            var globalReadOnly = parseResult.GetValue(globalOptions.ReadOnly);

            IpsLogMessages.SessionStarted(obs.CommandLogger, sessionId, manifest.SessionName);

            using var sink = new RunOutputSink(
                outputWriter,
                errorWriter,
                format,
                stripAnsi,
                outFile,
                obs.CommandLogger,
                obs.Redactor);
            await using var runner = new SessionRunner(
                manifest,
                sessionId,
                runtime.Connector,
                runtime.TimeProvider,
                obs.DiagnosticsSink,
                obs.Telemetry,
                obs.CommandLogger,
                globalReadOnly);

            try
            {
                await runner.RunAsync(
                    ev =>
                    {
                        sink.WriteCycle(ev.Cycle);
                        return Task.CompletedTask;
                    },
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Spec §7.5: clean SIGINT/SIGTERM stop of continuous run exits 0.
            }
            finally
            {
                IpsLogMessages.SessionStopped(obs.CommandLogger, sessionId, manifest.SessionName);
            }

            return ExitCodes.Success;
        });

        return command;
    }
}
