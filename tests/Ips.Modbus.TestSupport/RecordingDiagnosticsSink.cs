using Ips.Modbus.Protocol;

namespace Ips.Modbus.TestSupport;

/// <summary>
/// Captures all <see cref="ModbusTransactionDiagnostics"/> emitted during a test.
/// </summary>
public sealed class RecordingDiagnosticsSink : IModbusDiagnosticsSink
{
    private readonly List<ModbusTransactionDiagnostics> _events = [];
    private readonly object _gate = new();

    public IReadOnlyList<ModbusTransactionDiagnostics> Events
    {
        get
        {
            lock (_gate)
            {
                return [.. _events];
            }
        }
    }

    public void OnTransactionCompleted(ModbusTransactionDiagnostics diagnostics)
    {
        lock (_gate)
        {
            _events.Add(diagnostics);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _events.Clear();
        }
    }
}
