namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Standardized CLI exit codes (spec §7.5).
/// </summary>
public static class ExitCodes
{
    public const int Success = 0;
    public const int UnexpectedError = 1;
    public const int ValidationError = 2;
    public const int TransportError = 3;
    public const int ProtocolError = 4;
    public const int VerifyMismatch = 5;
    public const int DatabaseError = 6;
    public const int Interrupted = 130;
}
