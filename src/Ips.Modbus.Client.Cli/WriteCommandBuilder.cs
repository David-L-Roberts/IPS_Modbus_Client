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

                WriteConfirmationPreview(errorWriter, req);
                var answer = (runtime.InputReader ?? TextReader.Null).ReadLine()?.Trim();
                if (!string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase))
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
                WriteOutput(outputWriter, outputResult, format, stripAnsi);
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

    private static void WriteConfirmationPreview(TextWriter errorWriter, RawWriteRequest request)
    {
        var fcText = $"0x{((byte)request.EffectiveFunctionCode).ToString("X2", CultureInfo.InvariantCulture)}";
        var isScaled = !request.RawBypass
            && request.OperationKind == RawWriteOperationKind.Register
            && !request.Scale.IsIdentity;

        errorWriter.WriteLine($"Target:    {request.ConnectionOptions.TargetDisplay} (Unit ID {request.UnitId.ToString(CultureInfo.InvariantCulture)})");
        if (request.Tag is not null)
        {
            errorWriter.WriteLine($"Tag:       {request.Tag}");
        }

        errorWriter.WriteLine($"Address:   {request.Address} (FC {fcText})");
        if (request.RequestedMaskText is not null)
        {
            errorWriter.WriteLine($"Mask:      {request.RequestedMaskText}");
        }
        else if (request.RequestedValues is { Count: > 0 })
        {
            var valueLabel = isScaled ? "Value (eng)" : "Value";
            var unitSuffix = !request.RawBypass && !string.IsNullOrEmpty(request.Units) ? $" {request.Units}" : string.Empty;
            errorWriter.WriteLine($"{valueLabel,-10} {CliOutputFormatting.FormatValueList(request.RequestedValues)}{unitSuffix}");
        }

        errorWriter.WriteLine($"Raw Hex:   {request.RawHex}");
        errorWriter.Write("Proceed with write? [y/N]: ");
        errorWriter.Flush();
    }

    private static void WriteOutput(TextWriter outputWriter, RawWriteResult result, OutputFormat format, bool stripAnsi)
    {
        switch (format)
        {
            case OutputFormat.Table:
                TableWriteOutputWriter.Write(outputWriter, result, stripAnsi);
                break;
            case OutputFormat.Json:
            case OutputFormat.Ndjson:
                JsonWriteOutputWriter.Write(outputWriter, result);
                break;
            case OutputFormat.Csv:
                CsvWriteOutputWriter.Write(outputWriter, result);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported output format.");
        }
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
        if (!TryResolveWriteTarget(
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

        var verify = parseResult.GetValue(verifyOption);
        var verifyDelayMs = parseResult.GetValue(verifyDelayMsOption);
        var verifyRetries = parseResult.GetValue(verifyRetriesOption);
        if (verifyDelayMs < 0)
        {
            error = $"--verify-delay-ms {verifyDelayMs} must be >= 0.";
            return false;
        }

        if (verifyRetries < 0)
        {
            error = $"--verify-retries {verifyRetries} must be >= 0.";
            return false;
        }

        var forceMultipleWrites = parseResult.GetValue(forceMultipleWritesOption);
        var rawBypass = parseResult.GetValue(rawOption);
        var values = parseResult.GetValue(valueOption) ?? [];
        var andMaskText = parseResult.GetValue(andMaskOption);
        var orMaskText = parseResult.GetValue(orMaskOption);
        var hasMasks = !string.IsNullOrWhiteSpace(andMaskText) || !string.IsNullOrWhiteSpace(orMaskText);

        if (!LinearScale.TryParse(
            parseResult.GetValue(scaleMultOption),
            parseResult.GetValue(scaleOffsetOption),
            out var scale,
            out error))
        {
            return false;
        }

        // Case A: Explicit raw FC 0x16 (--fc 22 --addr <addr> --and-mask <mask> --or-mask <mask>)
        if (explicitFc == ModbusFunctionCode.MaskWriteRegister)
        {
            if (!rawBypass)
            {
                var scaleError = scale.ValidateForDataType(TagDataType.Hex16);
                if (scaleError is not null)
                {
                    error = scaleError;
                    return false;
                }
            }

            if (values.Length > 0)
            {
                error = "Raw --fc 22 uses --and-mask and --or-mask; do not specify --value.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(andMaskText) || string.IsNullOrWhiteSpace(orMaskText))
            {
                error = "Both --and-mask and --or-mask are required with --fc 22.";
                return false;
            }

            if (!ModbusValueEncoder.TryParseUInt16Mask(andMaskText, out var andMask, out var andErr))
            {
                error = $"Invalid --and-mask: {andErr}";
                return false;
            }

            if (!ModbusValueEncoder.TryParseUInt16Mask(orMaskText, out var orMask, out var orErr))
            {
                error = $"Invalid --or-mask: {orErr}";
                return false;
            }

            var maskText = RegisterWireCodec.FormatMaskWriteRawHex(andMask, orMask);
            request = new RawWriteRequest(
                connectionOptions!,
                unitId,
                address,
                RawWriteOperationKind.MaskRegister,
                ModbusFunctionCode.MaskWriteRegister,
                ModbusFunctionCode.MaskWriteRegister,
                TagDataType.Hex16,
                RegisterEndianness.Abcd,
                LinearScale.Identity,
                rawBypass,
                forceMultipleWrites,
                ReadOnly: false,
                timeout,
                verify,
                TimeSpan.FromMilliseconds(verifyDelayMs),
                verifyRetries,
                Coils: null,
                Registers: null,
                AndMask: andMask,
                OrMask: orMask,
                RequestedValues: null,
                RequestedMaskText: maskText,
                RawHex: maskText);
            error = null;
            return true;
        }

        if (hasMasks)
        {
            error = "--and-mask and --or-mask can only be used with --fc 22.";
            return false;
        }

        if (values.Length == 0)
        {
            error = "At least one --value is required.";
            return false;
        }

        var isCoil = address.Area == ModbusArea.Coil;
        var isBitIndexed = address.BitIndex is not null;

        var typeText = parseResult.GetValue(typeOption);
        TagDataType dataType;
        if (string.IsNullOrWhiteSpace(typeText))
        {
            dataType = isCoil || isBitIndexed ? TagDataType.Bool : TagDataType.UInt16;
        }
        else if (!CliParsingHelpers.TryParseDataType(typeText, out dataType))
        {
            error = $"Invalid --type '{typeText}'. Expected BOOL, INT16, UINT16, INT32, UINT32, INT64, UINT64, FLOAT32, FLOAT64, HEX16, or HEX32.";
            return false;
        }

        if ((isCoil || isBitIndexed) && dataType != TagDataType.Bool)
        {
            error = $"Address '{address}' requires --type BOOL, not {dataType}.";
            return false;
        }

        var endianText = parseResult.GetValue(endianOption);
        if (!CliParsingHelpers.TryParseEndianness(endianText, out var endianness))
        {
            error = $"Invalid --endian '{endianText}'. Expected ABCD, CDAB, BADC, or DCBA.";
            return false;
        }

        if (isBitIndexed && endianness is RegisterEndianness.Badc or RegisterEndianness.Dcba)
        {
            error = $"Bit-indexed address '{address}' does not allow byte-swapped --endian {endianText}. Use ABCD or CDAB.";
            return false;
        }

        if (!rawBypass)
        {
            var scaleError = scale.ValidateForDataType(dataType);
            if (scaleError is not null)
            {
                error = scaleError;
                return false;
            }
        }

        // Case B: Atomic register-bit write (HR:<addr>.<bit> --value <bool>) via FC 0x16
        if (isBitIndexed)
        {
            if (values.Length != 1)
            {
                error = $"Bit-indexed write '{address}' requires exactly one --value (got {values.Length}).";
                return false;
            }

            if (!ModbusValueEncoder.TryEncodeBool(values[0], out var bitValue, out error))
            {
                return false;
            }

            var (andMask, orMask) = RegisterWireCodec.ComputeBitWriteMasks(address.BitIndex!.Value, bitValue);
            request = new RawWriteRequest(
                connectionOptions!,
                unitId,
                address,
                RawWriteOperationKind.RegisterBit,
                ModbusFunctionCode.MaskWriteRegister,
                ModbusFunctionCode.MaskWriteRegister,
                TagDataType.Bool,
                endianness,
                LinearScale.Identity,
                rawBypass,
                forceMultipleWrites,
                ReadOnly: false,
                timeout,
                verify,
                TimeSpan.FromMilliseconds(verifyDelayMs),
                verifyRetries,
                Coils: null,
                Registers: null,
                AndMask: andMask,
                OrMask: orMask,
                RequestedValues: [DecodedModbusValue.FromBool(bitValue)],
                RequestedMaskText: null,
                RawHex: RegisterWireCodec.FormatMaskWriteRawHex(andMask, orMask));
            error = null;
            return true;
        }

        // Case C: Coil write (FC 0x05 or FC 0x0F)
        if (isCoil)
        {
            if (explicitFc is ModbusFunctionCode.WriteSingleRegister or ModbusFunctionCode.WriteMultipleRegisters)
            {
                error = $"Write function code 0x{(byte)explicitFc:X2} is for holding registers, not {address}.";
                return false;
            }

            if (explicitFc == ModbusFunctionCode.WriteSingleCoil && values.Length != 1)
            {
                error = $"FC 0x05 (Write Single Coil) accepts exactly one --value (got {values.Length}). Use FC 0x0F for multiple coils.";
                return false;
            }

            if (values.Length > ModbusPduCodec.MaxWriteBitQuantity)
            {
                error = $"Coil write quantity {values.Length} exceeds Modbus limit of {ModbusPduCodec.MaxWriteBitQuantity}.";
                return false;
            }

            if (address.Offset + values.Length > ModbusPduCodec.AddressSpaceSize)
            {
                error = $"Address range [{address.Offset}, {address.Offset + values.Length - 1}] exceeds Modbus address space (0..65535).";
                return false;
            }

            var coils = new bool[values.Length];
            var requested = new DecodedModbusValue[values.Length];
            for (var i = 0; i < values.Length; i++)
            {
                if (!ModbusValueEncoder.TryEncodeBool(values[i], out coils[i], out error))
                {
                    return false;
                }

                requested[i] = DecodedModbusValue.FromBool(coils[i]);
            }

            var effectiveFc = explicitFc
                ?? (coils.Length > 1 || forceMultipleWrites
                    ? ModbusFunctionCode.WriteMultipleCoils
                    : ModbusFunctionCode.WriteSingleCoil);
            var rawHex = effectiveFc == ModbusFunctionCode.WriteSingleCoil
                ? RegisterWireCodec.FormatWriteSingleCoilRawHex(coils[0])
                : RegisterWireCodec.FormatWriteMultipleCoilsRawHex(coils);

            request = new RawWriteRequest(
                connectionOptions!,
                unitId,
                address,
                RawWriteOperationKind.Coil,
                explicitFc,
                effectiveFc,
                TagDataType.Bool,
                RegisterEndianness.Abcd,
                LinearScale.Identity,
                rawBypass,
                forceMultipleWrites,
                ReadOnly: false,
                timeout,
                verify,
                TimeSpan.FromMilliseconds(verifyDelayMs),
                verifyRetries,
                Coils: coils,
                Registers: null,
                AndMask: null,
                OrMask: null,
                RequestedValues: requested,
                RequestedMaskText: null,
                RawHex: rawHex);
            error = null;
            return true;
        }

        // Case D: Holding register write (FC 0x06 or FC 0x10)
        if (explicitFc is ModbusFunctionCode.WriteSingleCoil or ModbusFunctionCode.WriteMultipleCoils)
        {
            error = $"Write function code 0x{(byte)explicitFc:X2} is for coils, not {address}.";
            return false;
        }

        var elementWidth = RegisterWireCodec.GetRegisterWidth(dataType);
        var totalRegisters = values.Length * elementWidth;

        if (explicitFc == ModbusFunctionCode.WriteSingleRegister && totalRegisters != 1)
        {
            error = $"FC 0x06 (Write Single Register) writes exactly 1 register (got {totalRegisters} for {values.Length} value(s) of {RawReadService.ToCanonicalDataTypeToken(dataType)}). Use FC 0x10 for multiple registers.";
            return false;
        }

        if (totalRegisters > ModbusPduCodec.MaxWriteRegisterQuantity)
        {
            error = $"Register write quantity {totalRegisters} exceeds Modbus limit of {ModbusPduCodec.MaxWriteRegisterQuantity}.";
            return false;
        }

        if (address.Offset + totalRegisters > ModbusPduCodec.AddressSpaceSize)
        {
            error = $"Address range [{address.Offset}, {address.Offset + totalRegisters - 1}] exceeds Modbus address space (0..65535).";
            return false;
        }

        var allRegisters = new ushort[totalRegisters];
        var requestedValues = new DecodedModbusValue[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            if (!ModbusValueEncoder.TryEncodeRegisterValue(
                values[i],
                dataType,
                endianness,
                scale,
                rawBypass,
                out var elementRegisters,
                out var requestedValue,
                out error))
            {
                return false;
            }

            elementRegisters.CopyTo(allRegisters, i * elementWidth);
            requestedValues[i] = requestedValue;
        }

        var effectiveRegFc = explicitFc
            ?? (allRegisters.Length > 1 || forceMultipleWrites
                ? ModbusFunctionCode.WriteMultipleRegisters
                : ModbusFunctionCode.WriteSingleRegister);

        request = new RawWriteRequest(
            connectionOptions!,
            unitId,
            address,
            RawWriteOperationKind.Register,
            explicitFc,
            effectiveRegFc,
            dataType,
            endianness,
            scale,
            rawBypass,
            forceMultipleWrites,
            ReadOnly: false,
            timeout,
            verify,
            TimeSpan.FromMilliseconds(verifyDelayMs),
            verifyRetries,
            Coils: null,
            Registers: allRegisters,
            AndMask: null,
            OrMask: null,
            RequestedValues: requestedValues,
            RequestedMaskText: null,
            RawHex: RegisterWireCodec.FormatRawHex(allRegisters));
        error = null;
        return true;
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
        var tag = target.Tag;

        // Pre-flight step 2: Target Server read_only: true blocks all writes.
        if (target.ServerReadOnly)
        {
            isPolicyBlock = true;
            error = $"Write blocked: Target Server for Tag '{target.TagName}' is configured with read_only: true.";
            return false;
        }

        // Pre-flight step 3: CSV Access = RO or inherently read-only area (IR/DI).
        if (tag.Access == TagAccess.Ro || tag.Address.Area is ModbusArea.InputRegister or ModbusArea.DiscreteInput)
        {
            isPolicyBlock = true;
            error = $"Write blocked: Tag '{target.TagName}' ({tag.Address}) is read-only (Access={tag.Access.ToString().ToUpperInvariant()}).";
            return false;
        }

        // Pre-flight step 4: Format, verify, WO+verify, and value/scaling validation.
        var formatText = parseResult.GetValue(globalOptions.Format);
        if (!CliParsingHelpers.TryParseOutputFormat(formatText, out format))
        {
            error = $"Invalid --format '{formatText}'. Expected table, json, ndjson, or csv.";
            return false;
        }

        var verify = parseResult.GetValue(verifyOption);
        var verifyDelayMs = parseResult.GetValue(verifyDelayMsOption);
        var verifyRetries = parseResult.GetValue(verifyRetriesOption);
        if (verifyDelayMs < 0)
        {
            error = $"--verify-delay-ms {verifyDelayMs} must be >= 0.";
            return false;
        }

        if (verifyRetries < 0)
        {
            error = $"--verify-retries {verifyRetries} must be >= 0.";
            return false;
        }

        if (tag.Access == TagAccess.Wo && verify)
        {
            isPolicyBlock = true;
            error = $"Cannot use --verify on write-only Tag '{target.TagName}' (Access=WO).";
            return false;
        }

        var values = parseResult.GetValue(valueOption) ?? [];
        if (values.Length != 1)
        {
            error = $"Tag write '{target.TagName}' requires exactly one --value (got {values.Length}).";
            return false;
        }

        var rawBypass = parseResult.GetValue(rawOption);
        var forceMultipleWrites = target.ServerForceMultipleWrites || parseResult.GetValue(forceMultipleWritesOption);

        if (tag.Address.BitIndex is { } bitIndex)
        {
            if (!ModbusValueEncoder.TryEncodeBool(values[0], out var bitValue, out error))
            {
                return false;
            }

            var (andMask, orMask) = RegisterWireCodec.ComputeBitWriteMasks(bitIndex, bitValue);
            request = new RawWriteRequest(
                target.ConnectionOptions,
                target.UnitId,
                tag.Address,
                RawWriteOperationKind.RegisterBit,
                ModbusFunctionCode.MaskWriteRegister,
                ModbusFunctionCode.MaskWriteRegister,
                TagDataType.Bool,
                tag.Endianness,
                LinearScale.Identity,
                rawBypass,
                forceMultipleWrites,
                ReadOnly: false,
                target.Timeout,
                verify,
                TimeSpan.FromMilliseconds(verifyDelayMs),
                verifyRetries,
                Coils: null,
                Registers: null,
                AndMask: andMask,
                OrMask: orMask,
                RequestedValues: [DecodedModbusValue.FromBool(bitValue)],
                RequestedMaskText: null,
                RawHex: RegisterWireCodec.FormatMaskWriteRawHex(andMask, orMask),
                Tag: target.TagName,
                Units: tag.Units);
            error = null;
            return true;
        }

        if (tag.Address.Area == ModbusArea.Coil)
        {
            if (!ModbusValueEncoder.TryEncodeBool(values[0], out var coilValue, out error))
            {
                return false;
            }

            var effectiveCoilFc = forceMultipleWrites
                ? ModbusFunctionCode.WriteMultipleCoils
                : ModbusFunctionCode.WriteSingleCoil;
            var rawHex = effectiveCoilFc == ModbusFunctionCode.WriteSingleCoil
                ? RegisterWireCodec.FormatWriteSingleCoilRawHex(coilValue)
                : RegisterWireCodec.FormatWriteMultipleCoilsRawHex([coilValue]);

            request = new RawWriteRequest(
                target.ConnectionOptions,
                target.UnitId,
                tag.Address,
                RawWriteOperationKind.Coil,
                ExplicitFunctionCode: null,
                effectiveCoilFc,
                TagDataType.Bool,
                RegisterEndianness.Abcd,
                LinearScale.Identity,
                rawBypass,
                forceMultipleWrites,
                ReadOnly: false,
                target.Timeout,
                verify,
                TimeSpan.FromMilliseconds(verifyDelayMs),
                verifyRetries,
                Coils: [coilValue],
                Registers: null,
                AndMask: null,
                OrMask: null,
                RequestedValues: [DecodedModbusValue.FromBool(coilValue)],
                RequestedMaskText: null,
                RawHex: rawHex,
                Tag: target.TagName,
                Units: tag.Units);
            error = null;
            return true;
        }

        if (!ModbusValueEncoder.TryEncodeRegisterValue(
            values[0],
            tag.DataType,
            tag.Endianness,
            tag.Scale,
            rawBypass,
            out var registers,
            out var requestedValue,
            out error))
        {
            return false;
        }

        var effectiveRegFc = registers.Length > 1 || forceMultipleWrites
            ? ModbusFunctionCode.WriteMultipleRegisters
            : ModbusFunctionCode.WriteSingleRegister;

        request = new RawWriteRequest(
            target.ConnectionOptions,
            target.UnitId,
            tag.Address,
            RawWriteOperationKind.Register,
            ExplicitFunctionCode: null,
            effectiveRegFc,
            tag.DataType,
            tag.Endianness,
            tag.Scale,
            rawBypass,
            forceMultipleWrites,
            ReadOnly: false,
            target.Timeout,
            verify,
            TimeSpan.FromMilliseconds(verifyDelayMs),
            verifyRetries,
            Coils: null,
            Registers: registers,
            AndMask: null,
            OrMask: null,
            RequestedValues: [requestedValue],
            RequestedMaskText: null,
            RawHex: RegisterWireCodec.FormatRawHex(registers),
            Tag: target.TagName,
            Units: tag.Units);
        error = null;
        return true;
    }

    private static bool TryResolveWriteTarget(
        string? addressText,
        int? fc,
        int? addr,
        out ModbusAddress address,
        out ModbusFunctionCode? explicitFc,
        out bool isPolicyBlock,
        out string? error)
    {
        address = default;
        explicitFc = null;
        isPolicyBlock = false;

        var hasAddress = !string.IsNullOrWhiteSpace(addressText);
        var hasFcOrAddr = fc is not null || addr is not null;

        if (hasAddress && hasFcOrAddr)
        {
            error = "Specify either --address OR (--fc and --addr), not both.";
            return false;
        }

        if (!hasAddress && !hasFcOrAddr)
        {
            error = "Missing target address. Specify --address <HR|COIL>:<offset>[.<bit>] or both --fc and --addr.";
            return false;
        }

        if (hasAddress)
        {
            if (!ModbusAddress.TryParse(addressText, out address, out error))
            {
                return false;
            }

            if (address.Area is ModbusArea.InputRegister or ModbusArea.DiscreteInput)
            {
                isPolicyBlock = true;
                error = $"Area '{address.AreaToken}' ({address}) is inherently read-only and cannot be written.";
                return false;
            }

            error = null;
            return true;
        }

        if (fc is null || addr is null)
        {
            error = "Both --fc and --addr must be specified together.";
            return false;
        }

        if (addr.Value is < 0 or > 65535)
        {
            error = $"--addr {addr.Value} must be between 0 and 65535.";
            return false;
        }

        if (fc.Value is >= 1 and <= 4)
        {
            isPolicyBlock = true;
            error = $"Function code {fc.Value} (0x{fc.Value:X2}) is read-only and cannot be used with 'write'.";
            return false;
        }

        explicitFc = fc.Value switch
        {
            5 => ModbusFunctionCode.WriteSingleCoil,
            6 => ModbusFunctionCode.WriteSingleRegister,
            15 => ModbusFunctionCode.WriteMultipleCoils,
            16 => ModbusFunctionCode.WriteMultipleRegisters,
            22 => ModbusFunctionCode.MaskWriteRegister,
            _ => null,
        };

        if (explicitFc is null)
        {
            error = $"Invalid write --fc {fc.Value}. Expected 5, 6, 15, 16, or 22.";
            return false;
        }

        var area = explicitFc is ModbusFunctionCode.WriteSingleCoil or ModbusFunctionCode.WriteMultipleCoils
            ? ModbusArea.Coil
            : ModbusArea.HoldingRegister;
        address = new ModbusAddress(area, (ushort)addr.Value);
        error = null;
        return true;
    }

    private static string FormatTargetPreview(string? host, int port) =>
        string.IsNullOrWhiteSpace(host) ? "<unset>" : $"{host.Trim()}:{port.ToString(CultureInfo.InvariantCulture)}";
}
