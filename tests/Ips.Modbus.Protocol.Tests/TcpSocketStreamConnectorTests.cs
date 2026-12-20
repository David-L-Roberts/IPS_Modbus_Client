using System.Net;
using System.Net.Sockets;
using Ips.Modbus.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Protocol.Tests;

public sealed class TcpSocketStreamConnectorTests
{
    [Fact]
    public async Task OsDefaultDoesNotBindOrSetReuseAddressAndEnablesNoDelay()
    {
        var dns = new FakeDnsResolver();
        var sockets = new FakeTcpSocketFactory();
        var time = new FakeTimeProvider();
        var connector = new TcpSocketStreamConnector(dns, sockets, time);

        await using var conn = await connector.ConnectAsync(new TcpConnectionOptions("10.0.1.20", 502));

        var socket = Assert.Single(sockets.Created);
        Assert.Equal(0, dns.CallCount);
        Assert.True(socket.NoDelay);
        Assert.False(socket.ReuseAddress);
        Assert.Null(socket.BoundEndpoint);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("10.0.1.20"), 502), socket.ConnectedEndpoint);
    }

    [Fact]
    public async Task ClientIpOnlyBindsWithEphemeralPortZeroAndDoesNotSetReuseAddress()
    {
        var dns = new FakeDnsResolver();
        var sockets = new FakeTcpSocketFactory();
        var connector = new TcpSocketStreamConnector(dns, sockets, new FakeTimeProvider());
        var localIp = IPAddress.Parse("192.168.1.50");

        await using var conn = await connector.ConnectAsync(
            new TcpConnectionOptions("10.0.1.20", 502, ClientIp: localIp));

        var socket = Assert.Single(sockets.Created);
        Assert.True(socket.NoDelay);
        Assert.False(socket.ReuseAddress);
        Assert.Equal(new IPEndPoint(localIp, 0), socket.BoundEndpoint);
    }

    [Theory]
    [InlineData("10.0.1.20", "0.0.0.0")]
    [InlineData("2001:db8::10", "::")]
    public async Task ClientPortOnlyBindsMatchingWildcardAndSetsReuseAddress(string remoteIp, string expectedWildcard)
    {
        var dns = new FakeDnsResolver();
        var sockets = new FakeTcpSocketFactory();
        var connector = new TcpSocketStreamConnector(dns, sockets, new FakeTimeProvider());

        await using var conn = await connector.ConnectAsync(
            new TcpConnectionOptions(remoteIp, 502, ClientPort: 45123));

        var socket = Assert.Single(sockets.Created);
        Assert.True(socket.NoDelay);
        Assert.True(socket.ReuseAddress);
        Assert.Equal(new IPEndPoint(IPAddress.Parse(expectedWildcard), 45123), socket.BoundEndpoint);
    }

    [Fact]
    public async Task ClientIpAndPortBindsExactEndpointSetsReuseAddressAndLingersOnFaultOnly()
    {
        var dns = new FakeDnsResolver();
        var sockets = new FakeTcpSocketFactory();
        var connector = new TcpSocketStreamConnector(dns, sockets, new FakeTimeProvider());
        var localIp = IPAddress.Parse("192.168.1.50");

        // Graceful close leaves linger unset (clean TCP FIN).
        var gracefulConn = await connector.ConnectAsync(
            new TcpConnectionOptions("10.0.1.20", 502, ClientIp: localIp, ClientPort: 45124));
        await gracefulConn.DisposeAsync();
        Assert.Null(sockets.Created[0].LingerState);
        Assert.True(sockets.Created[0].Disposed);

        // Faulted close sets LingerOption(true, 0) for RST-on-fault.
        var faultedConn = await connector.ConnectAsync(
            new TcpConnectionOptions("10.0.1.20", 502, ClientIp: localIp, ClientPort: 45124));
        faultedConn.Fault();
        Assert.NotNull(sockets.Created[1].LingerState);
        Assert.True(sockets.Created[1].LingerState!.Enabled);
        Assert.Equal(0, sockets.Created[1].LingerState!.LingerTime);
        Assert.True(sockets.Created[1].Disposed);
    }

    [Fact]
    public async Task NonPinnedFaultDoesNotSetAbortiveLinger()
    {
        var sockets = new FakeTcpSocketFactory();
        var connector = new TcpSocketStreamConnector(new FakeDnsResolver(), sockets, new FakeTimeProvider());

        var conn = await connector.ConnectAsync(new TcpConnectionOptions("10.0.1.20", 502));
        conn.Fault();

        var socket = Assert.Single(sockets.Created);
        Assert.False(socket.ReuseAddress);
        Assert.Null(socket.LingerState);
        Assert.True(socket.Disposed);
    }

    [Fact]
    public async Task DnsHostnamePrefersIpv4FirstAndTriesSequentiallyWhenClientIpIsUnset()
    {
        var ipv6 = IPAddress.Parse("2001:db8::1");
        var ipv4First = IPAddress.Parse("10.0.1.10");
        var ipv4Second = IPAddress.Parse("10.0.1.20");
        var dns = new FakeDnsResolver([ipv6, ipv4First, ipv4Second]);
        var sockets = new FakeTcpSocketFactory
        {
            ConnectBehavior = (endpoint, _) =>
                endpoint.Address.Equals(ipv4First)
                    ? Task.FromException(new SocketException((int)SocketError.ConnectionRefused))
                    : Task.CompletedTask,
        };
        var connector = new TcpSocketStreamConnector(dns, sockets, new FakeTimeProvider());

        await using var conn = await connector.ConnectAsync(new TcpConnectionOptions("plc.local", 502));

        Assert.Equal(1, dns.CallCount);
        Assert.Equal(2, sockets.Created.Count);
        Assert.Equal(ipv4First, sockets.Created[0].AttemptedEndpoint!.Address);
        Assert.Equal(ipv4Second, sockets.Created[1].AttemptedEndpoint!.Address);
        Assert.True(sockets.Created[0].Disposed);
        Assert.False(sockets.Created[1].Disposed);
    }

    [Fact]
    public async Task ClientIpFiltersDnsAddressesAndFailsFastWhenFamilyDoesNotMatch()
    {
        var dns = new FakeDnsResolver([IPAddress.Parse("2001:db8::1")]);
        var sockets = new FakeTcpSocketFactory();
        var connector = new TcpSocketStreamConnector(dns, sockets, new FakeTimeProvider());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            connector.ConnectAsync(new TcpConnectionOptions("ipv6-only.local", 502, ClientIp: IPAddress.Parse("127.0.0.1"))));

        Assert.Contains("InterNetwork", ex.Message, StringComparison.Ordinal);
        Assert.Empty(sockets.Created);
    }

    [Fact]
    public async Task ConnectTimeoutBudgetIsEnforcedUsingTimeProvider()
    {
        var time = new FakeTimeProvider();
        var dns = new FakeDnsResolver([IPAddress.Parse("10.0.1.20")]);
        var connectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sockets = new FakeTcpSocketFactory
        {
            ConnectBehavior = async (_, ct) =>
            {
                connectStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            },
        };
        var connector = new TcpSocketStreamConnector(dns, sockets, time);

        var connectTask = connector.ConnectAsync(
            new TcpConnectionOptions("plc.local", 502, ConnectTimeout: TimeSpan.FromMilliseconds(500)));

        await connectStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        time.Advance(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAsync<TimeoutException>(() => connectTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(Assert.Single(sockets.Created).Disposed);
    }

    private sealed class FakeDnsResolver(IPAddress[]? addresses = null) : IDnsResolver
    {
        public int CallCount { get; private set; }

        public Task<IPAddress[]> GetHostAddressesAsync(string hostNameOrAddress, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(addresses ?? []);
        }
    }

    private sealed class FakeTcpSocketFactory : ITcpSocketFactory
    {
        public List<FakeTcpSocketAdapter> Created { get; } = [];
        public Func<IPEndPoint, CancellationToken, Task>? ConnectBehavior { get; set; }

        public ITcpSocketAdapter CreateTcpSocket(AddressFamily addressFamily)
        {
            var adapter = new FakeTcpSocketAdapter(addressFamily, ConnectBehavior);
            Created.Add(adapter);
            return adapter;
        }
    }

    private sealed class FakeTcpSocketAdapter(
        AddressFamily addressFamily,
        Func<IPEndPoint, CancellationToken, Task>? connectBehavior) : ITcpSocketAdapter
    {
        public AddressFamily AddressFamily { get; } = addressFamily;
        public bool NoDelay { get; set; }
        public bool ReuseAddress { get; set; }
        public LingerOption? LingerState { get; set; }
        public EndPoint? BoundEndpoint { get; private set; }
        public IPEndPoint? AttemptedEndpoint { get; private set; }
        public IPEndPoint? ConnectedEndpoint { get; private set; }
        public bool Disposed { get; private set; }

        public void Bind(EndPoint localEndPoint) => BoundEndpoint = localEndPoint;

        public async ValueTask ConnectAsync(IPEndPoint remoteEndPoint, CancellationToken cancellationToken)
        {
            AttemptedEndpoint = remoteEndPoint;
            if (connectBehavior is not null)
            {
                await connectBehavior(remoteEndPoint, cancellationToken).ConfigureAwait(false);
            }

            ConnectedEndpoint = remoteEndPoint;
        }

        public Stream CreateNetworkStream(bool ownsSocket) => new MemoryStream();

        public void Dispose() => Disposed = true;
    }
}
