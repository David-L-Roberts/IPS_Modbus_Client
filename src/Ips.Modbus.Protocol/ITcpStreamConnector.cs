namespace Ips.Modbus.Protocol;

/// <summary>
/// Factory seam for opening TCP streams (production sockets or in-memory test doubles).
/// </summary>
public interface ITcpStreamConnector
{
    Task<ITcpConnection> ConnectAsync(TcpConnectionOptions options, CancellationToken cancellationToken = default);
}
