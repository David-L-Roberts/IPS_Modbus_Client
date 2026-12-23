using System.CommandLine;
using System.Globalization;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Builds and executes the raw-addressing <c>write</c> subcommand across FC <c>0x05</c>, <c>0x06</c>,
/// <c>0x0F</c>, <c>0x10</c>, and <c>0x16</c> with universal per-write <c>[y/N]</c> confirmation,
/// pre-flight safety ordering, inverse engineering scaling, and wire-exact <c>--verify</c> (spec §4.3–§4.5, §7.2–§7.5, §8.4).
/// </summary>
internal static class WriteCommandBuilder
{
    public static Command Build(GlobalCliOptions globalOptions, CliRuntimeContext runtime)
    {
        var manifestOption = new Option<string?>("--manifest")
        {
            Description = "Path to a JSONC Session Manifest for Tag-aware write (paired with --tag).",
        };
        var tagsOption = new Option<string?>("--tags")
        {
            Description = "Path to a standalone Tag Mapping CSV for Tag-aware write (paired with --host and --tag).",
        };
        var tagOption = new Option<string?>("--tag")
        {
            Description = "Tag Name (with --manifest) or Base Tag Name (with --tags) to write.",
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
            Description = "Explicit Modbus write function code override (5, 6, 15, 16, or 22). Must be paired with --addr.",
        };
        var addrOption = new Option<int?>("--addr")
        {
            Description = "0-based starting Modbus offset (0..65535). Must be paired with --fc.",
        };
        var addressOption = new Option<string?>("--address")
        {
            Description = "Canonical 0-based address (<HR|COIL>:<offset>[.<bit>]). Mutually exclusive with --fc/--addr.",
        };
        var valueOption = new Option<string[]>("--value")
        {
            Description = "Value to write in engineering units (or raw wire units with --raw). Repeat for multi-register/multi-coil writes.",
            AllowMultipleArgumentsPerToken = false,
            DefaultValueFactory = static _ => [],
        };
        var andMaskOption = new Option<string?>("--and-mask")
        {
            Description = "16-bit AND mask (0x... or 0..65535) for explicit raw FC 0x16 (--fc 22).",
        };
        var orMaskOption = new Option<string?>("--or-mask")
        {
            Description = "16-bit OR mask (0x... or 0..65535) for explicit raw FC 0x16 (--fc 22).",
        };
        var typeOption = new Option<string?>("--type")
        {
            Description = "Data type: BOOL, INT16, UINT16, INT32, UINT32, INT64, UINT64, FLOAT32, FLOAT64, HEX16, or HEX32 (defaults to UINT16 for registers, BOOL for coils/bits).",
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
        var rawOption = new Option<bool>("--raw")
        {
            Description = "Bypass linear scaling and write raw wire values directly.",
        };
        var forceMultipleWritesOption = new Option<bool>("--force-multiple-writes")
        {
            Description = "Use FC 0x0F/0x10 for auto-FC single-coil/single-register writes (does not override FC 0x16 or explicit --fc 5/--fc 6).",
        };
        var verifyOption = new Option<bool>("--verify")
        {
            Description = "Perform wire-exact read-back verification with zero tolerance after writing (exits 5 on mismatch).",
        };
        var verifyDelayMsOption = new Option<int>("--verify-delay-ms")
        {
            Description = "Delay in milliseconds before each --verify read-back attempt (>= 0).",
            DefaultValueFactory = static _ => 0,
        };
        var verifyRetriesOption = new Option<int>("--verify-retries")
        {
            Description = "Number of additional --verify read-back retries on mismatch or read error (>= 0).",
            DefaultValueFactory = static _ => 0,
        };
        var yesOption = new Option<bool>("--yes", "-y", "--force")
        {
            Description = "Skip the interactive [y/N] confirmation prompt on stderr for this write invocation.",
        };

        var command = new Command("write", "Execute a one-shot raw or Tag-aware Modbus TCP write with safety guardrails and optional --verify.")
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
            valueOption,
            andMaskOption,
            orMaskOption,
            typeOption,
            endianOption,
            scaleMultOption,
            scaleOffsetOption,
            rawOption,
            forceMultipleWritesOption,
            verifyOption,
            verifyDelayMsOption,
            verifyRetriesOption,
            yesOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var outputWriter = parseResult.InvocationConfiguration.Output;
            var errorWriter = parseResult.InvocationConfiguration.Error;
            var obsValues = globalOptions.GetObservabilityValues(parseResult);

            if (!ObservabilityHost.TryCreate("write", obsValues, runtime, errorWriter, out var observability, out var obsError))
            {
                var redactor = ObservabilityHost.CreateRedactor(runtime, obsValues.RawArgs);
                errorWriter.WriteLine($"Error: {redactor.Redact(obsError)}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            await using var obs = observability!;

            var rawHostPreview = parseResult.GetValue(hostOption);
            var manifestPreview = parseResult.GetValue(manifestOption);
            var targetPreview = !string.IsNullOrWhiteSpace(rawHostPreview)
                ? FormatTargetPreview(rawHostPreview, parseResult.GetValue(portOption))
                : !string.IsNullOrWhiteSpace(manifestPreview)
                    ? $"manifest:{manifestPreview.Trim()}"
                    : FormatTargetPreview(rawHostPreview, parseResult.GetValue(portOption));
            var addressPreview = parseResult.GetValue(addressOption)
                ?? parseResult.GetValue(tagOption)
                ?? (parseResult.GetValue(addrOption) is { } rawAddr ? rawAddr.ToString(CultureInfo.InvariantCulture) : "<unset>");
            var fcPreview = parseResult.GetValue(fcOption) is { } rawFc
                ? $"0x{rawFc.ToString("X2", CultureInfo.InvariantCulture)}"
                : "<auto>";

            // Pre-flight step 1: Global --read-only (before prompting or connecting)
            if (parseResult.GetValue(globalOptions.ReadOnly))
            {
                const string reason = "Write blocked by global --read-only policy.";
                IpsLogMessages.WriteBlocked(obs.CommandLogger, targetPreview, addressPreview, fcPreview, reason);
                errorWriter.WriteLine($"Error: {reason}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            // Pre-flight step 2 & 3: Inherently read-only areas/FCs + full argument/scaling/overflow validation
            if (!TryBuildRequest(
                parseResult,
                globalOptions,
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
                valueOption,
                andMaskOption,
                orMaskOption,
                typeOption,
                endianOption,
                scaleMultOption,
                scaleOffsetOption,
                rawOption,
                forceMultipleWritesOption,
                verifyOption,
                verifyDelayMsOption,
                verifyRetriesOption,
                out var request,
                out var format,
                out var noColor,
                out var isPolicyBlock,
                out var validationError))
            {
                var redactedError = obs.Redactor.Redact(validationError);
                if (isPolicyBlock)
                {
                    IpsLogMessages.WriteBlocked(obs.CommandLogger, targetPreview, addressPreview, fcPreview, redactedError);
                }
                else
                {
                    IpsLogMessages.CliValidationFailed(obs.CommandLogger, redactedError);
                }

                errorWriter.WriteLine($"Error: {redactedError}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            var req = request!;
            var effectiveAddressText = req.Address.ToString();
            var effectiveFcText = $"0x{((byte)req.EffectiveFunctionCode).ToString("X2", CultureInfo.InvariantCulture)}";

            // Pre-flight step 4: Universal per-write confirmation on stderr unless --yes/-y/--force
            var skipConfirm = parseResult.GetValue(yesOption);
            if (!skipConfirm)
            {
                if (runtime.IsInputRedirected)
                {
                    const string reason = "Interactive confirmation required, but stdin is redirected. Re-run with --yes (-y / --force) to confirm this write.";
                    IpsLogMessages.WriteBlocked(obs.CommandLogger, req.ConnectionOptions.TargetDisplay, effectiveAddressText, effectiveFcText, reason);
                    errorWriter.WriteLine($"Error: {reason}");
                    errorWriter.Flush();
                    return ExitCodes.ValidationError;
                }

                WriteRequestHelpers.WriteConfirmationPreview(errorWriter, req);
                var answer = (runtime.InputReader ?? TextReader.Null).ReadLine()?.Trim();
                if (!WriteRequestHelpers.IsConfirmed(answer))
                {
                    IpsLogMessages.WriteConfirmationDeclined(obs.CommandLogger, req.ConnectionOptions.TargetDisplay, effectiveAddressText, effectiveFcText);
                    errorWriter.WriteLine("Write cancelled.");
                    errorWriter.Flush();
                    return ExitCodes.ValidationError;
                }

                IpsLogMessages.WriteConfirmationOutcome(obs.CommandLogger, "accepted", req.ConnectionOptions.TargetDisplay, effectiveAddressText, effectiveFcText);
            }
            else
            {
                IpsLogMessages.WriteConfirmationOutcome(obs.CommandLogger, "bypassed", req.ConnectionOptions.TargetDisplay, effectiveAddressText, effectiveFcText);
            }

            RawWriteResult result;
            try
            {
                result = await RawWriteService.ExecuteAsync(
                    req,
                    runtime.Connector,
                    runtime.TimeProvider,
                    obs.DiagnosticsSink,
                    obs.Telemetry,
                    obs.CommandLogger,
                    obs.Redactor,
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return ExitCodes.Interrupted;
            }

            if (result.OutcomeKind != RawWriteOutcomeKind.PolicyBlocked)
            {
                var outputResult = result.ErrorMessage is null
                    ? result
                    : result with { ErrorMessage = obs.Redactor.Redact(result.ErrorMessage) };
                var stripAnsi = runtime.IsOutputRedirected || noColor || !string.IsNullOrEmpty(runtime.GetNoColorValue());
                WriteRequestHelpers.WriteOutput(outputWriter, outputResult, format, stripAnsi);
            }

            if (!result.Succeeded)
            {
                var redactedError = obs.Redactor.Redact(result.ErrorMessage ?? result.OutcomeKind.ToString());
                errorWriter.WriteLine($"Error: {redactedError}");
                errorWriter.Flush();
                return CliParsingHelpers.MapWriteFailureExitCode(result.OutcomeKind);
            }

            return ExitCodes.Success;
        });

        return command;
    }

    private static bool TryBuildRequest(
        ParseResult parseResult,
        GlobalCliOptions globalOptions,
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
        Option<string[]> valueOption,
        Option<string?> andMaskOption,
        Option<string?> orMaskOption,
        Option<string?> typeOption,
        Option<string> endianOption,
        Option<string> scaleMultOption,
        Option<string> scaleOffsetOption,
        Option<bool> rawOption,
        Option<bool> forceMultipleWritesOption,
        Option<bool> verifyOption,
        Option<int> verifyDelayMsOption,
        Option<int> verifyRetriesOption,
        out RawWriteRequest? request,
        out OutputFormat format,
        out bool noColor,
        out bool isPolicyBlock,
        out string? error)
    {
        request = null;
        format = OutputFormat.Table;
        noColor = parseResult.GetValue(globalOptions.NoColor);
        isPolicyBlock = false;

        var hasManifestOrTags = !string.IsNullOrWhiteSpace(parseResult.GetValue(manifestOption))
            || !string.IsNullOrWhiteSpace(parseResult.GetValue(tagsOption));
        if (hasManifestOrTags)
        {
            return TryBuildTagWriteRequest(
                parseResult,
                globalOptions,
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
                valueOption,
                andMaskOption,
                orMaskOption,
                typeOption,
                endianOption,
                scaleMultOption,
                scaleOffsetOption,
                rawOption,
                forceMultipleWritesOption,
                verifyOption,
                verifyDelayMsOption,
                verifyRetriesOption,
                out request,
                out format,
                out isPolicyBlock,
                out error);
        }

        if (!string.IsNullOrWhiteSpace(parseResult.GetValue(tagOption)))
        {
            error = "--tag requires either --manifest <path> or --tags <csv-path>.";
            return false;
        }

        var addressText = parseResult.GetValue(addressOption);
        var fcValue = parseResult.GetValue(fcOption);
        var addrValue = parseResult.GetValue(addrOption);

        // Pre-flight step 2: Inherently read-only areas (IR/DI) and read-only FCs (1..4) block before argument validation.
        if (!WriteRequestHelpers.TryResolveWriteTarget(
            addressText,
            fcValue,
            addrValue,
            out var address,
            out var explicitFc,
            out isPolicyBlock,
            out error))
        {
            return false;
        }

        // Pre-flight step 3: Output format, connection, verify, and scaling/value validation.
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

        return WriteRequestHelpers.TryBuildRawWriteRequest(
            connectionOptions!,
            unitId,
            timeout,
            address,
            explicitFc,
            parseResult.GetValue(valueOption) ?? [],
            parseResult.GetValue(andMaskOption),
            parseResult.GetValue(orMaskOption),
            parseResult.GetValue(typeOption),
            parseResult.GetValue(endianOption),
            parseResult.GetValue(scaleMultOption),
            parseResult.GetValue(scaleOffsetOption),
            parseResult.GetValue(rawOption),
            parseResult.GetValue(forceMultipleWritesOption),
            parseResult.GetValue(verifyOption),
            parseResult.GetValue(verifyDelayMsOption),
            parseResult.GetValue(verifyRetriesOption),
            out request,
            out error);
    }

    private static bool TryBuildTagWriteRequest(
        ParseResult parseResult,
        GlobalCliOptions globalOptions,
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
        Option<string[]> valueOption,
        Option<string?> andMaskOption,
        Option<string?> orMaskOption,
        Option<string?> typeOption,
        Option<string> endianOption,
        Option<string> scaleMultOption,
        Option<string> scaleOffsetOption,
        Option<bool> rawOption,
        Option<bool> forceMultipleWritesOption,
        Option<bool> verifyOption,
        Option<int> verifyDelayMsOption,
        Option<int> verifyRetriesOption,
        out RawWriteRequest? request,
        out OutputFormat format,
        out bool isPolicyBlock,
        out string? error)
    {
        request = null;
        format = OutputFormat.Table;
        isPolicyBlock = false;

        Option[] rawOptions =
        [
            fcOption,
            addrOption,
            addressOption,
            andMaskOption,
            orMaskOption,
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
            out var resolved,
            out error))
        {
            return false;
        }

        var target = resolved!;
        if (!target.ServerReadOnly
            && target.Tag.Access != TagAccess.Ro
            && target.Tag.Address.Area is not (ModbusArea.InputRegister or ModbusArea.DiscreteInput))
        {
            var formatText = parseResult.GetValue(globalOptions.Format);
            if (!CliParsingHelpers.TryParseOutputFormat(formatText, out format))
            {
                error = $"Invalid --format '{formatText}'. Expected table, json, ndjson, or csv.";
                return false;
            }
        }

        return WriteRequestHelpers.TryBuildTagWriteRequest(
            target,
            parseResult.GetValue(valueOption) ?? [],
            parseResult.GetValue(rawOption),
            parseResult.GetValue(forceMultipleWritesOption),
            parseResult.GetValue(verifyOption),
            parseResult.GetValue(verifyDelayMsOption),
            parseResult.GetValue(verifyRetriesOption),
            out request,
            out isPolicyBlock,
            out error);
    }

    private static string FormatTargetPreview(string? host, int port) =>
        string.IsNullOrWhiteSpace(host) ? "<unset>" : $"{host.Trim()}:{port.ToString(CultureInfo.InvariantCulture)}";
}
