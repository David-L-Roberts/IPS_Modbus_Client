using System.CommandLine;
using System.Net;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Builds and executes the raw-addressing <c>read</c> subcommand (spec §7.1–§7.5).
/// </summary>
internal static class ReadCommandBuilder
{
    public static Command Build(GlobalCliOptions globalOptions, CliRuntimeContext runtime)
    {
        var hostOption = new Option<string>("--host")
        {
            Description = "Target Modbus TCP server IP address or DNS hostname.",
            Required = true,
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

        var command = new Command("read", "Execute a one-shot raw Modbus TCP read.")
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
            addressOption,
            countOption,
            typeOption,
            endianOption,
            scaleMultOption,
            scaleOffsetOption,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var outputWriter = parseResult.InvocationConfiguration.Output;
            var errorWriter = parseResult.InvocationConfiguration.Error;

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
                addressOption,
                countOption,
                typeOption,
                endianOption,
                scaleMultOption,
                scaleOffsetOption,
                out var request,
                out var format,
                out var verbose,
                out var hexDump,
                out var noColor,
                out var validationError))
            {
                errorWriter.WriteLine($"Error: {validationError}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            IModbusDiagnosticsSink sink = BuildDiagnosticsSink(errorWriter, verbose, hexDump);

            RawReadResult result;
            try
            {
                result = await RawReadService.ExecuteAsync(
                    request!,
                    runtime.Connector,
                    runtime.TimeProvider,
                    sink,
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return ExitCodes.Interrupted;
            }

            if (!result.IsSuccess)
            {
                errorWriter.WriteLine($"Error: {result.ErrorMessage ?? result.OutcomeKind.ToString()}");
                errorWriter.Flush();
                return MapFailureExitCode(result.OutcomeKind);
            }

            var stripAnsi = runtime.IsOutputRedirected || noColor || !string.IsNullOrEmpty(runtime.NoColorEnv);
            WriteOutput(outputWriter, result, format, stripAnsi);
            return ExitCodes.Success;
        });

        return command;
    }

    private static IModbusDiagnosticsSink BuildDiagnosticsSink(TextWriter errorWriter, bool verbose, bool hexDump)
    {
        if (verbose && hexDump)
        {
            return new CompositeDiagnosticsSink(
                new VerboseDiagnosticsSink(errorWriter),
                new HexDumpDiagnosticsSink(errorWriter));
        }

        if (verbose)
        {
            return new VerboseDiagnosticsSink(errorWriter);
        }

        if (hexDump)
        {
            return new HexDumpDiagnosticsSink(errorWriter);
        }

        return NullModbusDiagnosticsSink.Instance;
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

    private static int MapFailureExitCode(ModbusOutcomeKind kind) => kind switch
    {
        ModbusOutcomeKind.Timeout or ModbusOutcomeKind.TransportError => ExitCodes.TransportError,
        ModbusOutcomeKind.ModbusException or ModbusOutcomeKind.ProtocolError => ExitCodes.ProtocolError,
        _ => ExitCodes.UnexpectedError,
    };

    private static bool TryBuildRequest(
        ParseResult parseResult,
        GlobalCliOptions globalOptions,
        Option<string> hostOption,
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
        out RawReadRequest? request,
        out OutputFormat format,
        out bool verbose,
        out bool hexDump,
        out bool noColor,
        out string? error)
    {
        request = null;
        format = OutputFormat.Table;
        verbose = parseResult.GetValue(globalOptions.Verbose);
        hexDump = parseResult.GetValue(globalOptions.HexDump);
        noColor = parseResult.GetValue(globalOptions.NoColor);

        var formatText = parseResult.GetValue(globalOptions.Format);
        if (!TryParseOutputFormat(formatText, out format))
        {
            error = $"Invalid --format '{formatText}'. Expected table, json, ndjson, or csv.";
            return false;
        }

        var host = parseResult.GetValue(hostOption);
        if (string.IsNullOrWhiteSpace(host))
        {
            error = "--host cannot be empty.";
            return false;
        }

        var port = parseResult.GetValue(portOption);
        if (port is < 1 or > 65535)
        {
            error = $"--port {port} must be between 1 and 65535.";
            return false;
        }

        var unitId = parseResult.GetValue(unitIdOption);
        if (unitId is < 0 or > 255)
        {
            error = $"--unit-id {unitId} must be between 0 and 255.";
            return false;
        }

        var timeoutMs = parseResult.GetValue(timeoutMsOption);
        if (timeoutMs < 1)
        {
            error = $"--timeout-ms {timeoutMs} must be >= 1.";
            return false;
        }

        var connectTimeoutMs = parseResult.GetValue(connectTimeoutMsOption);
        if (connectTimeoutMs < 1)
        {
            error = $"--connect-timeout-ms {connectTimeoutMs} must be >= 1.";
            return false;
        }

        var interFrameDelayMs = parseResult.GetValue(interFrameDelayMsOption);
        if (interFrameDelayMs < 0)
        {
            error = $"--inter-frame-delay-ms {interFrameDelayMs} must be >= 0.";
            return false;
        }

        IPAddress? clientIp = null;
        var clientIpText = parseResult.GetValue(clientIpOption);
        if (!string.IsNullOrWhiteSpace(clientIpText) && !IPAddress.TryParse(clientIpText.Trim(), out clientIp))
        {
            error = $"--client-ip '{clientIpText}' must be a valid IPv4 or IPv6 literal address.";
            return false;
        }

        var clientPort = parseResult.GetValue(clientPortOption);
        if (clientPort is not null && clientPort.Value is < 1 or > 65535)
        {
            error = $"--client-port {clientPort.Value} must be between 1 and 65535.";
            return false;
        }

        if (!TryResolveAddress(
            parseResult.GetValue(addressOption),
            parseResult.GetValue(fcOption),
            parseResult.GetValue(addrOption),
            out var startAddress,
            out error))
        {
            return false;
        }

        var isBitArea = startAddress.Area is ModbusArea.Coil or ModbusArea.DiscreteInput;
        var isBitIndexed = startAddress.BitIndex is not null;

        var typeText = parseResult.GetValue(typeOption);
        TagDataType dataType;
        if (string.IsNullOrWhiteSpace(typeText))
        {
            dataType = isBitArea || isBitIndexed ? TagDataType.Bool : TagDataType.UInt16;
        }
        else if (!TryParseDataType(typeText, out dataType))
        {
            error = $"Invalid --type '{typeText}'. Expected BOOL, INT16, UINT16, INT32, UINT32, INT64, UINT64, FLOAT32, FLOAT64, HEX16, or HEX32.";
            return false;
        }

        if ((isBitArea || isBitIndexed) && dataType != TagDataType.Bool)
        {
            error = $"Address '{startAddress}' requires --type BOOL, not {dataType}.";
            return false;
        }

        var endianText = parseResult.GetValue(endianOption);
        if (!TryParseEndianness(endianText, out var endianness))
        {
            error = $"Invalid --endian '{endianText}'. Expected ABCD, CDAB, BADC, or DCBA.";
            return false;
        }

        if (isBitIndexed && endianness is RegisterEndianness.Badc or RegisterEndianness.Dcba)
        {
            error = $"Bit-indexed address '{startAddress}' does not allow byte-swapped --endian {endianText}. Use ABCD or CDAB.";
            return false;
        }

        if (!LinearScale.TryParse(
            parseResult.GetValue(scaleMultOption),
            parseResult.GetValue(scaleOffsetOption),
            out var scale,
            out error))
        {
            return false;
        }

        var scaleError = scale.ValidateForDataType(dataType);
        if (scaleError is not null)
        {
            error = scaleError;
            return false;
        }

        var elementWidth = isBitArea ? (ushort)1 : RegisterWireCodec.GetRegisterWidth(dataType);
        var requestedCount = parseResult.GetValue(countOption);
        int quantity;
        if (requestedCount is null)
        {
            quantity = elementWidth;
        }
        else
        {
            quantity = requestedCount.Value;
            if (isBitIndexed && quantity != 1)
            {
                error = $"Bit-indexed address '{startAddress}' only supports --count 1 (got {quantity}).";
                return false;
            }

            var maxQuantity = isBitArea ? ModbusPduCodec.MaxBitQuantity : ModbusPduCodec.MaxRegisterQuantity;
            if (quantity < 1 || quantity > maxQuantity)
            {
                error = $"--count {quantity} for {startAddress.AreaToken} must be between 1 and {maxQuantity}.";
                return false;
            }

            if (quantity % elementWidth != 0)
            {
                error = $"--count {quantity} must be an exact multiple of --type {RawReadService.ToCanonicalDataTypeToken(dataType)} width ({elementWidth}).";
                return false;
            }
        }

        if (startAddress.Offset + quantity > ModbusPduCodec.AddressSpaceSize)
        {
            error = $"Address range [{startAddress.Offset}, {startAddress.Offset + quantity - 1}] exceeds Modbus address space (0..65535).";
            return false;
        }

        var connectionOptions = new TcpConnectionOptions(
            host.Trim(),
            port,
            clientIp,
            clientPort,
            TimeSpan.FromMilliseconds(connectTimeoutMs),
            TimeSpan.FromMilliseconds(interFrameDelayMs));

        request = new RawReadRequest(
            connectionOptions,
            (byte)unitId,
            startAddress,
            (ushort)quantity,
            dataType,
            endianness,
            scale,
            TimeSpan.FromMilliseconds(timeoutMs));
        error = null;
        return true;
    }

    private static bool TryResolveAddress(
        string? addressText,
        int? fc,
        int? addr,
        out ModbusAddress address,
        out string? error)
    {
        address = default;
        var hasAddress = !string.IsNullOrWhiteSpace(addressText);
        var hasFcOrAddr = fc is not null || addr is not null;

        if (hasAddress && hasFcOrAddr)
        {
            error = "Specify either --address OR (--fc and --addr), not both.";
            return false;
        }

        if (!hasAddress && !hasFcOrAddr)
        {
            error = "Missing target address. Specify --address <HR|IR|COIL|DI>:<offset>[.<bit>] or both --fc and --addr.";
            return false;
        }

        if (hasAddress)
        {
            return ModbusAddress.TryParse(addressText, out address, out error);
        }

        if (fc is null || addr is null)
        {
            error = "Both --fc and --addr must be specified together.";
            return false;
        }

        if (fc.Value is < 1 or > 4)
        {
            error = $"Invalid read --fc {fc.Value}. Expected 1, 2, 3, or 4.";
            return false;
        }

        if (addr.Value is < 0 or > 65535)
        {
            error = $"--addr {addr.Value} must be between 0 and 65535.";
            return false;
        }

        var area = ModbusAddress.AreaFromReadFunctionCode((ModbusFunctionCode)fc.Value);
        address = new ModbusAddress(area, (ushort)addr.Value);
        error = null;
        return true;
    }

    private static bool TryParseOutputFormat(string? text, out OutputFormat format)
    {
        format = text?.Trim().ToLowerInvariant() switch
        {
            "table" => OutputFormat.Table,
            "json" => OutputFormat.Json,
            "ndjson" => OutputFormat.Ndjson,
            "csv" => OutputFormat.Csv,
            _ => (OutputFormat)(-1),
        };
        return Enum.IsDefined(format);
    }

    private static bool TryParseDataType(string text, out TagDataType dataType)
    {
        dataType = text.Trim().ToUpperInvariant() switch
        {
            "BOOL" => TagDataType.Bool,
            "INT16" => TagDataType.Int16,
            "UINT16" => TagDataType.UInt16,
            "INT32" => TagDataType.Int32,
            "UINT32" => TagDataType.UInt32,
            "INT64" => TagDataType.Int64,
            "UINT64" => TagDataType.UInt64,
            "FLOAT32" => TagDataType.Float32,
            "FLOAT64" => TagDataType.Float64,
            "HEX16" => TagDataType.Hex16,
            "HEX32" => TagDataType.Hex32,
            _ => (TagDataType)(-1),
        };
        return Enum.IsDefined(dataType);
    }

    private static bool TryParseEndianness(string? text, out RegisterEndianness endianness)
    {
        endianness = text?.Trim().ToUpperInvariant() switch
        {
            "ABCD" => RegisterEndianness.Abcd,
            "CDAB" => RegisterEndianness.Cdab,
            "BADC" => RegisterEndianness.Badc,
            "DCBA" => RegisterEndianness.Dcba,
            _ => (RegisterEndianness)(-1),
        };
        return Enum.IsDefined(endianness);
    }
}
