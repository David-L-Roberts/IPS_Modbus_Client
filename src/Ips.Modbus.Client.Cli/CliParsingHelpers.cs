using System.CommandLine;
using System.Globalization;
using System.Net;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Resolved Tag target metadata shared by Tag-aware <c>read</c> and <c>write</c> commands.
/// </summary>
internal sealed record ResolvedTagTarget(
    TcpConnectionOptions ConnectionOptions,
    byte UnitId,
    TimeSpan Timeout,
    string TagName,
    TagDefinition Tag,
    bool ServerReadOnly,
    bool ServerForceMultipleWrites);

/// <summary>
/// Parsed raw-addressing parameters shared by <c>read</c> and <c>poll</c>.
/// </summary>
internal sealed record RawAddressingSpec(
    ModbusAddress StartAddress,
    ushort Quantity,
    TagDataType DataType,
    RegisterEndianness Endianness,
    LinearScale Scale);

/// <summary>
/// Shared CLI option parsing, Tag resolution, exit-code mapping, and RFC 4180 CSV escaping helpers.
/// </summary>
internal static class CliParsingHelpers
{
    public static bool TryOpenOptionalOutFile(
        CliRuntimeContext runtime,
        string? outPath,
        string? outFormatText,
        bool overwrite,
        out OutFileHandle? outFile,
        out string? error)
    {
        outFile = null;
        error = null;

        if (!string.IsNullOrWhiteSpace(outPath))
        {
            return runtime.TryOpenOutFile(outPath, outFormatText, overwrite, out outFile, out error);
        }

        if (!string.IsNullOrWhiteSpace(outFormatText))
        {
            error = "--out-format requires --out <path>.";
            return false;
        }

        return true;
    }

    public static bool TryParseRawReadAddressing(
        string? addressText,
        int? fc,
        int? addr,
        string? typeText,
        string? endianText,
        string? scaleMultText,
        string? scaleOffsetText,
        int? requestedCount,
        out RawAddressingSpec? spec,
        out string? error)
    {
        spec = null;
        if (!TryResolveReadAddress(addressText, fc, addr, out var startAddress, out error))
        {
            return false;
        }

        var isBitArea = startAddress.Area is ModbusArea.Coil or ModbusArea.DiscreteInput;
        var isBitIndexed = startAddress.BitIndex is not null;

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

        if (!LinearScale.TryParse(scaleMultText, scaleOffsetText, out var scale, out error))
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

        spec = new RawAddressingSpec(startAddress, (ushort)quantity, dataType, endianness, scale);
        error = null;
        return true;
    }

    private static bool TryResolveReadAddress(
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
    public static bool IsExplicitlySet(ParseResult parseResult, Option option) =>
        parseResult.GetResult(option) is { Implicit: false };

    public static bool TryResolveTagFromManifestOrCsv(
        ParseResult parseResult,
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
        IReadOnlyList<Option> rawAddressingOptions,
        out ResolvedTagTarget? resolved,
        out string? error)
    {
        resolved = null;
        var manifestPath = parseResult.GetValue(manifestOption);
        var tagsPath = parseResult.GetValue(tagsOption);
        var tagName = parseResult.GetValue(tagOption);

        var hasManifest = !string.IsNullOrWhiteSpace(manifestPath);
        var hasTags = !string.IsNullOrWhiteSpace(tagsPath);

        if (hasManifest && hasTags)
        {
            error = "Specify either --manifest OR --tags, not both.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(tagName))
        {
            error = "Tag mode (--manifest or --tags) requires --tag <TagName>.";
            return false;
        }

        foreach (var rawOpt in rawAddressingOptions)
        {
            if (IsExplicitlySet(parseResult, rawOpt))
            {
                error = $"Option '{rawOpt.Name}' cannot be combined with --manifest or --tags.";
                return false;
            }
        }

        if (hasManifest)
        {
            Option[] connectionOptionsToReject =
            [
                hostOption,
                portOption,
                unitIdOption,
                timeoutMsOption,
                connectTimeoutMsOption,
                clientIpOption,
                clientPortOption,
                interFrameDelayMsOption,
            ];
            foreach (var connOpt in connectionOptionsToReject)
            {
                if (IsExplicitlySet(parseResult, connOpt))
                {
                    error = $"Option '{connOpt.Name}' cannot be combined with --manifest (connection settings come from the Session Manifest).";
                    return false;
                }
            }

            var manifestResult = SessionManifestLoader.LoadFromFile(manifestPath!.Trim());
            if (!manifestResult.IsValid)
            {
                error = FormatValidationErrors(manifestResult.Errors);
                return false;
            }

            if (!manifestResult.Manifest!.TryFindTag(tagName, out var foundTag) || foundTag is null)
            {
                error = $"Tag '{tagName.Trim()}' was not found in enabled Target Servers of '{manifestResult.ManifestPath}'.";
                return false;
            }

            var server = foundTag.TargetServer;
            resolved = new ResolvedTagTarget(
                server.ToTcpConnectionOptions(),
                server.UnitId,
                TimeSpan.FromMilliseconds(server.PollTimeoutMs),
                foundTag.TagName,
                foundTag.Definition,
                server.ReadOnly,
                server.ForceMultipleWrites);
            error = null;
            return true;
        }

        if (!TryBuildConnectionOptions(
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

        var csvResult = TagMappingCsvParser.LoadFromFile(tagsPath!.Trim(), ProtocolKind.ModbusTcp);
        if (!csvResult.IsValid)
        {
            error = FormatValidationErrors(csvResult.Errors);
            return false;
        }

        var trimmedTag = tagName.Trim();
        var match = csvResult.Tags.FirstOrDefault(
            t => string.Equals(t.BaseTagName, trimmedTag, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            error = $"ModbusTCP Tag '{trimmedTag}' was not found in '{csvResult.SourceFile}'.";
            return false;
        }

        resolved = new ResolvedTagTarget(
            connectionOptions!,
            unitId,
            timeout,
            match.BaseTagName,
            match,
            ServerReadOnly: false,
            ServerForceMultipleWrites: false);
        error = null;
        return true;
    }

    public static string FormatValidationErrors(IReadOnlyList<ValidationError> errors) =>
        string.Join(
            "; ",
            errors.Select(static e =>
            {
                var linePart = e.Line is { } line ? $":{line.ToString(CultureInfo.InvariantCulture)}" : string.Empty;
                var colPart = !string.IsNullOrEmpty(e.Column) ? $" [{e.Column}]" : string.Empty;
                return $"{e.File}{linePart}{colPart}: {e.Message}";
            }));
    public static bool TryBuildConnectionOptions(
        string? host,
        int port,
        int unitId,
        int timeoutMs,
        int connectTimeoutMs,
        int interFrameDelayMs,
        string? clientIpText,
        int? clientPort,
        out TcpConnectionOptions? connectionOptions,
        out byte resolvedUnitId,
        out TimeSpan resolvedTimeout,
        out string? error)
    {
        connectionOptions = null;
        resolvedUnitId = 0;
        resolvedTimeout = TimeSpan.Zero;

        if (string.IsNullOrWhiteSpace(host))
        {
            error = "--host cannot be empty.";
            return false;
        }

        if (port is < 1 or > 65535)
        {
            error = $"--port {port} must be between 1 and 65535.";
            return false;
        }

        if (unitId is < 0 or > 255)
        {
            error = $"--unit-id {unitId} must be between 0 and 255.";
            return false;
        }

        if (timeoutMs < 1)
        {
            error = $"--timeout-ms {timeoutMs} must be >= 1.";
            return false;
        }

        if (connectTimeoutMs < 1)
        {
            error = $"--connect-timeout-ms {connectTimeoutMs} must be >= 1.";
            return false;
        }

        if (interFrameDelayMs < 0)
        {
            error = $"--inter-frame-delay-ms {interFrameDelayMs} must be >= 0.";
            return false;
        }

        IPAddress? clientIp = null;
        if (!string.IsNullOrWhiteSpace(clientIpText) && !IPAddress.TryParse(clientIpText.Trim(), out clientIp))
        {
            error = $"--client-ip '{clientIpText}' must be a valid IPv4 or IPv6 literal address.";
            return false;
        }

        if (clientPort is not null && clientPort.Value is < 1 or > 65535)
        {
            error = $"--client-port {clientPort.Value} must be between 1 and 65535.";
            return false;
        }

        connectionOptions = new TcpConnectionOptions(
            host.Trim(),
            port,
            clientIp,
            clientPort,
            TimeSpan.FromMilliseconds(connectTimeoutMs),
            TimeSpan.FromMilliseconds(interFrameDelayMs));
        resolvedUnitId = (byte)unitId;
        resolvedTimeout = TimeSpan.FromMilliseconds(timeoutMs);
        error = null;
        return true;
    }

    public static bool TryParseOutputFormat(string? text, out OutputFormat format)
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

    public static bool TryParseDataType(string text, out TagDataType dataType) =>
        ConfigurationParsingHelpers.TryParseDataType(text, out dataType);

    public static bool TryParseEndianness(string? text, out RegisterEndianness endianness) =>
        ConfigurationParsingHelpers.TryParseEndianness(text, out endianness);

    public static int MapFailureExitCode(ModbusOutcomeKind kind) => kind switch
    {
        ModbusOutcomeKind.PolicyError => ExitCodes.ValidationError,
        ModbusOutcomeKind.Timeout or ModbusOutcomeKind.TransportError => ExitCodes.TransportError,
        ModbusOutcomeKind.ModbusException or ModbusOutcomeKind.ProtocolError => ExitCodes.ProtocolError,
        _ => ExitCodes.UnexpectedError,
    };

    public static int MapWriteFailureExitCode(RawWriteOutcomeKind kind) => kind switch
    {
        RawWriteOutcomeKind.Success => ExitCodes.Success,
        RawWriteOutcomeKind.PolicyBlocked => ExitCodes.ValidationError,
        RawWriteOutcomeKind.Timeout or RawWriteOutcomeKind.TransportError => ExitCodes.TransportError,
        RawWriteOutcomeKind.ModbusException or RawWriteOutcomeKind.ProtocolError => ExitCodes.ProtocolError,
        RawWriteOutcomeKind.VerifyMismatch => ExitCodes.VerifyMismatch,
        RawWriteOutcomeKind.Offline => ExitCodes.TransportError,
        _ => ExitCodes.UnexpectedError,
    };

    public static string EscapeCsvField(string field)
    {
        if (field.IndexOfAny([',', '"', '\r', '\n']) < 0)
        {
            return field;
        }

        return $"\"{field.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }
}
