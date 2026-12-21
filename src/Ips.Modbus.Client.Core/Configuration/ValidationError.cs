namespace Ips.Modbus.Client.Core.Configuration;

/// <summary>
/// Structured collect-all validation error pinpointing file, 1-based line, column/property,
/// offending value, and diagnostic message (spec §4.1, §5.1, §7.4).
/// </summary>
public sealed record ValidationError(
    string File,
    int? Line,
    string? Column,
    string? Value,
    string Message);
