using System.CommandLine;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Bench;
using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Polling;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Builds and executes the ad-hoc continuous <c>poll</c> subcommand (spec §7.1–§7.5).
/// </summary>
internal static class PollCommandBuilder
{
    public static Command Build(GlobalCliOptions globalOptions, CliRuntimeContext runtime)
    {
        var tagsOption = new Option<string?>("--tags")
        {
            Description = "Path to a standalone Tag Mapping CSV (polls all readable ModbusTCP Tags coalesced, or only those specified with repeatable --tag).",
        };
        var tagOption = new Option<string[]>("--tag")
        {
            Description = "Repeatable Base Tag Name filter when used with --tags.",
            AllowMultipleArgumentsPerToken = false,
            DefaultValueFactory = static _ => [],
        };
        var hostOption = new Option<string?>("--host")
        {
            Description = "Target Modbus TCP server IP address or DNS hostname.",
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
        var fcOption = new Option<int?>("--fc")
        {
            Description = "Modbus read function code (1, 2, 3, or 4). Must be paired with --addr.",
        };
        var addrOption = new Option<int?>("--addr")
        {
            Description = "0-based starting Modbus offset (0..65535). Must be paired with --fc.",
        };
        var addressOption = new Option<string?>("--address")
        {
            Description = "Canonical 0-based address (<HR|IR|COIL|DI>:<offset>[.<bit>]). Mutually exclusive with --fc/--addr.",
        };
        var typeOption = new Option<string?>("--type")
        {
            Description = "Data type: BOOL, INT16, UINT16, INT32, UINT32, INT64, UINT64, FLOAT32, FLOAT64, HEX16, or HEX32 (defaults to UINT16 for registers, BOOL for coils/DIs/bits).",
        };
        var endianOption = new Option<string>("--endian")
        {
            Description = "Register byte/word order: ABCD, CDAB, BADC, or DCBA.",
            DefaultValueFactory = static _ => "ABCD",
        };
        var scaleMultOption = new Option<string>("--scale-mult")
        {
            Description = "Linear scale multiplier m in y = mx + c (finite, non-zero).",
            DefaultValueFactory = static _ => "1.0",
        };
        var scaleOffsetOption = new Option<string>("--scale-offset")
        {
            Description = "Linear scale offset c in y = mx + c (finite).",
            DefaultValueFactory = static _ => "0.0",
        };
        var intervalMsOption = new Option<int>("--interval-ms")
        {
            Description = "Fixed-rate poll interval in milliseconds (>= 1).",
            DefaultValueFactory = static _ => 1000,
        };
        var countOption = new Option<long?>("--count")
        {
            Description = "Stop after executing N poll cycles (mutually exclusive with --duration).",
        };
        var durationOption = new Option<string?>("--duration")
        {
            Description = "Stop after the specified duration (e.g., 500ms, 10s, 2m; mutually exclusive with --count).",
        };
        var onChangeOption = new Option<bool>("--on-change")
        {
            Description = "Emit only initial Good samples, value changes, and Good/Bad quality transitions.",
        };
        var liveOption = new Option<bool>("--live")
        {
            Description = "Render an in-place Spectre.Console live table on interactive TTYs (ignored when stdout is redirected or --on-change is set).",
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

        var command = new Command("poll", "Continuously poll a single Modbus TCP target (raw addressing or --tags CSV, no manifest/DB required).")
        {
            tagsOption,
            tagOption,
            hostOption,
            portOption,
            unitIdOption,
            timeoutMsOption,
            connectTimeoutMsOption,
            clientIpOption,
            clientPortOption,
            interFrameDelayMsOption,
            fcOption,
            addrOption,
            addressOption,
            typeOption,
            endianOption,
            scaleMultOption,
            scaleOffsetOption,
            intervalMsOption,
            countOption,
            durationOption,
            onChangeOption,
            liveOption,
            outOption,
            outFormatOption,
            outOverwriteOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var outputWriter = parseResult.InvocationConfiguration.Output;
            var errorWriter = parseResult.InvocationConfiguration.Error;
            var obsValues = globalOptions.GetObservabilityValues(parseResult);

            if (!ObservabilityHost.TryCreate("poll", obsValues, runtime, errorWriter, out var observability, out var obsError))
            {
                var redactor = ObservabilityHost.CreateRedactor(runtime, obsValues.RawArgs);
                errorWriter.WriteLine($"Error: {redactor.Redact(obsError)}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            await using var obs = observability!;

            if (!TryBuildRequest(
                parseResult,
                globalOptions,
                runtime,
                tagsOption,
                tagOption,
                hostOption,
                portOption,
                unitIdOption,
                timeoutMsOption,
                connectTimeoutMsOption,
                clientIpOption,
                clientPortOption,
                interFrameDelayMsOption,
                fcOption,
                addrOption,
                addressOption,
                typeOption,
                endianOption,
                scaleMultOption,
                scaleOffsetOption,
                intervalMsOption,
                countOption,
                durationOption,
                onChangeOption,
                liveOption,
                outOption,
                outFormatOption,
                outOverwriteOption,
                out var request,
                out var outFile,
                out var validationError))
            {
                var redactedError = obs.Redactor.Redact(validationError);
                IpsLogMessages.CliValidationFailed(obs.CommandLogger, redactedError);
                errorWriter.WriteLine($"Error: {redactedError}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            var req = request!;
            var isFinite = req.Options.MaxCycles is not null || req.Options.Duration is not null;
            var stripAnsi = runtime.IsOutputRedirected || req.NoColor || !string.IsNullOrEmpty(runtime.GetNoColorValue());
            var writer = PollOutputWriterFactory.Create(
                outputWriter,
                req.Format,
                req.IsTagMode,
                stripAnsi,
                req.Live,
                runtime.IsOutputRedirected,
                req.Options.OnChangeOnly);

            await using var poller = new TargetPoller(
                req.Tags,
                req.Options,
                runtime.Connector,
                runtime.TimeProvider,
                obs.DiagnosticsSink,
                obs.Telemetry,
                obs.CommandLogger);
            obs.Telemetry.SetConnectionsOnlineObserver(() => poller.IsOnline ? 1 : 0);

            using var outHandle = outFile;
            using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var outWriteFailed = false;

            try
            {
                await writer.ExecuteAsync(
                    (stdoutCallback, token) => poller.RunAsync(
                        async cycle =>
                        {
                            await stdoutCallback(cycle).ConfigureAwait(false);
                            if (outHandle is not null)
                            {
                                try
                                {
                                    outHandle.WriteSamples(cycle.Samples, flush: true);
                                }
                                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                                {
                                    outWriteFailed = true;
                                    var redactedError = obs.Redactor.Redact(ex.Message);
                                    IpsLogMessages.OutFileWriteFailed(obs.CommandLogger, outHandle.Path, redactedError);
                                    errorWriter.WriteLine($"Error: Failed writing --out file '{outHandle.Path}': {redactedError}");
                                    errorWriter.Flush();
                                    TryFlushAndDisposeBestEffort(outHandle);
                                    await pollCts.CancelAsync().ConfigureAwait(false);
                                }
                            }
                        },
                        token),
                    pollCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (outWriteFailed)
            {
                return ExitCodes.UnexpectedError;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Spec §7.5: clean SIGINT/SIGTERM of indefinite poll exits 0; interrupted finite poll exits 130.
                return isFinite ? ExitCodes.Interrupted : ExitCodes.Success;
            }

            return outWriteFailed ? ExitCodes.UnexpectedError : ExitCodes.Success;
        });

        return command;
    }

    private static void TryFlushAndDisposeBestEffort(OutFileHandle handle)
    {
        try
        {
            handle.Flush();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
        }

        try
        {
            handle.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
        }
    }

    private static bool TryBuildRequest(
        ParseResult parseResult,
        GlobalCliOptions globalOptions,
        CliRuntimeContext runtime,
        Option<string?> tagsOption,
        Option<string[]> tagOption,
        Option<string?> hostOption,
        Option<int> portOption,
        Option<int> unitIdOption,
        Option<int> timeoutMsOption,
        Option<int> connectTimeoutMsOption,
        Option<string?> clientIpOption,
        Option<int?> clientPortOption,
        Option<int> interFrameDelayMsOption,
        Option<int?> fcOption,
        Option<int?> addrOption,
        Option<string?> addressOption,
        Option<string?> typeOption,
        Option<string> endianOption,
        Option<string> scaleMultOption,
        Option<string> scaleOffsetOption,
        Option<int> intervalMsOption,
        Option<long?> countOption,
        Option<string?> durationOption,
        Option<bool> onChangeOption,
        Option<bool> liveOption,
        Option<string?> outOption,
        Option<string?> outFormatOption,
        Option<bool> outOverwriteOption,
        out PollCliRequest? request,
        out OutFileHandle? outFile,
        out string? error)
    {
        request = null;
        outFile = null;

        var formatText = parseResult.GetValue(globalOptions.Format);
        if (!CliParsingHelpers.TryParseOutputFormat(formatText, out var format))
        {
            error = $"Invalid --format '{formatText}'. Expected table, json, ndjson, or csv.";
            return false;
        }

        var intervalMs = parseResult.GetValue(intervalMsOption);
        if (intervalMs < 1)
        {
            error = $"--interval-ms {intervalMs} must be >= 1.";
            return false;
        }

        var countValue = parseResult.GetValue(countOption);
        var durationText = parseResult.GetValue(durationOption);
        var hasDuration = CliParsingHelpers.IsExplicitlySet(parseResult, durationOption) || !string.IsNullOrWhiteSpace(durationText);
        var hasCount = countValue is not null;

        if (hasDuration && hasCount)
        {
            error = "Specify either --duration OR --count, not both.";
            return false;
        }

        if (hasCount && countValue!.Value < 1)
        {
            error = $"--count {countValue.Value} must be >= 1.";
            return false;
        }

        TimeSpan? duration = null;
        if (hasDuration)
        {
            if (!BenchDurationParser.TryParseDuration(durationText, out var parsedDuration, out error))
            {
                return false;
            }

            duration = parsedDuration;
        }

        if (!CliParsingHelpers.TryBuildConnectionOptions(
            parseResult.GetValue(hostOption),
            parseResult.GetValue(portOption),
            parseResult.GetValue(unitIdOption),
            parseResult.GetValue(timeoutMsOption),
            parseResult.GetValue(connectTimeoutMsOption),
            parseResult.GetValue(interFrameDelayMsOption),
            parseResult.GetValue(clientIpOption),
            parseResult.GetValue(clientPortOption),
            out var connectionOptions,
            out var unitId,
            out var timeout,
            out error))
        {
            return false;
        }

        var tagsPath = parseResult.GetValue(tagsOption);
        var tagNames = parseResult.GetValue(tagOption) ?? [];
        var hasTagsCsv = !string.IsNullOrWhiteSpace(tagsPath);

        List<PollTagSpec> pollTags;
        bool isTagMode;

        if (hasTagsCsv)
        {
            Option[] rawOptions =
            [
                fcOption,
                addrOption,
                addressOption,
                typeOption,
                endianOption,
                scaleMultOption,
                scaleOffsetOption,
            ];
            foreach (var rawOpt in rawOptions)
            {
                if (CliParsingHelpers.IsExplicitlySet(parseResult, rawOpt))
                {
                    error = $"Option '{rawOpt.Name}' cannot be combined with --tags.";
                    return false;
                }
            }

            var csvResult = TagMappingCsvParser.LoadFromFile(tagsPath!.Trim(), ProtocolKind.ModbusTcp);
            if (!csvResult.IsValid)
            {
                error = CliParsingHelpers.FormatValidationErrors(csvResult.Errors);
                return false;
            }

            if (tagNames.Length > 0)
            {
                pollTags = [];
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var rawName in tagNames)
                {
                    var trimmed = rawName?.Trim();
                    if (string.IsNullOrEmpty(trimmed))
                    {
                        error = "--tag value cannot be empty.";
                        return false;
                    }

                    var match = csvResult.Tags.FirstOrDefault(
                        t => string.Equals(t.BaseTagName, trimmed, StringComparison.OrdinalIgnoreCase));
                    if (match is null)
                    {
                        error = $"ModbusTCP Tag '{trimmed}' was not found in '{csvResult.SourceFile}'.";
                        return false;
                    }

                    if (match.Access == TagAccess.Wo)
                    {
                        error = $"Tag '{match.BaseTagName}' has Access=WO (write-only) and cannot be polled.";
                        return false;
                    }

                    if (seen.Add(match.BaseTagName))
                    {
                        pollTags.Add(PollTagSpec.FromTagDefinition(match));
                    }
                }
            }
            else
            {
                pollTags = csvResult.Tags
                    .Where(static t => t.Access != TagAccess.Wo)
                    .Select(static t => PollTagSpec.FromTagDefinition(t))
                    .ToList();

                if (pollTags.Count == 0)
                {
                    error = $"No readable (RO/RW) ModbusTCP Tags were found in '{csvResult.SourceFile}'.";
                    return false;
                }
            }

            isTagMode = true;
        }
        else
        {
            if (tagNames.Length > 0)
            {
                error = "--tag requires --tags <csv-path>.";
                return false;
            }

            if (!CliParsingHelpers.TryParseRawReadAddressing(
                parseResult.GetValue(addressOption),
                parseResult.GetValue(fcOption),
                parseResult.GetValue(addrOption),
                parseResult.GetValue(typeOption),
                parseResult.GetValue(endianOption),
                parseResult.GetValue(scaleMultOption),
                parseResult.GetValue(scaleOffsetOption),
                requestedCount: null,
                out var rawSpec,
                out error))
            {
                return false;
            }

            pollTags =
            [
                new PollTagSpec(
                    TagName: null,
                    rawSpec!.StartAddress,
                    TagAccess.Ro,
                    rawSpec.DataType,
                    rawSpec.Endianness,
                    rawSpec.Scale,
                    Units: null,
                    PollMultiplier: 1),
            ];
            isTagMode = false;
        }

        if (!CliParsingHelpers.TryOpenOptionalOutFile(
            runtime,
            parseResult.GetValue(outOption),
            parseResult.GetValue(outFormatOption),
            parseResult.GetValue(outOverwriteOption),
            out outFile,
            out error))
        {
            return false;
        }

        var pollerOptions = new TargetPollerOptions(
            connectionOptions!,
            unitId,
            TimeSpan.FromMilliseconds(intervalMs),
            timeout,
            TargetServerDefaults.PollRetries,
            TimeSpan.FromMilliseconds(TargetServerDefaults.ReconnectDelayMs),
            new CoalescingOptions(),
            parseResult.GetValue(onChangeOption),
            countValue,
            duration);

        request = new PollCliRequest(
            pollTags,
            pollerOptions,
            format,
            parseResult.GetValue(globalOptions.NoColor),
            parseResult.GetValue(liveOption),
            isTagMode);
        error = null;
        return true;
    }

    private sealed record PollCliRequest(
        IReadOnlyList<PollTagSpec> Tags,
        TargetPollerOptions Options,
        OutputFormat Format,
        bool NoColor,
        bool Live,
        bool IsTagMode);
}
