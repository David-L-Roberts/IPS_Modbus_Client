using System.Buffers.Binary;
using Ips.Modbus.Protocol;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Protocol.Tests;

public sealed class ModbusTcpTransportTests
{
    [Fact]
    public async Task TransactionIdsIncrementMonotonicallyAndWrapFrom65535To1NeverEmitting0()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero));
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[10] = 0x1234;
        var sink = new RecordingDiagnosticsSink();
        var options = new TcpConnectionOptions("10.0.1.20", 502);

        await using var transport = new ModbusTcpTransport(
            server,
            options,
            time,
            sink,
            initialTransactionId: 65534);

        var pdu = ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 10, 1);
        var r1 = await transport.TransactAsync(1, pdu, TimeSpan.FromSeconds(2));
        var r2 = await transport.TransactAsync(1, pdu, TimeSpan.FromSeconds(2));
        var r3 = await transport.TransactAsync(1, pdu, TimeSpan.FromSeconds(2));

        Assert.True(r1.IsSuccess);
        Assert.True(r2.IsSuccess);
        Assert.True(r3.IsSuccess);
        Assert.Equal((ushort)65534, r1.Diagnostics.TransactionId);
        Assert.Equal((ushort)65535, r2.Diagnostics.TransactionId);
        Assert.Equal((ushort)1, r3.Diagnostics.TransactionId);
        Assert.Equal(1, server.ConnectionCount);
        Assert.Equal(3, sink.Events.Count);
    }

    [Fact]
    public async Task FragmentedSingleByteReadsReassembleCleanly()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero));
        await using var server = new InMemoryModbusTcpServer(time) { ResponseChunkSize = 1 };
        server.HoldingRegisters[100] = 0x42F6;
        server.HoldingRegisters[101] = 0xE666;
        var options = new TcpConnectionOptions("10.0.1.20", 502);

        await using var transport = new ModbusTcpTransport(server, options, time);
        await using var client = new ModbusClient(transport);

        var result = await client.ReadHoldingRegistersAsync(1, 100, 2, TimeSpan.FromSeconds(2));

        Assert.True(result.IsSuccess);
        Assert.Equal(new ushort[] { 0x42F6, 0xE666 }, result.Value!);
        Assert.Equal(13, result.Diagnostics.RxAdu.Length);
    }

    [Fact]
    public async Task ClientReadsCoilsDiscreteInputsAndInputRegisters()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero));
        await using var server = new InMemoryModbusTcpServer(time);
        server.Coils[5] = true;
        server.Coils[6] = false;
        server.DiscreteInputs[2] = true;
        server.InputRegisters[7] = 0xABCD;

        await using var transport = new ModbusTcpTransport(server, new TcpConnectionOptions("127.0.0.1", 502), time);
        await using var client = new ModbusClient(transport);

        var coils = await client.ReadCoilsAsync(1, 5, 2, TimeSpan.FromSeconds(2));
        var dis = await client.ReadDiscreteInputsAsync(1, 2, 1, TimeSpan.FromSeconds(2));
        var irs = await client.ReadInputRegistersAsync(1, 7, 1, TimeSpan.FromSeconds(2));

        Assert.True(coils.IsSuccess);
        Assert.Equal([true, false], coils.Value!);
        Assert.True(dis.IsSuccess);
        Assert.Equal([true], dis.Value!);
        Assert.True(irs.IsSuccess);
        Assert.Equal(new ushort[] { 0xABCD }, irs.Value!);
    }

    [Theory]
    [InlineData(new byte[] { 0x00, 0x01, 0x00, 0x01, 0x00, 0x03, 0x01, 0x03, 0x02 })] // bad ProtocolId
    [InlineData(new byte[] { 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x01 })] // Length < 2
    [InlineData(new byte[] { 0x00, 0x01, 0x00, 0x00, 0x00, 0xFF, 0x01 })] // Length > 254
    [InlineData(new byte[] { 0x00, 0x99, 0x00, 0x00, 0x00, 0x05, 0x01, 0x03, 0x02, 0x00, 0x01 })] // mismatched TID
    [InlineData(new byte[] { 0x00, 0x01, 0x00, 0x00, 0x00, 0x05, 0x02, 0x03, 0x02, 0x00, 0x01 })] // mismatched UID
    [InlineData(new byte[] { 0x00, 0x01, 0x00, 0x00, 0x00, 0x05, 0x01, 0x04, 0x02, 0x00, 0x01 })] // mismatched FC
    [InlineData(new byte[] { 0x00, 0x01, 0x00, 0x00, 0x00, 0x07, 0x01, 0x03, 0x04, 0x00, 0x01, 0x00, 0x02 })] // wrong byte count for qty=1
    public async Task InvalidMbapOrBodyReturnsProtocolErrorAndFaultsConnection(byte[] badResponse)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero));
        await using var server = new InMemoryModbusTcpServer(time);
        server.EnqueueResponse(ScriptedServerResponse.Raw(badResponse));
        var sink = new RecordingDiagnosticsSink();

        await using var transport = new ModbusTcpTransport(server, new TcpConnectionOptions("10.0.1.20", 502), time, sink);
        var pdu = ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 0, 1);

        var outcome = await transport.TransactAsync(1, pdu, TimeSpan.FromSeconds(2));

        Assert.Equal(ModbusOutcomeKind.ProtocolError, outcome.Kind);
        Assert.Equal(1, server.FaultedConnectionCount);
        Assert.True(outcome.Diagnostics.RxAdu.Length > 0);
        Assert.Single(sink.Events);
        Assert.Equal(ModbusOutcomeKind.ProtocolError, sink.Events[0].Outcome);
    }

    [Theory]
    [InlineData(0x02)]
    [InlineData(0x42)]
    public async Task ModbusExceptionKeepsConnectionOpenAndPreservesRawCode(byte rawExceptionCode)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero));
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 0x0042;
        server.EnqueueResponse(ScriptedServerResponse.ModbusException(rawExceptionCode));
        var sink = new RecordingDiagnosticsSink();

        await using var transport = new ModbusTcpTransport(server, new TcpConnectionOptions("10.0.1.20", 502), time, sink);
        var pdu = ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 0, 1);

        var first = await transport.TransactAsync(1, pdu, TimeSpan.FromSeconds(2));
        var second = await transport.TransactAsync(1, pdu, TimeSpan.FromSeconds(2));

        Assert.Equal(ModbusOutcomeKind.ModbusException, first.Kind);
        Assert.Equal((ModbusExceptionCode)rawExceptionCode, first.ExceptionCode);
        Assert.Equal(0, server.FaultedConnectionCount);
        Assert.True(second.IsSuccess);
        Assert.Equal(1, server.ConnectionCount);
        Assert.Equal(2, sink.Events.Count);
    }

    [Fact]
    public async Task MalformedExceptionPduReturnsProtocolErrorAndFaultsConnection()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero));
        await using var server = new InMemoryModbusTcpServer(time);
        server.EnqueueResponse(ScriptedServerResponse.MalformedException([0x83, 0x02, 0xFF]));

        await using var transport = new ModbusTcpTransport(server, new TcpConnectionOptions("10.0.1.20", 502), time);
        var pdu = ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 0, 1);

        var outcome = await transport.TransactAsync(1, pdu, TimeSpan.FromSeconds(2));

        Assert.Equal(ModbusOutcomeKind.ProtocolError, outcome.Kind);
        Assert.Equal(1, server.FaultedConnectionCount);
    }

    [Fact]
    public async Task TimeoutFaultsConnectionAndRetainsPartialRxBytes()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero));
        await using var server = new InMemoryModbusTcpServer(time);
        var partialSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] partial = [0x00, 0x01, 0x00, 0x00];
        server.EnqueueResponse(ScriptedServerResponse.Hang(partial, () => partialSent.TrySetResult()));
        var sink = new RecordingDiagnosticsSink();

        await using var transport = new ModbusTcpTransport(server, new TcpConnectionOptions("10.0.1.20", 502), time, sink);
        var pdu = ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 0, 1);

        var txTask = transport.TransactAsync(1, pdu, TimeSpan.FromMilliseconds(500));
        await partialSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        // Allow transport ReadAsync loop to consume the partial header bytes before advancing fake clock.
        await Task.Delay(30);
        time.Advance(TimeSpan.FromMilliseconds(500));

        var outcome = await txTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(ModbusOutcomeKind.Timeout, outcome.Kind);
        Assert.Equal(partial, outcome.Diagnostics.RxAdu.ToArray());
        Assert.Equal(1, server.FaultedConnectionCount);
        Assert.Single(sink.Events);
        Assert.Equal(ModbusOutcomeKind.Timeout, sink.Events[0].Outcome);
    }

    [Fact]
    public async Task PartialRxThenEofReturnsTransportErrorWithRetainedBytes()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero));
        await using var server = new InMemoryModbusTcpServer(time);
        byte[] partial = [0x00, 0x01, 0x00];
        server.EnqueueResponse(ScriptedServerResponse.PartialThenEof(partial));

        await using var transport = new ModbusTcpTransport(server, new TcpConnectionOptions("10.0.1.20", 502), time);
        var pdu = ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 0, 1);

        var outcome = await transport.TransactAsync(1, pdu, TimeSpan.FromSeconds(2));

        Assert.Equal(ModbusOutcomeKind.TransportError, outcome.Kind);
        Assert.Equal(partial, outcome.Diagnostics.RxAdu.ToArray());
        Assert.Equal(1, server.FaultedConnectionCount);
    }

    [Fact]
    public async Task CallerCancellationRethrowsOperationCanceledExceptionInsteadOfTimeout()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero));
        await using var server = new InMemoryModbusTcpServer(time);
        var requestSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnRequestReceived = _ => requestSeen.TrySetResult();
        server.EnqueueResponse(ScriptedServerResponse.Hang());

        await using var transport = new ModbusTcpTransport(server, new TcpConnectionOptions("10.0.1.20", 502), time);
        var pdu = ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 0, 1);

        using var cts = new CancellationTokenSource();
        var txTask = transport.TransactAsync(1, pdu, TimeSpan.FromSeconds(5), cts.Token);
        await requestSeen.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => txTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, server.FaultedConnectionCount);
    }

    [Fact]
    public async Task InterFrameDelayEnforcedOnSameConnectionAndResetsOnReconnect()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero));
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 42;
        var sink = new RecordingDiagnosticsSink();
        var options = new TcpConnectionOptions("10.0.1.20", 502, InterFrameDelay: TimeSpan.FromMilliseconds(200));

        await using var transport = new ModbusTcpTransport(server, options, time, sink);
        var pdu = ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 0, 1);

        var r1 = await transport.TransactAsync(1, pdu, TimeSpan.FromSeconds(2));
        Assert.True(r1.IsSuccess);

        // Start second transaction immediately; it must wait for the 200ms quiet period.
        var r2Task = transport.TransactAsync(1, pdu, TimeSpan.FromSeconds(2));
        await Task.Delay(30);
        Assert.False(r2Task.IsCompleted);

        time.Advance(TimeSpan.FromMilliseconds(199));
        await Task.Delay(20);
        Assert.False(r2Task.IsCompleted);

        time.Advance(TimeSpan.FromMilliseconds(1));
        var r2 = await r2Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(r2.IsSuccess);
        // RTT excludes quiet period (fake clock did not advance during the wire exchange).
        Assert.Equal(TimeSpan.Zero, r2.Diagnostics.Rtt);

        // Disconnect resets inter-frame delay for a fresh TCP connection.
        await transport.DisconnectAsync();
        var r3 = await transport.TransactAsync(1, pdu, TimeSpan.FromSeconds(2)).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(r3.IsSuccess);
        Assert.Equal(2, server.ConnectionCount);
    }

    [Fact]
    public async Task ConcurrentTransactionsSerializeOneInFlightPerConnection()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero));
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 7;

        var firstSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestCount = 0;

        server.OnRequestReceived = _ =>
        {
            if (Interlocked.Increment(ref requestCount) == 1)
            {
                firstSeen.TrySetResult();
            }
        };

        server.EnqueueResponse(new ScriptedServerResponse
        {
            ExecuteAsync = async (frame, stream, ct) =>
            {
                await releaseFirst.Task.WaitAsync(ct).ConfigureAwait(false);
                var tid = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(0, 2));
                var response = new byte[] { 0, 0, 0, 0, 0, 5, frame[6], 3, 2, 0, 7 };
                BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(0, 2), tid);
                await stream.WriteAsync(response, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            },
        });

        await using var transport = new ModbusTcpTransport(server, new TcpConnectionOptions("10.0.1.20", 502), time);
        var pdu = ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 0, 1);

        var t1 = transport.TransactAsync(1, pdu, TimeSpan.FromSeconds(5));
        await firstSeen.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var t2 = transport.TransactAsync(1, pdu, TimeSpan.FromSeconds(5));

        await Task.Delay(30);
        Assert.Single(server.RecordedRequests);

        // Advance clock while t2 waits on the semaphore; t2's RTT must exclude lock wait time.
        time.Advance(TimeSpan.FromMilliseconds(250));
        releaseFirst.TrySetResult();

        var r1 = await t1.WaitAsync(TimeSpan.FromSeconds(2));
        var r2 = await t2.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(r1.IsSuccess);
        Assert.True(r2.IsSuccess);
        Assert.Equal(TimeSpan.FromMilliseconds(250), r1.Diagnostics.Rtt);
        Assert.Equal(TimeSpan.Zero, r2.Diagnostics.Rtt);
    }

    [Fact]
    public async Task ConnectFailuresReturnDiscriminatedOutcomesWithoutThrowingAndEmitDiagnostics()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero));
        await using var server = new InMemoryModbusTcpServer(time);
        server.EnqueueConnectFailure(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused));
        server.EnqueueConnectFailure(new TimeoutException("Connect timed out."));
        var sink = new RecordingDiagnosticsSink();

        await using var transport = new ModbusTcpTransport(server, new TcpConnectionOptions("10.0.1.20", 502), time, sink);
        var pdu = ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 0, 1);

        var r1 = await transport.TransactAsync(1, pdu, TimeSpan.FromSeconds(2));
        var r2 = await transport.TransactAsync(1, pdu, TimeSpan.FromSeconds(2));

        Assert.Equal(ModbusOutcomeKind.TransportError, r1.Kind);
        Assert.Equal((ushort)0, r1.Diagnostics.TransactionId);
        Assert.Equal(0, r1.Diagnostics.TxAdu.Length);
        Assert.Equal(ModbusOutcomeKind.Timeout, r2.Kind);
        Assert.Equal((ushort)0, r2.Diagnostics.TransactionId);
        Assert.Equal(2, sink.Events.Count);
    }

    [Fact]
    public async Task DirectSocketExceptionFromStreamReturnsTransportErrorAndFaultsConnection()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero));
        var faulted = false;
        var connector = new SingleStreamConnector(new ThrowingSocketStream(), () => faulted = true);

        await using var transport = new ModbusTcpTransport(connector, new TcpConnectionOptions("10.0.1.20", 502), time);
        var pdu = ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 0, 1);

        var outcome = await transport.TransactAsync(1, pdu, TimeSpan.FromSeconds(2));

        Assert.Equal(ModbusOutcomeKind.TransportError, outcome.Kind);
        Assert.True(faulted);
    }

    [Fact]
    public async Task ConnectAsyncOpensSingleConnectionReusedBySubsequentTransactions()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero));
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 0x1234;

        await using var transport = new ModbusTcpTransport(server, new TcpConnectionOptions("10.0.1.20", 502), time);

        var connectResult = await transport.ConnectAsync();
        Assert.True(connectResult.Succeeded);
        Assert.Equal(ModbusOutcomeKind.Success, connectResult.FailureKind);
        Assert.Equal(1, server.ConnectionCount);

        var pdu = ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 0, 1);
        var tx = await transport.TransactAsync(1, pdu, TimeSpan.FromSeconds(2));

        Assert.True(tx.IsSuccess);
        Assert.Equal(1, server.ConnectionCount);
    }

    [Fact]
    public async Task ConnectAsyncClassifiesTimeoutAndSocketExceptions()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero));
        await using var server = new InMemoryModbusTcpServer(time);
        server.EnqueueConnectFailure(new TimeoutException("Connect timed out."));
        server.EnqueueConnectFailure(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused));

        await using var transport = new ModbusTcpTransport(server, new TcpConnectionOptions("10.0.1.20", 502), time);

        var timeoutResult = await transport.ConnectAsync();
        Assert.False(timeoutResult.Succeeded);
        Assert.Equal(ModbusOutcomeKind.Timeout, timeoutResult.FailureKind);
        Assert.Null(timeoutResult.SocketErrorCode);
        Assert.Contains("timed out", timeoutResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        var socketResult = await transport.ConnectAsync();
        Assert.False(socketResult.Succeeded);
        Assert.Equal(ModbusOutcomeKind.TransportError, socketResult.FailureKind);
        Assert.Equal(System.Net.Sockets.SocketError.ConnectionRefused, socketResult.SocketErrorCode);
    }

    [Fact]
    public async Task DisposeAsyncCancelsActiveConnectionsAndDoesNotDeadlock()
    {
        var server = new InMemoryModbusTcpServer(new FakeTimeProvider());
        var conn = await server.ConnectAsync(new TcpConnectionOptions("127.0.0.1", 502));
        try
        {
            await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            await conn.DisposeAsync();
        }
    }

    private sealed class SingleStreamConnector(Stream stream, Action onFault) : ITcpStreamConnector
    {
        public Task<ITcpConnection> ConnectAsync(TcpConnectionOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult<ITcpConnection>(new SingleConnection(stream, onFault));

        private sealed class SingleConnection(Stream inner, Action onFault) : ITcpConnection
        {
            public Stream Stream => inner;
            public void Fault() => onFault();
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingSocketStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset));
    }
}
