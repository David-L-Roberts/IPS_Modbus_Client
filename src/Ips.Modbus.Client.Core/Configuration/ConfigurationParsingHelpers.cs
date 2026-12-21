using System.Text;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core.Configuration;

/// <summary>
/// Shared strict UTF-8 file loading, identifier hygiene, and enum token parsers used across
/// Tag Mapping CSV parsing, Session Manifest loading, and CLI parsing.
/// </summary>
public static class ConfigurationParsingHelpers
{
    public static bool TryReadStrictUtf8File(
        string filePath,
        string fileKindLabel,
        out string fullPath,
        out string? content,
        out ValidationError? error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        fullPath = Path.GetFullPath(filePath);

        if (!File.Exists(fullPath))
        {
            content = null;
            error = new ValidationError(
                fullPath,
                Line: null,
                Column: null,
                Value: filePath,
                $"{fileKindLabel} file not found: '{fullPath}'.");
            return false;
        }

        try
        {
            content = File.ReadAllText(fullPath, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true));
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            content = null;
            error = new ValidationError(
                fullPath,
                Line: null,
                Column: null,
                Value: filePath,
                $"Failed to read {fileKindLabel} '{fullPath}': {ex.Message}");
            return false;
        }
    }

    public static bool TryParseProtocol(string? text, out ProtocolKind protocol)
    {
        switch (text?.Trim().ToUpperInvariant())
        {
            case "MODBUSTCP":
                protocol = ProtocolKind.ModbusTcp;
                return true;
            case "MODBUSRTU":
                protocol = ProtocolKind.ModbusRtu;
                return true;
            case "MODBUSUDP":
                protocol = ProtocolKind.ModbusUdp;
                return true;
            default:
                protocol = default;
                return false;
        }
    }

    public static string FormatProtocol(ProtocolKind protocol) => protocol switch
    {
        ProtocolKind.ModbusTcp => "ModbusTCP",
        ProtocolKind.ModbusRtu => "ModbusRTU",
        ProtocolKind.ModbusUdp => "ModbusUDP",
        _ => protocol.ToString(),
    };

    public static bool TryParseDataType(string? text, out TagDataType dataType)
    {
        switch (text?.Trim().ToUpperInvariant())
        {
            case "BOOL":
                dataType = TagDataType.Bool;
                return true;
            case "INT16":
                dataType = TagDataType.Int16;
                return true;
            case "UINT16":
                dataType = TagDataType.UInt16;
                return true;
            case "INT32":
                dataType = TagDataType.Int32;
                return true;
            case "UINT32":
                dataType = TagDataType.UInt32;
                return true;
            case "INT64":
                dataType = TagDataType.Int64;
                return true;
            case "UINT64":
                dataType = TagDataType.UInt64;
                return true;
            case "FLOAT32":
                dataType = TagDataType.Float32;
                return true;
            case "FLOAT64":
                dataType = TagDataType.Float64;
                return true;
            case "HEX16":
                dataType = TagDataType.Hex16;
                return true;
            case "HEX32":
                dataType = TagDataType.Hex32;
                return true;
            default:
                dataType = default;
                return false;
        }
    }

    public static bool TryParseEndianness(string? text, out RegisterEndianness endianness)
    {
        switch (text?.Trim().ToUpperInvariant())
        {
            case "ABCD":
                endianness = RegisterEndianness.Abcd;
                return true;
            case "CDAB":
                endianness = RegisterEndianness.Cdab;
                return true;
            case "BADC":
                endianness = RegisterEndianness.Badc;
                return true;
            case "DCBA":
                endianness = RegisterEndianness.Dcba;
                return true;
            default:
                endianness = default;
                return false;
        }
    }

    public static bool ContainsWhitespaceOrControl(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }
}
