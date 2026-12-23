using System.Net.Sockets;

namespace Ips.Modbus.Protocol;

/// <summary>
/// Wraps an established TCP socket stream and applies <c>LingerOption(true, 0)</c> RST-on-fault
/// when a pinned <c>client_port</c> was configured; graceful close leaves linger unset for a clean TCP FIN.
/// </summary>
internal sealed class TcpSocketConnection(
    ITcpSocketAdapter socket,
    Stream stream,
    bool isPinnedClientPort) : ITcpConnection
{
    private int _closed;

    public Stream Stream => stream;

    public void Fault()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        if (isPinnedClientPort)
        {
            try
            {
                socket.LingerState = new LingerOption(enable: true, seconds: 0);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SocketException)
            {
            }
        }

        // Dispose socket before stream on fault so NetworkStream.Dispose() cannot send a graceful
        // TCP FIN via Socket.Shutdown(Both) and defeat LingerOption(true, 0) RST-on-fault.
        socket.Dispose();
        stream.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        await stream.DisposeAsync().ConfigureAwait(false);
        socket.Dispose();
    }
}
