using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Polling;
using Ips.Modbus.Protocol;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class ManagedModbusConnectionTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 22, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task HighPriorityPreemptsQueuedNormalRequestsWithoutInterruptingInFlightTransaction()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 10;
        server.HoldingRegisters[1] = 20;
        server.HoldingRegisters[2] = 30;

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        var orderLock = new object();

        server.ResponseSelector = req =>
        {
            var startAddr = (ushort)((req.Frame[8] << 8) | req.Frame[9]);
            if (startAddr == 0)
            {
                return new ScriptedServerResponse
                {
                    ExecuteAsync = async (frame, stream, ct) =>
                    {
                        firstStarted.TrySetResult();
                        await releaseFirst.Task.WaitAsync(ct).ConfigureAwait(false);
                        lock (orderLock)
                        {
                            order.Add("normal-in-flight");
                        }

                        await ScriptedServerResponse.ReadHoldingRegisters(10).ExecuteAsync(frame, stream, ct).ConfigureAwait(false);
                    },
                };
            }

            lock (orderLock)
            {
                order.Add(startAddr == 1 ? "normal-queued" : "high-preempt");
            }

            return ScriptedServerResponse.ReadHoldingRegisters(startAddr == 1 ? (ushort)20 : (ushort)30);
        };

        await using var conn = new ManagedModbusConnection(
            new TcpConnectionOptions("10.0.1.20", 502),
            TimeSpan.FromMilliseconds(5000),
            server,
            time,
            NullModbusDiagnosticsSink.Instance);

        var pdu0 = ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 0, 1);
        var pdu1 = ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 1, 1);
        var pdu2 = ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 2, 1);

        var inFlight = conn.NormalPriorityTransport.TransactAsync(1, pdu0, TimeSpan.FromSeconds(5));
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var queuedNormal = conn.NormalPriorityTransport.TransactAsync(1, pdu1, TimeSpan.FromSeconds(5));
        await Task.Delay(15);

        var high = conn.HighPriorityTransport.TransactAsync(1, pdu2, TimeSpan.FromSeconds(5));
        await Task.Delay(15);

        releaseFirst.TrySetResult();

        var r0 = await inFlight.WaitAsync(TimeSpan.FromSeconds(5));
        var r1 = await queuedNormal.WaitAsync(TimeSpan.FromSeconds(5));
        var r2 = await high.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(r0.IsSuccess);
        Assert.True(r1.IsSuccess);
        Assert.True(r2.IsSuccess);
        Assert.Equal(["normal-in-flight", "high-preempt", "normal-queued"], order);
    }

    [Fact]
    public async Task AtomicWriteAndVerifyExecutesBackToBackAndPreservesInterFrameDelay()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 1;
        server.HoldingRegisters[5] = 0;

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestSeq = new List<(byte Fc, ushort Addr, long Timestamp)>();
        var seqLock = new object();

        server.OnRequestReceived = req =>
        {
            var addr = (ushort)((req.Frame[8] << 8) | req.Frame[9]);
            lock (seqLock)
            {
                requestSeq.Add((req.FunctionCode, addr, req.ReceivedTimestamp));
            }
        };

        server.ResponseSelector = req =>
        {
            var addr = (ushort)((req.Frame[8] << 8) | req.Frame[9]);
            if (addr == 0 && requestSeq.Count == 1)
            {
                return new ScriptedServerResponse
                {
                    ExecuteAsync = async (frame, stream, ct) =>
                    {
                        firstStarted.TrySetResult();
                        await releaseFirst.Task.WaitAsync(ct).ConfigureAwait(false);
                        await ScriptedServerResponse.ReadHoldingRegisters(1).ExecuteAsync(frame, stream, ct).ConfigureAwait(false);
                    },
                };
            }

            return null;
        };

        var connOpts = new TcpConnectionOptions("10.0.1.20", 502, InterFrameDelay: TimeSpan.FromMilliseconds(50));
        await using var conn = new ManagedModbusConnection(
            connOpts,
            TimeSpan.FromMilliseconds(5000),
            server,
            time,
            NullModbusDiagnosticsSink.Instance);

        var pollPdu = ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 0, 1);
        var firstPoll = conn.NormalPriorityTransport.TransactAsync(1, pollPdu, TimeSpan.FromSeconds(5));
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var queuedPoll = conn.NormalPriorityTransport.TransactAsync(1, pollPdu, TimeSpan.FromSeconds(5));
        await Task.Delay(15);

        var writeRequest = new RawWriteRequest(
            connOpts,
            UnitId: 1,
            Address: ModbusAddress.Parse("HR:5"),
            OperationKind: RawWriteOperationKind.Register,
            ExplicitFunctionCode: null,
            EffectiveFunctionCode: ModbusFunctionCode.WriteSingleRegister,
            DataType: TagDataType.UInt16,
            Endianness: RegisterEndianness.Abcd,
            Scale: LinearScale.Identity,
            RawBypass: false,
            ForceMultipleWrites: false,
            ReadOnly: false,
            Timeout: TimeSpan.FromSeconds(5),
            Verify: true,
            VerifyDelay: TimeSpan.Zero,
            VerifyRetries: 0,
            Coils: null,
            Registers: [42],
            AndMask: null,
            OrMask: null,
            RequestedValues: [DecodedModbusValue.FromUnsignedInt(42)],
            RequestedMaskText: null,
            RawHex: "0x002A",
            Tag: "Setpoint");

        var writeTask = RawWriteService.ExecuteOnConnectionAsync(writeRequest, conn, sessionId: "sess-1");
        await Task.Delay(15);

        // Finish first poll, then advance clock for each inter-frame gap:
        // Normal1 -> (50ms) -> HighWrite -> (50ms) -> HighVerify -> (50ms) -> Normal2
        releaseFirst.TrySetResult();
        await firstPoll.WaitAsync(TimeSpan.FromSeconds(5));

        await Task.Delay(15);
        time.Advance(TimeSpan.FromMilliseconds(50)); // before HighWrite
        await WaitUntilAsync(() => requestSeq.Count == 2);

        await Task.Delay(15);
        time.Advance(TimeSpan.FromMilliseconds(50)); // before HighVerify
        var writeResult = await writeTask.WaitAsync(TimeSpan.FromSeconds(5));

        await Task.Delay(15);
        time.Advance(TimeSpan.FromMilliseconds(50)); // before Normal2
        var secondPoll = await queuedPoll.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(writeResult.Succeeded);
        Assert.True(writeResult.Verified);
        Assert.True(secondPoll.IsSuccess);
        Assert.Equal(1, server.ConnectionCount);

        Assert.Equal(4, requestSeq.Count);
        Assert.Equal(((byte)0x03, (ushort)0), (requestSeq[0].Fc, requestSeq[0].Addr));
        Assert.Equal(((byte)0x06, (ushort)5), (requestSeq[1].Fc, requestSeq[1].Addr));
        Assert.Equal(((byte)0x03, (ushort)5), (requestSeq[2].Fc, requestSeq[2].Addr));
        Assert.Equal(((byte)0x03, (ushort)0), (requestSeq[3].Fc, requestSeq[3].Addr));
    }

    [Fact]
    public async Task HighOnDemandReadPreemptsQueuedNormalReads()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 1;
        server.HoldingRegisters[1] = 2;
        server.HoldingRegisters[10] = 999;

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var addrs = new List<ushort>();
        var lockObj = new object();

        server.ResponseSelector = req =>
        {
            var addr = (ushort)((req.Frame[8] << 8) | req.Frame[9]);
            if (addr == 0)
            {
                return new ScriptedServerResponse
                {
                    ExecuteAsync = async (frame, stream, ct) =>
                    {
                        firstStarted.TrySetResult();
                        await releaseFirst.Task.WaitAsync(ct).ConfigureAwait(false);
                        lock (lockObj)
                        {
                            addrs.Add(addr);
                        }

                        await ScriptedServerResponse.ReadHoldingRegisters(1).ExecuteAsync(frame, stream, ct).ConfigureAwait(false);
                    },
                };
            }

            lock (lockObj)
            {
                addrs.Add(addr);
            }

            return null;
        };

        var connOpts = new TcpConnectionOptions("10.0.1.20", 502);
        await using var conn = new ManagedModbusConnection(
            connOpts,
            TimeSpan.FromMilliseconds(5000),
            server,
            time,
            NullModbusDiagnosticsSink.Instance);

        var t0 = conn.NormalPriorityTransport.TransactAsync(1, ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 0, 1), TimeSpan.FromSeconds(5));
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var tNormal = conn.NormalPriorityTransport.TransactAsync(1, ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 1, 1), TimeSpan.FromSeconds(5));
        await Task.Delay(15);

        var readRequest = new RawReadRequest(
            connOpts,
            UnitId: 1,
            ModbusAddress.Parse("HR:10"),
            Quantity: 1,
            TagDataType.UInt16,
            RegisterEndianness.Abcd,
            LinearScale.Identity,
            TimeSpan.FromSeconds(5),
            Tag: "Temp");
        var tHigh = RawReadService.ExecuteOnConnectionAsync(readRequest, conn, sessionId: "sess-1", targetName: "PLC_A");
        await Task.Delay(15);

        releaseFirst.TrySetResult();
        await t0.WaitAsync(TimeSpan.FromSeconds(5));
        var highResult = await tHigh.WaitAsync(TimeSpan.FromSeconds(5));
        await tNormal.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(highResult.IsSuccess);
        Assert.Equal(999UL, highResult.Items[0].Value!.Value.AsUnsignedInt());
        Assert.Equal("sess-1", highResult.Items[0].SessionId);
        Assert.Equal("PLC_A", highResult.Items[0].Target);
        Assert.Equal([(ushort)0, (ushort)10, (ushort)1], addrs);
    }

    [Fact]
    public async Task OfflineConnectionFailsFastForHighWriteAndHighReadWithZeroWireBytes()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        var connOpts = new TcpConnectionOptions("10.0.1.20", 502);
        await using var conn = new ManagedModbusConnection(
            connOpts,
            TimeSpan.FromSeconds(30),
            server,
            time,
            NullModbusDiagnosticsSink.Instance);

        conn.MarkOffline(SampleQuality.BadDisconnected, "Connection refused");

        var writeRequest = new RawWriteRequest(
            connOpts,
            UnitId: 1,
            Address: ModbusAddress.Parse("HR:5"),
            OperationKind: RawWriteOperationKind.Register,
            ExplicitFunctionCode: null,
            EffectiveFunctionCode: ModbusFunctionCode.WriteSingleRegister,
            DataType: TagDataType.UInt16,
            Endianness: RegisterEndianness.Abcd,
            Scale: LinearScale.Identity,
            RawBypass: false,
            ForceMultipleWrites: false,
            ReadOnly: false,
            Timeout: TimeSpan.FromSeconds(5),
            Verify: false,
            VerifyDelay: TimeSpan.Zero,
            VerifyRetries: 0,
            Coils: null,
            Registers: [42],
            AndMask: null,
            OrMask: null,
            RequestedValues: [DecodedModbusValue.FromUnsignedInt(42)],
            RequestedMaskText: null,
            RawHex: "0x002A");

        var writeResult = await RawWriteService.ExecuteOnConnectionAsync(writeRequest, conn).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(writeResult.Succeeded);
        Assert.Equal(RawWriteOutcomeKind.Offline, writeResult.OutcomeKind);
        Assert.Contains("Offline", writeResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        var readRequest = new RawReadRequest(
            connOpts,
            UnitId: 1,
            ModbusAddress.Parse("HR:5"),
            Quantity: 1,
            TagDataType.UInt16,
            RegisterEndianness.Abcd,
            LinearScale.Identity,
            TimeSpan.FromSeconds(5));

        var readResult = await RawReadService.ExecuteOnConnectionAsync(readRequest, conn).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(readResult.IsSuccess);
        Assert.Equal(ModbusOutcomeKind.TransportError, readResult.OutcomeKind);
        Assert.Contains("Offline", readResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(0, server.ConnectionCount);
        Assert.Empty(server.RecordedRequests);
    }

    [Fact]
    public async Task MultipleHighRequestsExecuteFifoBeforeNormalAndCancelledWaiterDoesNotLeakGate()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var addrs = new List<ushort>();
        var lockObj = new object();

        server.ResponseSelector = req =>
        {
            var addr = (ushort)((req.Frame[8] << 8) | req.Frame[9]);
            if (addr == 0)
            {
                return new ScriptedServerResponse
                {
                    ExecuteAsync = async (frame, stream, ct) =>
                    {
                        firstStarted.TrySetResult();
                        await releaseFirst.Task.WaitAsync(ct).ConfigureAwait(false);
                        lock (lockObj)
                        {
                            addrs.Add(addr);
                        }

                        await ScriptedServerResponse.ReadHoldingRegisters(0).ExecuteAsync(frame, stream, ct).ConfigureAwait(false);
                    },
                };
            }

            lock (lockObj)
            {
                addrs.Add(addr);
            }

            return ScriptedServerResponse.ReadHoldingRegisters(addr);
        };

        await using var conn = new ManagedModbusConnection(
            new TcpConnectionOptions("10.0.1.20", 502),
            TimeSpan.FromMilliseconds(5000),
            server,
            time,
            NullModbusDiagnosticsSink.Instance);

        var inFlight = conn.NormalPriorityTransport.TransactAsync(1, ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 0, 1), TimeSpan.FromSeconds(5));
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var normalQueued = conn.NormalPriorityTransport.TransactAsync(1, ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 99, 1), TimeSpan.FromSeconds(5));
        await Task.Delay(10);

        var high1 = conn.HighPriorityTransport.TransactAsync(1, ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 1, 1), TimeSpan.FromSeconds(5));
        using var cancelCts = new CancellationTokenSource();
        var highCancelled = conn.HighPriorityTransport.TransactAsync(1, ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 2, 1), TimeSpan.FromSeconds(5), cancelCts.Token);
        var high3 = conn.HighPriorityTransport.TransactAsync(1, ModbusPduCodec.EncodeReadRequest(ModbusFunctionCode.ReadHoldingRegisters, 3, 1), TimeSpan.FromSeconds(5));
        await Task.Delay(10);

        await cancelCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => highCancelled);

        releaseFirst.TrySetResult();

        await Task.WhenAll(inFlight, high1, high3, normalQueued).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([(ushort)0, (ushort)1, (ushort)3, (ushort)99], addrs);
    }

    [Fact]
    public async Task WriteWithVerifyDelayPreservesWriteDiagnosticsWhenConnectionDropsBeforeVerify()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[5] = 0;

        var sink = new RecordingDiagnosticsSink();
        var connOpts = new TcpConnectionOptions("10.0.1.20", 502);
        await using var conn = new ManagedModbusConnection(
            connOpts,
            TimeSpan.FromSeconds(30),
            server,
            time,
            sink);

        var writeRequest = new RawWriteRequest(
            connOpts,
            UnitId: 1,
            Address: ModbusAddress.Parse("HR:5"),
            OperationKind: RawWriteOperationKind.Register,
            ExplicitFunctionCode: null,
            EffectiveFunctionCode: ModbusFunctionCode.WriteSingleRegister,
            DataType: TagDataType.UInt16,
            Endianness: RegisterEndianness.Abcd,
            Scale: LinearScale.Identity,
            RawBypass: false,
            ForceMultipleWrites: false,
            ReadOnly: false,
            Timeout: TimeSpan.FromSeconds(5),
            Verify: true,
            VerifyDelay: TimeSpan.FromMilliseconds(500),
            VerifyRetries: 0,
            Coils: null,
            Registers: [42],
            AndMask: null,
            OrMask: null,
            RequestedValues: [DecodedModbusValue.FromUnsignedInt(42)],
            RequestedMaskText: null,
            RawHex: "0x002A");

        var writeTask = RawWriteService.ExecuteOnConnectionAsync(writeRequest, conn);
        await WaitUntilAsync(() => sink.Events.Count == 1);
        await Task.Delay(25);

        // Connection drops during VerifyDelay after the write already succeeded on the wire.
        conn.MarkOffline(SampleQuality.BadDisconnected, "Peer reset");
        time.Advance(TimeSpan.FromMilliseconds(500));

        var result = await writeTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(result.Succeeded);
        Assert.Equal(false, result.Verified);
        Assert.Equal(RawWriteOutcomeKind.Offline, result.OutcomeKind);
        Assert.NotNull(result.WriteDiagnostics);
        Assert.True(result.WriteDiagnostics!.TransactionId > 0);
        Assert.Equal(ModbusOutcomeKind.Success, result.WriteDiagnostics.Outcome);
        Assert.Equal((ushort)42, server.HoldingRegisters[5]);
        Assert.Contains("Verify read-back failed", result.ErrorMessage, StringComparison.Ordinal);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Condition was not met within the timeout window.");
            }

            await Task.Delay(5).ConfigureAwait(false);
        }
    }
}
