namespace Ips.Modbus.Protocol;

/// <summary>
/// Framing and wire I/O seam for a single Modbus <c>Connection</c>.
/// </summary>
public interface IModbusTransport : IAsyncDisposable
{
    Task<ModbusTransportOutcome> TransactAsync(
        byte unitId,
        ReadOnlyMemory<byte> requestPdu,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    ValueTask DisconnectAsync();
}
