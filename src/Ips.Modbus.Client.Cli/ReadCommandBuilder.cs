using System.CommandLine;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Builds and executes the raw-addressing <c>read</c> subcommand (spec §7.1–§7.5).
/// </summary>
internal static class ReadCommandBuilder
{
    public static Command Build(GlobalCliOptions globalOptions, CliRuntimeContext runtime)
    {
        var manifestOption = new Option<string?>("--manifest")
        {
            Description = "Path to a JSONC Session Manifest for Tag-aware read (paired with --tag).",
        };
        var tagsOption = new Option<string?>("--tags")
        {
            Description = "Path to a standalone Tag Mapping CSV for Tag-aware read (paired with --host and --tag).",
        };
        var tagOption = new Option<string?>("--tag")
        {
            Description = "Tag Name (with --manifest) or Base Tag Name (with --tags) to read.",
        };
        var hostOption = new Option<string?>("--host")
        {
            Description = "Target Modbus TCP server IP address or DNS hostname (required unless --manifest is specified).",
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
        var countOption = new Option<int?>("--count")
        {
            Description = "Raw Modbus quantity of coils/DIs or registers to read (defaults to one element's width; must be an exact multiple of --type's width).",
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

        var command = new Command("read", "Execute a one-shot raw or Tag-aware Modbus TCP read.")
        {
            manifestOption,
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
            countOption,
            typeOption,
            endianOption,
            scaleMultOption,
            scaleOffsetOption,
            outOption,
            outFormatOption,
            outOverwriteOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var outputWriter = parseResult.InvocationConfiguration.Output;
            var errorWriter = parseResult.InvocationConfiguration.Error;
            var obsValues = globalOptions.GetObservabilityValues(parseResult);

            if (!ObservabilityHost.TryCreate("read", obsValues, runtime, errorWriter, out var observability, out var obsError))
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
                manifestOption,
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
                countOption,
                typeOption,
                endianOption,
                scaleMultOption,
                scaleOffsetOption,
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

            RawReadResult result;
            try
            {
                result = await RawReadService.ExecuteAsync(
                    request!,
                    runtime.Connector,
                    runtime.TimeProvider,
                    obs.DiagnosticsSink,
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return ExitCodes.Interrupted;
            }

            if (!result.IsSuccess)
            {
                var redactedError = obs.Redactor.Redact(result.ErrorMessage ?? result.OutcomeKind.ToString());
                errorWriter.WriteLine($"Error: {redactedError}");
                errorWriter.Flush();
                return CliParsingHelpers.MapFailureExitCode(result.OutcomeKind);
            }

            var stripAnsi = runtime.IsOutputRedirected || noColor || !string.IsNullOrEmpty(runtime.GetNoColorValue());
            WriteOutput(outputWriter, result, format, stripAnsi);

            if (outHandle is not null)
            {
                try
                {
                    outHandle.WriteSamples(result.Items, flush: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    var redactedError = obs.Redactor.Redact(ex.Message);
                    IpsLogMessages.OutFileWriteFailed(obs.CommandLogger, outHandle.Path, redactedError);
                    errorWriter.WriteLine($"Error: Failed writing --out file '{outHandle.Path}': {redactedError}");
                    errorWriter.Flush();
                    return ExitCodes.UnexpectedError;
                }
            }

            return ExitCodes.Success;
        });

        return command;
    }

    private static void WriteOutput(TextWriter outputWriter, RawReadResult result, OutputFormat format, bool stripAnsi)
    {
        switch (format)
        {
            case OutputFormat.Table:
                TableReadOutputWriter.Write(outputWriter, result, stripAnsi);
                break;
            case OutputFormat.Json:
                JsonReadOutputWriter.WriteEnvelope(outputWriter, result);
                break;
            case OutputFormat.Ndjson:
                JsonReadOutputWriter.WriteNdjson(outputWriter, result);
                break;
            case OutputFormat.Csv:
                CsvReadOutputWriter.Write(outputWriter, result);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported output format.");
        }
    }

    private static bool TryBuildRequest(
        ParseResult parseResult,
        GlobalCliOptions globalOptions,
        CliRuntimeContext runtime,
        Option<string?> manifestOption,
        Option<string?> tagsOption,
        Option<string?> tagOption,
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
        Option<int?> countOption,
        Option<string?> typeOption,
        Option<string> endianOption,
        Option<string> scaleMultOption,
        Option<string> scaleOffsetOption,
        Option<string?> outOption,
        Option<string?> outFormatOption,
        Option<bool> outOverwriteOption,
        out RawReadRequest? request,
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

        var hasManifestOrTags = !string.IsNullOrWhiteSpace(parseResult.GetValue(manifestOption))
            || !string.IsNullOrWhiteSpace(parseResult.GetValue(tagsOption));
        if (hasManifestOrTags)
        {
            Option[] rawOptions =
            [
                fcOption,
                addrOption,
                addressOption,
                countOption,
                typeOption,
                endianOption,
                scaleMultOption,
                scaleOffsetOption,
            ];

            if (!CliParsingHelpers.TryResolveTagFromManifestOrCsv(
                parseResult,
                manifestOption,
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
                rawOptions,
                out var resolvedTag,
                out error))
            {
                return false;
            }

            var target = resolvedTag!;
            if (target.Tag.Access == TagAccess.Wo)
            {
                error = $"Tag '{target.TagName}' has Access=WO (write-only) and cannot be read.";
                return false;
            }

            var tagIsBit = target.Tag.Address.Area is ModbusArea.Coil or ModbusArea.DiscreteInput
                || target.Tag.Address.BitIndex is not null;
            var tagQuantity = tagIsBit ? (ushort)1 : RegisterWireCodec.GetRegisterWidth(target.Tag.DataType);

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

            request = new RawReadRequest(
                target.ConnectionOptions,
                target.UnitId,
                target.Tag.Address,
                tagQuantity,
                target.Tag.DataType,
                target.Tag.Endianness,
                target.Tag.Scale,
                target.Timeout,
                target.TagName,
                target.Tag.Units);
            error = null;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(parseResult.GetValue(tagOption)))
        {
            error = "--tag requires either --manifest <path> or --tags <csv-path>.";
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

        if (!CliParsingHelpers.TryParseRawReadAddressing(
            parseResult.GetValue(addressOption),
            parseResult.GetValue(fcOption),
            parseResult.GetValue(addrOption),
            parseResult.GetValue(typeOption),
            parseResult.GetValue(endianOption),
            parseResult.GetValue(scaleMultOption),
            parseResult.GetValue(scaleOffsetOption),
            parseResult.GetValue(countOption),
            out var rawSpec,
            out error))
        {
            return false;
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

        request = new RawReadRequest(
            connectionOptions!,
            unitId,
            rawSpec!.StartAddress,
            rawSpec.Quantity,
            rawSpec.DataType,
            rawSpec.Endianness,
            rawSpec.Scale,
            timeout);
        error = null;
        return true;
    }
}
