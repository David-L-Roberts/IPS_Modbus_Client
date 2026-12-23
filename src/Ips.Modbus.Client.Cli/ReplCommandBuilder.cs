using System.CommandLine;
using Ips.Modbus.Client.Cli.Interactive;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Client.Core.Interactive;
using Ips.Modbus.Client.Core.Observability;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Builds and executes the standalone <c>repl</c> interactive commissioning shell across bare,
/// pre-connected, and manifest-loaded startup modes with zero database flags (spec §7.1, §8.1–§8.4).
/// </summary>
internal static class ReplCommandBuilder
{
    public static Command Build(GlobalCliOptions globalOptions, CliRuntimeContext runtime)
    {
        var manifestOption = new Option<string?>("--manifest")
        {
            Description = "Path to a JSONC Session Manifest to pre-load Target Servers and Tags (no DB Session or auto-polling).",
        };
        var hostOption = new Option<string?>("--host")
        {
            Description = "Target Modbus TCP server IP address or DNS hostname for pre-connected mode.",
        };
        var portOption = new Option<int>("--port")
        {
            Description = "Target Modbus TCP port.",
            DefaultValueFactory = static _ => 502,
        };
        var unitIdOption = new Option<int>("--unit-id")
        {
            Description = "Modbus Unit ID (0..255).",
            DefaultValueFactory = static _ => 1,
        };
        var timeoutMsOption = new Option<int>("--timeout-ms")
        {
            Description = "Per-transaction response timeout in milliseconds.",
            DefaultValueFactory = static _ => 2000,
        };
        var connectTimeoutMsOption = new Option<int>("--connect-timeout-ms")
        {
            Description = "TCP connect timeout in milliseconds.",
            DefaultValueFactory = static _ => 3000,
        };
        var clientIpOption = new Option<string?>("--client-ip")
        {
            Description = "Optional local IPv4/IPv6 literal to bind before connecting.",
        };
        var clientPortOption = new Option<int?>("--client-port")
        {
            Description = "Optional local TCP port (1..65535) to bind before connecting.",
        };
        var interFrameDelayMsOption = new Option<int>("--inter-frame-delay-ms")
        {
            Description = "Minimum quiet interval in milliseconds between consecutive transactions on an open Connection.",
            DefaultValueFactory = static _ => 0,
        };
        var tagsOption = new Option<string?>("--tags")
        {
            Description = "Path to a standalone Tag Mapping CSV to load in pre-connected mode.",
        };

        var command = new Command("repl", "Start the standalone interactive Modbus commissioning shell (no DB Session, no automatic background polling).")
        {
            manifestOption,
            hostOption,
            portOption,
            unitIdOption,
            timeoutMsOption,
            connectTimeoutMsOption,
            clientIpOption,
            clientPortOption,
            interFrameDelayMsOption,
            tagsOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var outputWriter = parseResult.InvocationConfiguration.Output;
            var errorWriter = parseResult.InvocationConfiguration.Error;
            var rawObsValues = globalOptions.GetObservabilityValues(parseResult);
            var fallbackRedactor = ObservabilityHost.CreateRedactor(runtime, rawObsValues.RawArgs);

            var manifestPath = parseResult.GetValue(manifestOption);
            var hostText = parseResult.GetValue(hostOption);
            var tagsPath = parseResult.GetValue(tagsOption);
            var hasManifest = !string.IsNullOrWhiteSpace(manifestPath);
            var hasHost = !string.IsNullOrWhiteSpace(hostText);
            var hasTags = !string.IsNullOrWhiteSpace(tagsPath);

            Option[] connectionOptions =
            [
                portOption,
                unitIdOption,
                timeoutMsOption,
                connectTimeoutMsOption,
                clientIpOption,
                clientPortOption,
                interFrameDelayMsOption,
            ];
            var hasExplicitConnOption = connectionOptions.Any(opt => CliParsingHelpers.IsExplicitlySet(parseResult, opt));

            if (hasManifest && (hasHost || hasTags || hasExplicitConnOption))
            {
                errorWriter.WriteLine("Error: --manifest cannot be combined with --host, --tags, or connection flags.");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            if (!hasManifest && !hasHost && (hasTags || hasExplicitConnOption))
            {
                errorWriter.WriteLine("Error: --tags and connection flags require --host <ip> (or use --manifest <path>).");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            SessionManifest? manifest = null;
            if (hasManifest)
            {
                var manifestResult = SessionManifestLoader.LoadFromFile(manifestPath!.Trim());
                if (!manifestResult.IsValid)
                {
                    errorWriter.WriteLine($"Error: {fallbackRedactor.Redact(CliParsingHelpers.FormatValidationErrors(manifestResult.Errors))}");
                    errorWriter.Flush();
                    return ExitCodes.ValidationError;
                }

                manifest = manifestResult.Manifest!;
            }

            var effectiveObsValues = manifest is null
                ? rawObsValues
                : rawObsValues with
                {
                    FileLogging = rawObsValues.NoFileLogging
                        ? rawObsValues.FileLogging
                        : rawObsValues.FileLogging ?? (manifest.FileLogging ? true : null),
                    LogMaxSizeMb = CliParsingHelpers.IsExplicitlySet(parseResult, globalOptions.LogMaxSizeMb)
                        ? rawObsValues.LogMaxSizeMb
                        : manifest.FileLoggingMaxFileSizeMb,
                    LogMaxFiles = CliParsingHelpers.IsExplicitlySet(parseResult, globalOptions.LogMaxFiles)
                        ? rawObsValues.LogMaxFiles
                        : manifest.FileLoggingMaxFiles,
                };

            if (!ObservabilityHost.TryCreate("repl", effectiveObsValues, runtime, errorWriter, out var observability, out var obsError))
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

            InteractiveConnectRequest? initialConnect = null;
            if (hasHost)
            {
                if (!CliParsingHelpers.TryBuildConnectionOptions(
                    hostText,
                    parseResult.GetValue(portOption),
                    parseResult.GetValue(unitIdOption),
                    parseResult.GetValue(timeoutMsOption),
                    parseResult.GetValue(connectTimeoutMsOption),
                    parseResult.GetValue(interFrameDelayMsOption),
                    parseResult.GetValue(clientIpOption),
                    parseResult.GetValue(clientPortOption),
                    out var connOptions,
                    out var unitId,
                    out var timeout,
                    out var connError))
                {
                    errorWriter.WriteLine($"Error: {obs.Redactor.Redact(connError)}");
                    errorWriter.Flush();
                    return ExitCodes.ValidationError;
                }

                IReadOnlyList<TagDefinition>? initialTags = null;
                if (hasTags)
                {
                    var csvResult = TagMappingCsvParser.LoadFromFile(tagsPath!.Trim(), ProtocolKind.ModbusTcp);
                    if (!csvResult.IsValid)
                    {
                        errorWriter.WriteLine($"Error: {obs.Redactor.Redact(CliParsingHelpers.FormatValidationErrors(csvResult.Errors))}");
                        errorWriter.Flush();
                        return ExitCodes.ValidationError;
                    }

                    initialTags = csvResult.Tags;
                }

                initialConnect = new InteractiveConnectRequest(connOptions!, unitId, timeout, ReadOnly: false, initialTags);
            }

            var noColor = parseResult.GetValue(globalOptions.NoColor);
            var stripAnsi = runtime.IsOutputRedirected || noColor || !string.IsNullOrEmpty(runtime.GetNoColorValue());
            var globalReadOnly = parseResult.GetValue(globalOptions.ReadOnly);

            await using var host = new StandaloneReplHost(
                runtime.Connector,
                runtime.TimeProvider,
                obs.DiagnosticsSink,
                obs.Telemetry,
                obs.CommandLogger,
                obs.Redactor,
                globalReadOnly);

            var initialExitCode = ExitCodes.Success;
            (bool Succeeded, string? Error)? startupResult = manifest is not null
                ? await host.LoadManifestAsync(manifest, ct).ConfigureAwait(false)
                : initialConnect is not null
                    ? await host.ConnectAsync(initialConnect, ct).ConfigureAwait(false)
                    : null;
            if (startupResult is { Succeeded: false, Error: { } connectError })
            {
                errorWriter.WriteLine($"Warning: Initial connection failed (target Offline): {obs.Redactor.Redact(connectError)}");
                errorWriter.Flush();
                initialExitCode = ExitCodes.TransportError;
            }

            var completionProvider = new ReplCompletionProvider(host);
            await using var lineReader = CreateLineReader(runtime, completionProvider);

            var engine = new InteractiveCommandEngine(
                host,
                obs,
                format,
                stripAnsi,
                outputWriter,
                errorWriter,
                runtime,
                initialExitCode);

            return await engine.RunAsync(lineReader, ct).ConfigureAwait(false);
        });

        return command;
    }

    private static IReplLineReader CreateLineReader(CliRuntimeContext runtime, IReplCompletionProvider completionProvider)
    {
        if (runtime.CreateReplLineReader is not null)
        {
            return runtime.CreateReplLineReader(completionProvider);
        }

        if (runtime.IsInputRedirected)
        {
            return new TextReaderReplLineReader(runtime.InputReader ?? Console.In);
        }

        return new PrettyPromptReplLineReader(completionProvider);
    }
}
