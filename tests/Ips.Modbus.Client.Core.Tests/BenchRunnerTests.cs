using System.Buffers.Binary;
using Ips.Modbus.Client.Core.Bench;
using Ips.Modbus.Protocol;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class BenchRunnerTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("500ms", 500)]
    [InlineData("500MS", 500)]
    [InlineData("10s", 10_000)]
    [InlineData("1.5s", 1_500)]
    [InlineData("2m", 120_000)]
    [InlineData(" 250ms ", 250)]
    public void TryParseDurationAcceptsValidUnits(string input, double expectedMs)
    {
        Assert.True(BenchDurationParser.TryParseDuration(input, out var duration, out var error), error);
        Assert.Equal(expectedMs, duration.TotalMilliseconds, precision: 3);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0s")]
    [InlineData("0ms")]
    [InlineData("-1s")]
    [InlineData("10")]
    [InlineData("5x")]
    [InlineData("NaNs")]
    [InlineData("Infinitys")]
    public void TryParseDurationRejectsInvalidInputs(string input)
    {
        Assert.False(BenchDurationParser.TryParseDuration(input, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("0", BenchWarmupKind.None, 0, 0)]
    [InlineData("0s", BenchWarmupKind.None, 0, 0)]
    [InlineData("0ms", BenchWarmupKind.None, 0, 0)]
    [InlineData("0m", BenchWarmupKind.None, 0, 0)]
    [InlineData("25", BenchWarmupKind.Count, 25, 0)]
    [InlineData("500ms", BenchWarmupKind.Duration, 0, 500)]
    [InlineData("2s", BenchWarmupKind.Duration, 0, 2_000)]
    [InlineData("1m", BenchWarmupKind.Duration, 0, 60_000)]
    public void TryParseWarmupAcceptsNoneCountAndDuration(
        string input,
        BenchWarmupKind expectedKind,
        long expectedCount,
        double expectedMs)
    {
        Assert.True(BenchWarmup.TryParse(input, out var warmup, out var error), error);
        Assert.Equal(expectedKind, warmup.Kind);
        Assert.Equal(expectedCount, warmup.Count);
        Assert.Equal(expectedMs, warmup.Duration.TotalMilliseconds, precision: 3);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-1")]
    [InlineData("-5s")]
    [InlineData("abc")]
    [InlineData("10x")]
    public void TryParseWarmupRejectsInvalidInputs(string input)
    {
        Assert.False(BenchWarmup.TryParse(input, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData(ModbusFunctionCode.WriteSingleCoil)]
    [InlineData(ModbusFunctionCode.WriteSingleRegister)]
    [InlineData(ModbusFunctionCode.WriteMultipleCoils)]
    [InlineData(ModbusFunctionCode.WriteMultipleRegisters)]
    [InlineData(ModbusFunctionCode.MaskWriteRegister)]
    public void RequestValidationRejectsAllWriteFunctionCodes(ModbusFunctionCode fc)
    {
        var request = CreateRequest(fc: fc, count: 1);
        Assert.NotNull(request.Validate());
    }

    [Theory]
    [InlineData(ModbusFunctionCode.ReadCoils, 0, 0, false)]
    [InlineData(ModbusFunctionCode.ReadCoils, 0, 1, true)]
    [InlineData(ModbusFunctionCode.ReadCoils, 0, 2000, true)]
    [InlineData(ModbusFunctionCode.ReadCoils, 0, 2001, false)]
    [InlineData(ModbusFunctionCode.ReadDiscreteInputs, 0, 2000, true)]
    [InlineData(ModbusFunctionCode.ReadDiscreteInputs, 0, 2001, false)]
    [InlineData(ModbusFunctionCode.ReadHoldingRegisters, 0, 0, false)]
    [InlineData(ModbusFunctionCode.ReadHoldingRegisters, 0, 125, true)]
    [InlineData(ModbusFunctionCode.ReadHoldingRegisters, 0, 126, false)]
    [InlineData(ModbusFunctionCode.ReadInputRegisters, 0, 125, true)]
    [InlineData(ModbusFunctionCode.ReadInputRegisters, 0, 126, false)]
    [InlineData(ModbusFunctionCode.ReadHoldingRegisters, 65530, 6, true)]
    [InlineData(ModbusFunctionCode.ReadHoldingRegisters, 65530, 7, false)]
    public void RequestValidationEnforcesBlockSizeAndAddressSpace(
        ModbusFunctionCode fc,
        ushort startAddress,
        ushort blockSize,
        bool expectedValid)
    {
        var request = CreateRequest(fc: fc, startAddress: startAddress, blockSize: blockSize, count: 1);
        var error = request.Validate();
        Assert.Equal(expectedValid, error is null);
    }

    [Fact]
    public void RequestValidationRejectsPinnedClientPortWithConcurrencyAboveOne()
    {
        var request = new BenchRequest(
            new TcpConnectionOptions("10.0.1.20", 502, ClientPort: 50000),
            UnitId: 1,
            ModbusFunctionCode.ReadHoldingRegisters,
            StartAddress: 0,
            BlockSize: 10,
            Concurrency: 2,
            Duration: null,
            Count: 10,
            BenchWarmup.None,
            Timeout: TimeSpan.FromMilliseconds(500),
            ReconnectDelay: TimeSpan.FromMilliseconds(100));

        Assert.NotNull(request.Validate());
    }

    [Fact]
    public void RequestValidationRequiresExactlyOneOfDurationOrCount()
    {
        var neither = CreateRequest(duration: null, count: null);
        Assert.NotNull(neither.Validate());

        var both = CreateRequest(duration: TimeSpan.FromSeconds(1), count: 5);
        Assert.NotNull(both.Validate());
    }

    [Fact]
    public async Task WarmupByCountExcludesWarmupErrorsAndLatenciesFromStats()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        var requestIndex = 0;
        server.OnRequestReceived = _ =>
        {
            var index = Interlocked.Increment(ref requestIndex);
            time.Advance(TimeSpan.FromMilliseconds(index <= 5 ? 500 : 10));
        };

        // First 5 warmup requests return exceptions; they must not appear in measured stats.
        for (var i = 0; i < 5; i++)
        {
            server.EnqueueResponse(ScriptedServerResponse.ModbusException((byte)ModbusExceptionCode.IllegalDataAddress));
        }

        var request = CreateRequest(count: 10, warmup: BenchWarmup.FromCount(5));
        var result = await BenchRunner.ExecuteAsync(request, server, time, NullModbusDiagnosticsSink.Instance);

        Assert.Equal(15, server.RecordedRequests.Count);
        Assert.Equal(10, result.Attempted);
        Assert.Equal(10, result.Succeeded);
        Assert.Equal(0, result.Failed);
        Assert.Equal(0, result.ModbusExceptions);
        Assert.Equal(0, result.TcpReconnects);
        Assert.NotNull(result.Latency);
        Assert.Equal(10.0, result.Latency.MinMs, precision: 3);
        Assert.Equal(10.0, result.Latency.AvgMs, precision: 3);
        Assert.Equal(10.0, result.Latency.MaxMs, precision: 3);
    }

    [Fact]
    public async Task WarmupByDurationExcludesWarmupAndReusesOpenConnection()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        var warmupTxCompleted = 0;
        var sink = new CallbackDiagnosticsSink(_ =>
        {
            if (Interlocked.Increment(ref warmupTxCompleted) <= 2)
            {
                // Advance time AFTER the transaction finishes on the client so warmupCts
                // fires between iterations and the open Connection is reused cleanly.
                time.Advance(TimeSpan.FromMilliseconds(100));
            }
        });

        var request = CreateRequest(count: 5, warmup: BenchWarmup.FromDuration(TimeSpan.FromMilliseconds(200)));
        var result = await BenchRunner.ExecuteAsync(request, server, time, sink);

        Assert.Equal(7, server.RecordedRequests.Count);
        Assert.Equal(1, server.ConnectionCount);
        Assert.Equal(5, result.Attempted);
        Assert.Equal(5, result.Succeeded);
        Assert.Equal(0, result.TcpReconnects);
    }

    [Fact]
    public async Task MultiConnectionConcurrencyUsesIndependentConnectionsInFlightSimultaneously()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        var arrived = 0;
        var allArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        for (var i = 0; i < 4; i++)
        {
            server.EnqueueResponse(new ScriptedServerResponse
            {
                ExecuteAsync = async (req, stream, ct) =>
                {
                    if (Interlocked.Increment(ref arrived) == 4)
                    {
                        allArrived.TrySetResult();
                    }

                    await allArrived.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                    await WriteHoldingRegOkAsync(req, stream, 10, ct).ConfigureAwait(false);
                },
            });
        }

        var request = CreateRequest(concurrency: 4, count: 20);
        var result = await BenchRunner.ExecuteAsync(request, server, time, NullModbusDiagnosticsSink.Instance);

        Assert.Equal(4, server.ConnectionCount);
        Assert.Equal(20, result.Attempted);
        Assert.Equal(20, result.Succeeded);
        Assert.Equal(0, result.Failed);
        Assert.Equal(0, result.TcpReconnects);
    }

    [Fact]
    public async Task ReconnectPacingDelaysExactIntervalAfterTransportErrorButNotAfterModbusException()
    {
        var time = new TrackingFakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        // Request 1: transport EOF -> triggers reconnect delay before request 2.
        server.EnqueueResponse(ScriptedServerResponse.PartialThenEof([]));
        // Request 2: Modbus exception -> keeps socket open, no delay or reconnect before request 3.
        server.EnqueueResponse(ScriptedServerResponse.ModbusException((byte)ModbusExceptionCode.ServerDeviceBusy));
        // Request 3: success.

        var completedCount = 0;
        var sink = new CallbackDiagnosticsSink(_ => Interlocked.Increment(ref completedCount));
        var reconnectCallbacks = 0;
        var request = CreateRequest(count: 3, reconnectDelay: TimeSpan.FromMilliseconds(100));
        var runTask = BenchRunner.ExecuteAsync(
            request,
            server,
            time,
            sink,
            onReconnect: () => Interlocked.Increment(ref reconnectCallbacks));

        // Wait until request 1 has completed on the client and entered the 100ms reconnect delay.
        await WaitUntilAsync(() =>
            Volatile.Read(ref completedCount) == 1
            && !runTask.IsCompleted
            && time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(100)) >= 1);
        time.Advance(TimeSpan.FromMilliseconds(99));
        await Task.Delay(20);
        Assert.Single(server.RecordedRequests);
        Assert.Equal(0, Volatile.Read(ref reconnectCallbacks));

        // Advancing the final 1ms completes the exact 100ms pacing delay and allows requests 2 & 3 to finish.
        time.Advance(TimeSpan.FromMilliseconds(1));
        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, server.ConnectionCount);
        Assert.Equal(3, result.Attempted);
        Assert.Equal(1, result.Succeeded);
        Assert.Equal(1, result.TransportErrors);
        Assert.Equal(1, result.ModbusExceptions);
        Assert.Equal(1, result.TcpReconnects);
        Assert.Equal(1, reconnectCallbacks);
    }

    [Fact]
    public async Task ErrorCategorizationAndLatencyExcludeAllNonSucceededOutcomes()
    {
        var time = new TrackingFakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        // 1: success (10ms)
        server.EnqueueResponse(AdvanceAndRespondOk(time, TimeSpan.FromMilliseconds(10)));
        // 2: success (30ms)
        server.EnqueueResponse(AdvanceAndRespondOk(time, TimeSpan.FromMilliseconds(30)));
        // 3: Modbus exception 0x02 (keeps socket open)
        server.EnqueueResponse(ScriptedServerResponse.ModbusException((byte)ModbusExceptionCode.IllegalDataAddress));
        // 4: Modbus exception 0x06 (keeps socket open)
        server.EnqueueResponse(ScriptedServerResponse.ModbusException((byte)ModbusExceptionCode.ServerDeviceBusy));
        // 5: Protocol error (wrong MBAP transaction ID -> faults socket, paces 100ms reconnect)
        server.EnqueueResponse(new ScriptedServerResponse
        {
            ExecuteAsync = async (req, stream, ct) =>
            {
                var frame = new byte[9];
                var wrongTid = (ushort)(BinaryPrimitives.ReadUInt16BigEndian(req.AsSpan(0, 2)) + 1);
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), wrongTid);
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), 0);
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), 3);
                frame[6] = req[6];
                frame[7] = 0x03;
                frame[8] = 0x00;
                await stream.WriteAsync(frame, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            },
        });
        // 6: Timeout (final transaction -> no reconnect delay after finish)
        server.EnqueueResponse(ScriptedServerResponse.Hang());

        var request = CreateRequest(
            count: 6,
            timeout: TimeSpan.FromMilliseconds(500),
            reconnectDelay: TimeSpan.FromMilliseconds(100));

        var runTask = BenchRunner.ExecuteAsync(request, server, time, NullModbusDiagnosticsSink.Instance);

        await WaitUntilAsync(() =>
            server.RecordedRequests.Count == 5
            && time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(100)) >= 1);
        time.Advance(TimeSpan.FromMilliseconds(100)); // release reconnect before req 6

        await WaitUntilAsync(() =>
            server.RecordedRequests.Count == 6
            && time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(500)) >= 6);
        time.Advance(TimeSpan.FromMilliseconds(500)); // trigger timeout on req 6

        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(6, result.Attempted);
        Assert.Equal(2, result.Succeeded);
        Assert.Equal(4, result.Failed);
        Assert.Equal(1, result.Timeouts);
        Assert.Equal(2, result.ModbusExceptions);
        Assert.Equal(1, result.ModbusExceptionsByCode[ModbusExceptionCode.IllegalDataAddress]);
        Assert.Equal(1, result.ModbusExceptionsByCode[ModbusExceptionCode.ServerDeviceBusy]);
        Assert.Equal(1, result.ProtocolErrors);
        Assert.Equal(0, result.TransportErrors);
        Assert.Equal(1, result.TcpReconnects);
        Assert.Equal(1.0 / 6.0, result.TimeoutRate, precision: 6);
        Assert.Equal(2.0 / 6.0, result.ModbusExceptionRate, precision: 6);

        Assert.NotNull(result.Latency);
        Assert.Equal(2, result.Latency.SampleCount);
        Assert.Equal(10.0, result.Latency.MinMs, precision: 3);
        Assert.Equal(20.0, result.Latency.AvgMs, precision: 3);
        Assert.Equal(30.0, result.Latency.MaxMs, precision: 3);
    }

    [Fact]
    public async Task DurationModeStopsWhenFakeTimeProviderReachesDuration()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        var sink = new CallbackDiagnosticsSink(_ => time.Advance(TimeSpan.FromMilliseconds(50)));

        var request = CreateRequest(duration: TimeSpan.FromMilliseconds(200), count: null);
        var result = await BenchRunner.ExecuteAsync(request, server, time, sink);

        Assert.Equal(4, result.Attempted);
        Assert.Equal(4, result.Succeeded);
        Assert.Equal(TimeSpan.FromMilliseconds(200), result.Elapsed);
        Assert.Equal(20.0, result.Tps, precision: 3);
    }

    [Fact]
    public async Task InitialConnectFailureDoesNotCountSubsequentFirstSuccessAsReconnect()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.EnqueueConnectFailure(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused));

        var request = CreateRequest(count: 2, reconnectDelay: TimeSpan.Zero);
        var result = await BenchRunner.ExecuteAsync(request, server, time, NullModbusDiagnosticsSink.Instance);

        Assert.Equal(2, result.Attempted);
        Assert.Equal(1, result.TransportErrors);
        Assert.Equal(1, result.Succeeded);
        Assert.Equal(0, result.TcpReconnects);
    }

    [Fact]
    public async Task CancellationThrowsOperationCanceledException()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.EnqueueResponse(ScriptedServerResponse.Hang());

        using var cts = new CancellationTokenSource();
        var request = CreateRequest(count: 10, timeout: TimeSpan.FromSeconds(30));
        var task = BenchRunner.ExecuteAsync(request, server, time, NullModbusDiagnosticsSink.Instance, cancellationToken: cts.Token);

        await WaitUntilAsync(() => server.RecordedRequests.Count == 1);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private sealed class CallbackDiagnosticsSink(Action<ModbusTransactionDiagnostics> onCompleted) : IModbusDiagnosticsSink
    {
        public void OnTransactionCompleted(ModbusTransactionDiagnostics diagnostics) => onCompleted(diagnostics);
    }

    private static BenchRequest CreateRequest(
        ModbusFunctionCode fc = ModbusFunctionCode.ReadHoldingRegisters,
        ushort startAddress = 0,
        ushort blockSize = 10,
        int concurrency = 1,
        TimeSpan? duration = null,
        long? count = null,
        BenchWarmup? warmup = null,
        TimeSpan? timeout = null,
        TimeSpan? reconnectDelay = null) =>
        new(
            new TcpConnectionOptions("10.0.1.20", 502),
            UnitId: 1,
            fc,
            startAddress,
            blockSize,
            concurrency,
            duration,
            count,
            warmup ?? BenchWarmup.None,
            timeout ?? TimeSpan.FromSeconds(2),
            reconnectDelay ?? TimeSpan.FromMilliseconds(100));

    private static ScriptedServerResponse AdvanceAndRespondOk(FakeTimeProvider time, TimeSpan delta) =>
        AdvanceAndRespondOk(time.Advance, delta);

    private static ScriptedServerResponse AdvanceAndRespondOk(TrackingFakeTimeProvider time, TimeSpan delta) =>
        AdvanceAndRespondOk(time.Advance, delta);

    private static ScriptedServerResponse AdvanceAndRespondOk(Action<TimeSpan> advance, TimeSpan delta) => new()
    {
        ExecuteAsync = async (req, stream, ct) =>
        {
            advance(delta);
            await WriteHoldingRegOkAsync(req, stream, 10, ct).ConfigureAwait(false);
        },
    };

    private static async Task WriteHoldingRegOkAsync(byte[] req, Stream stream, int registerCount, CancellationToken ct)
    {
        var tid = BinaryPrimitives.ReadUInt16BigEndian(req.AsSpan(0, 2));
        var uid = req[6];
        var byteCount = registerCount * 2;
        var frame = new byte[9 + byteCount];
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), tid);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), (ushort)(3 + byteCount));
        frame[6] = uid;
        frame[7] = (byte)ModbusFunctionCode.ReadHoldingRegisters;
        frame[8] = (byte)byteCount;
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Timed out waiting for test condition.");
            }

            await Task.Delay(5);
        }
    }
}
