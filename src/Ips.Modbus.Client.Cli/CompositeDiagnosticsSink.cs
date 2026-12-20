using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Fans out completed Modbus transaction diagnostics to multiple sinks.
/// </summary>
public sealed class CompositeDiagnosticsSink(params IModbusDiagnosticsSink[] sinks) : IModbusDiagnosticsSink
{
    public void OnTransactionCompleted(ModbusTransactionDiagnostics diagnostics)
    {
        foreach (var sink in sinks)
        {
            sink.OnTransactionCompleted(diagnostics);
        }
    }
}
