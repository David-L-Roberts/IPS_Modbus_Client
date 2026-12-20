using System.Net;
using System.Net.Sockets;

namespace Ips.Modbus.Protocol;

/// <summary>
/// Thin socket boundary adapter enabling zero-socket unit testing of local binding, options, and linger hygiene.
/// </summary>
public interface ITcpSocketAdapter : IDisposable
{
    AddressFamily AddressFamily { get; }
    bool NoDelay { get; set; }
    bool ReuseAddress { get; set; }
    LingerOption? LingerState { get; set; }

    void Bind(EndPoint localEndPoint);
    ValueTask ConnectAsync(IPEndPoint remoteEndPoint, CancellationToken cancellationToken);
    Stream CreateNetworkStream(bool ownsSocket);
}

/// <summary>
/// Factory creating <see cref="ITcpSocketAdapter"/> instances.
/// </summary>
public interface ITcpSocketFactory
{
    ITcpSocketAdapter CreateTcpSocket(AddressFamily addressFamily);
}

/// <summary>
/// Production socket factory backed by <see cref="Socket"/>.
/// </summary>
public sealed class SystemTcpSocketFactory : ITcpSocketFactory
{
    public static SystemTcpSocketFactory Instance { get; } = new();

    private SystemTcpSocketFactory()
    {
    }

    public ITcpSocketAdapter CreateTcpSocket(AddressFamily addressFamily) =>
        new SystemTcpSocketAdapter(new Socket(addressFamily, SocketType.Stream, ProtocolType.Tcp));

    private sealed class SystemTcpSocketAdapter(Socket socket) : ITcpSocketAdapter
    {
        public AddressFamily AddressFamily => socket.AddressFamily;

        public bool NoDelay
        {
            get => socket.NoDelay;
            set => socket.NoDelay = value;
        }

        public bool ReuseAddress
        {
            get => socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress) is int v && v != 0;
            set => socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, value);
        }

        public LingerOption? LingerState
        {
            get => socket.LingerState;
            set
            {
                if (value is not null)
                {
                    socket.LingerState = value;
                }
            }
        }

        public void Bind(EndPoint localEndPoint) => socket.Bind(localEndPoint);

        public ValueTask ConnectAsync(IPEndPoint remoteEndPoint, CancellationToken cancellationToken) =>
            socket.ConnectAsync(remoteEndPoint, cancellationToken);

        public Stream CreateNetworkStream(bool ownsSocket) => new NetworkStream(socket, ownsSocket);

        public void Dispose() => socket.Dispose();
    }
}
