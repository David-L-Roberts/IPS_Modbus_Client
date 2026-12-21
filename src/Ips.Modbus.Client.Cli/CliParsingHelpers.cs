using System.Net;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Shared CLI option parsing, exit-code mapping, and RFC 4180 CSV escaping helpers.
/// </summary>
internal static class CliParsingHelpers
{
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

    public static bool TryParseDataType(string text, out TagDataType dataType)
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

    public static bool TryParseEndianness(string? text, out RegisterEndianness endianness)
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
