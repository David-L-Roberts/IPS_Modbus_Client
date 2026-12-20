namespace Ips.Modbus.Protocol;

/// <summary>
/// Observer notified whenever a Modbus wire transaction completes (success or failure).
/// </summary>
public interface IModbusDiagnosticsSink
{
    void OnTransactionCompleted(ModbusTransactionDiagnostics diagnostics);
}

/// <summary>
/// Default no-op diagnostics sink.
/// </summary>
public sealed class NullModbusDiagnosticsSink : IModbusDiagnosticsSink
{
    public static NullModbusDiagnosticsSink Instance { get; } = new();

    private NullModbusDiagnosticsSink()
    {
    }

    public void OnTransactionCompleted(ModbusTransactionDiagnostics diagnostics)
    {
    }
}
