using System.CommandLine;
using Ips.Modbus.Client.Core.Bench;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Builds and executes the read-only <c>bench</c> latency and throughput benchmark subcommand (spec §7.1, §7.4–§7.6).
/// </summary>
internal static class BenchCommandBuilder
{
    public static Command Build(GlobalCliOptions globalOptions, CliRuntimeContext runtime)
    {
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
            Description = "Optional local TCP port (1..65535) to bind before connecting (incompatible with --concurrency > 1).",
        };
        var interFrameDelayMsOption = new Option<int>("--inter-frame-delay-ms")
        {
            Description = "Minimum quiet interval in milliseconds between consecutive transactions on an open Connection.",
            DefaultValueFactory = static _ => 0,
        };
        var fcOption = new Option<int>("--fc")
        {
            Description = "Read-only Modbus function code (1, 2, 3, or 4). Write function codes are rejected.",
            DefaultValueFactory = static _ => 3,
        };
        var addrOption = new Option<int>("--addr")
        {
            Description = "0-based starting Modbus offset (0..65535).",
            DefaultValueFactory = static _ => 0,
        };
        var blockSizeOption = new Option<int>("--block-size")
        {
            Description = "Number of registers (1..125) or coils/discrete inputs (1..2000) per read request.",
            DefaultValueFactory = static _ => 10,
        };
        var durationOption = new Option<string?>("--duration")
        {
            Description = "Benchmark duration with ms, s, or m suffix (e.g., 500ms, 10s, 2m). Default 10s when --count is omitted; mutually exclusive with --count.",
        };
        var countOption = new Option<long?>("--count")
        {
            Description = "Total measured read requests to execute. Mutually exclusive with --duration.",
        };
        var warmupOption = new Option<string>("--warmup")
        {
            Description = "Optional warmup request count or duration (e.g., 0, 50, 500ms, 2s) excluded from reported stats.",
            DefaultValueFactory = static _ => "0",
        };
        var concurrencyOption = new Option<int>("--concurrency")
        {
            Description = "Number of independent 1-in-flight TCP Connections to run in parallel.",
            DefaultValueFactory = static _ => 1,
        };
        var reconnectDelayMsOption = new Option<int>("--reconnect-delay-ms")
        {
            Description = "Delay in milliseconds before reconnecting after a timeout, transport, or protocol error.",
            DefaultValueFactory = static _ => 100,
        };
        var outOption = new Option<string?>("--out")
        {
            Description = "Write the final benchmark summary record to a file (.csv, .ndjson, .jsonl) after completion so disk I/O never skews latency.",
        };
        var outFormatOption = new Option<string?>("--out-format")
        {
            Description = "Override --out file format: csv or ndjson.",
        };
        var outOverwriteOption = new Option<bool>("--out-overwrite")
        {
            Description = "Truncate and overwrite --out instead of appending.",
        };

        var command = new Command("bench", "Run a read-only Modbus TCP latency and throughput benchmark against a single target.")
        {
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
            blockSizeOption,
            durationOption,
            countOption,
            warmupOption,
            concurrencyOption,
            reconnectDelayMsOption,
            outOption,
            outFormatOption,
            outOverwriteOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var outputWriter = parseResult.InvocationConfiguration.Output;
            var errorWriter = parseResult.InvocationConfiguration.Error;
            var obsValues = globalOptions.GetObservabilityValues(parseResult);

            if (!ObservabilityHost.TryCreate("bench", obsValues, runtime, errorWriter, out var observability, out var obsError))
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
                blockSizeOption,
                durationOption,
                countOption,
                warmupOption,
                concurrencyOption,
                reconnectDelayMsOption,
                outOption,
                outFormatOption,
                outOverwriteOption,
                out var request,
                out var format,
                out var noColor,
                out var outFile,
                out var validationError))
            {
                var redactedError = obs.Redactor.Redact(validationError);
                IpsLogMessages.CliValidationFailed(obs.CommandLogger, redactedError);
                errorWriter.WriteLine($"Error: {redactedError}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            using var outHandle = outFile;

            BenchResult result;
            try
            {
                result = await BenchRunner.ExecuteAsync(
                    request!,
                    runtime.Connector,
                    runtime.TimeProvider,
                    obs.DiagnosticsSink,
                    onReconnect: () => obs.Telemetry.RecordReconnect(request!.ConnectionOptions.TargetDisplay),
                    cancellationToken: ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return ExitCodes.Interrupted;
            }

            var stripAnsi = runtime.IsOutputRedirected || noColor || !string.IsNullOrEmpty(runtime.GetNoColorValue());
            WriteOutput(outputWriter, result, format, stripAnsi);

            if (outHandle is not null)
            {
                try
                {
                    outHandle.WriteBenchSummary(result);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    var redactedError = obs.Redactor.Redact($"Failed writing --out summary '{outHandle.Path}': {ex.Message}");
                    IpsLogMessages.CliUnexpectedError(obs.CommandLogger, redactedError);
                    errorWriter.WriteLine($"Error: {redactedError}");
                    errorWriter.Flush();
                    return ExitCodes.UnexpectedError;
                }
            }

            return MapBenchExitCode(result);
        });

        return command;
    }

    private static int MapBenchExitCode(BenchResult result)
    {
        if (result.Succeeded >= 1)
        {
            return ExitCodes.Success;
        }

        if (result.Failed > 0 && result.ModbusExceptions == result.Failed)
        {
            return ExitCodes.ProtocolError;
        }

        return ExitCodes.TransportError;
    }

    private static void WriteOutput(TextWriter outputWriter, BenchResult result, OutputFormat format, bool stripAnsi)
    {
        switch (format)
        {
            case OutputFormat.Table:
                TableBenchOutputWriter.Write(outputWriter, result, stripAnsi);
                break;
            case OutputFormat.Json:
            case OutputFormat.Ndjson:
                JsonBenchOutputWriter.Write(outputWriter, result);
                break;
            case OutputFormat.Csv:
                CsvBenchOutputWriter.Write(outputWriter, result);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported output format.");
        }
    }

    private static bool TryBuildRequest(
        ParseResult parseResult,
        GlobalCliOptions globalOptions,
        Option<string?> hostOption,
        Option<int> portOption,
        Option<int> unitIdOption,
        Option<int> timeoutMsOption,
        Option<int> connectTimeoutMsOption,
        Option<string?> clientIpOption,
        Option<int?> clientPortOption,
        Option<int> interFrameDelayMsOption,
        Option<int> fcOption,
        Option<int> addrOption,
        Option<int> blockSizeOption,
        Option<string?> durationOption,
        Option<long?> countOption,
        Option<string> warmupOption,
        Option<int> concurrencyOption,
        Option<int> reconnectDelayMsOption,
        Option<string?> outOption,
        Option<string?> outFormatOption,
        Option<bool> outOverwriteOption,
        out BenchRequest? request,
        out OutputFormat format,
        out bool noColor,
        out OutFileHandle? outFile,
        out string? error)
    {
        request = null;
        format = OutputFormat.Table;
        noColor = parseResult.GetValue(globalOptions.NoColor);
        outFile = null;

        var formatText = parseResult.GetValue(globalOptions.Format);
        if (!CliParsingHelpers.TryParseOutputFormat(formatText, out format))
        {
            error = $"Invalid --format '{formatText}'. Expected table, json, ndjson, or csv.";
            return false;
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

        var fcValue = parseResult.GetValue(fcOption);
        if (fcValue is < 0 or > 255 || !BenchRequest.IsReadFunctionCode((ModbusFunctionCode)fcValue))
        {
            error = $"bench is strictly read-only and rejects --fc {fcValue}. Allowed read function codes: 1, 2, 3, or 4.";
            return false;
        }

        var functionCode = (ModbusFunctionCode)fcValue;
        var addrValue = parseResult.GetValue(addrOption);
        if (addrValue is < 0 or > 65535)
        {
            error = $"--addr {addrValue} must be between 0 and 65535.";
            return false;
        }

        var blockSizeValue = parseResult.GetValue(blockSizeOption);
        var maxBlockSize = BenchRequest.GetMaxBlockSize(functionCode);
        if (blockSizeValue < 1 || blockSizeValue > maxBlockSize)
        {
            error = $"--block-size {blockSizeValue} for FC 0x{(byte)functionCode:X2} must be between 1 and {maxBlockSize}.";
            return false;
        }

        var durationText = parseResult.GetValue(durationOption);
        var countValue = parseResult.GetValue(countOption);
        var hasDuration = CliParsingHelpers.IsExplicitlySet(parseResult, durationOption) || !string.IsNullOrWhiteSpace(durationText);
        var hasCount = countValue is not null;

        if (hasDuration && hasCount)
        {
            error = "Specify either --duration OR --count, not both.";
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
        else if (!hasCount)
        {
            duration = TimeSpan.FromSeconds(10);
        }

        var warmupText = parseResult.GetValue(warmupOption);
        if (!BenchWarmup.TryParse(warmupText, out var warmup, out error))
        {
            return false;
        }

        var concurrency = parseResult.GetValue(concurrencyOption);
        var reconnectDelayMs = parseResult.GetValue(reconnectDelayMsOption);
        if (reconnectDelayMs < 0)
        {
            error = $"--reconnect-delay-ms {reconnectDelayMs} must be >= 0.";
            return false;
        }

        var candidateRequest = new BenchRequest(
            connectionOptions!,
            unitId,
            functionCode,
            (ushort)addrValue,
            (ushort)blockSizeValue,
            concurrency,
            duration,
            countValue,
            warmup,
            timeout,
            TimeSpan.FromMilliseconds(reconnectDelayMs));

        error = candidateRequest.Validate();
        if (error is not null)
        {
            return false;
        }

        var outPath = parseResult.GetValue(outOption);
        var outFormatText = parseResult.GetValue(outFormatOption);
        var outOverwrite = parseResult.GetValue(outOverwriteOption);
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            if (!OutFileHandle.TryOpen(outPath, outFormatText, outOverwrite, out outFile, out error))
            {
                return false;
            }
        }
        else if (!string.IsNullOrWhiteSpace(outFormatText))
        {
            error = "--out-format requires --out <path>.";
            return false;
        }

        request = candidateRequest;
        return true;
    }
}
