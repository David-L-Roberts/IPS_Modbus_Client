using System.Net.Sockets;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Polling;
using Ips.Modbus.Protocol;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class TargetPollerTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 22, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Adaptive0x02FallbackSplitsPermanentlyGroupsBitTagsRevertsMultipliersAndLogsWarning()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[10] = 0x0003; // bits 0 & 1 set
        server.HoldingRegisters[15] = 42;

        // First request is coalesced block HR:10..15 (qty 6) -> return 0x02 Illegal Data Address.
        // Immediate fallback executes:
        //   1) HR:10 (qty 1) -> succeeds (bit_0, bit_1 grouped into ONE read!)
        //   2) HR:12 (qty 1) -> returns 0x02 -> fails immediately without retry
        //   3) HR:15 (qty 1) -> succeeds (good_15)
        server.EnqueueResponse(ScriptedServerResponse.ModbusException((byte)ModbusExceptionCode.IllegalDataAddress));
        server.EnqueueResponse(ScriptedServerResponse.ReadHoldingRegisters(0x0003)); // HR:10 ok
        server.EnqueueResponse(ScriptedServerResponse.ModbusException((byte)ModbusExceptionCode.IllegalDataAddress)); // HR:12 bad
        // Remaining requests use default server values.

        var logger = new RecordingLogger();
        var resource = IpsResourceInfo.Create(time, sessionId: null);
        using var telemetry = new IpsTelemetry(resource);
        var sink = new ObservabilityDiagnosticsSink(telemetry, logger, new HexDumpSwitch(false), static (_, _) => { });

        PollTagSpec[] tags =
        [
            MakeTag("bit_0", "HR:10.0", TagDataType.Bool, pollMultiplier: 2),
            MakeTag("bit_1", "HR:10.1", TagDataType.Bool, pollMultiplier: 4),
            MakeTag("bad_12", "HR:12", TagDataType.UInt16, pollMultiplier: 1),
            MakeTag("good_15", "HR:15", TagDataType.UInt16, pollMultiplier: 1),
        ];

        var options = new TargetPollerOptions(
            new TcpConnectionOptions("10.0.1.20", 502),
            UnitId: 1,
            PollPeriod: TimeSpan.FromMilliseconds(1000),
            PollTimeout: TimeSpan.FromMilliseconds(500),
            PollRetries: 3,
            ReconnectDelay: TimeSpan.FromMilliseconds(5000),
            Coalescing: new CoalescingOptions(MaxGap: 5),
            MaxCycles: 3);

        var cycles = new List<PollCycleEvent>();
        await using var poller = new TargetPoller(tags, options, server, time, sink, telemetry, logger);

        var runTask = poller.RunAsync(
            cycle =>
            {
                cycles.Add(cycle);
                return Task.CompletedTask;
            });

        await WaitUntilAsync(() => cycles.Count == 1);
        time.Advance(TimeSpan.FromMilliseconds(1000)); // tick 1
        await WaitUntilAsync(() => cycles.Count == 2);
        time.Advance(TimeSpan.FromMilliseconds(1000)); // tick 2
        var summary = await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(summary.CompletedByLimit);
        Assert.Equal(3, summary.CyclesCompleted);
        Assert.Equal(1, server.ConnectionCount); // 0x02 keeps TCP socket open

        // Tick 0: 1 coalesced (HR:10 qty 6) + 3 split (HR:10 qty 1, HR:12 qty 1, HR:15 qty 1) = 4
        // Tick 1: reverted multipliers -> HR:10 (mult 2) skipped; HR:12 (mult 1) + HR:15 (mult 1) = 2
        // Tick 2: HR:10 (mult 2) + HR:12 (mult 1) + HR:15 (mult 1) = 3
        // Total = 9 requests; coalesced HR:10..15 NEVER retried.
        Assert.Equal(9, server.RecordedRequests.Count);
        Assert.Equal(6, GetQuantity(server.RecordedRequests[0]));
        Assert.Equal((10, 1), GetStartAndQuantity(server.RecordedRequests[1]));
        Assert.Equal((12, 1), GetStartAndQuantity(server.RecordedRequests[2]));
        Assert.Equal((15, 1), GetStartAndQuantity(server.RecordedRequests[3]));
        Assert.Equal((12, 1), GetStartAndQuantity(server.RecordedRequests[4]));
        Assert.Equal((15, 1), GetStartAndQuantity(server.RecordedRequests[5]));
        Assert.Equal((10, 1), GetStartAndQuantity(server.RecordedRequests[6]));
        Assert.Equal((12, 1), GetStartAndQuantity(server.RecordedRequests[7]));
        Assert.Equal((15, 1), GetStartAndQuantity(server.RecordedRequests[8]));

        // Verify tick 0 emitted samples.
        Assert.Equal(4, cycles[0].Samples.Count);
        Assert.Contains(cycles[0].Samples, s => s.Tag == "bit_0" && s.Quality == SampleQuality.Good && s.Value!.Value.AsBool());
        Assert.Contains(cycles[0].Samples, s => s.Tag == "bit_1" && s.Quality == SampleQuality.Good && s.Value!.Value.AsBool());
        Assert.Contains(cycles[0].Samples, s => s.Tag == "bad_12" && s.Quality == SampleQuality.BadModbusException);
        Assert.Contains(cycles[0].Samples, s => s.Tag == "good_15" && s.Quality == SampleQuality.Good && s.Value!.Value.AsUnsignedInt() == 42);

        // Verify warning names affected block, address range, and tags.
        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.EventId == IpsEventIds.ModbusPollFallback);
        Assert.Contains("HR:10..15", warning.Message, StringComparison.Ordinal);
        Assert.Contains("bit_0", warning.Message, StringComparison.Ordinal);
        Assert.Contains("bit_1", warning.Message, StringComparison.Ordinal);
        Assert.Contains("bad_12", warning.Message, StringComparison.Ordinal);
        Assert.Contains("good_15", warning.Message, StringComparison.Ordinal);
        Assert.Contains("block-1", warning.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ModbusExceptionCode.IllegalFunction)]
    [InlineData(ModbusExceptionCode.IllegalDataValue)]
    [InlineData(ModbusExceptionCode.ServerDeviceFailure)]
    public async Task NonRetryableNon0x02ExceptionNeverSplitsOrRetriesAndKeepsSocketOpen(ModbusExceptionCode code)
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.EnqueueResponse(ScriptedServerResponse.ModbusException((byte)code));

        var resource = IpsResourceInfo.Create(time, sessionId: null);
        using var telemetry = new IpsTelemetry(resource);
        using var metrics = new TestMetricCollector(meterFilter: telemetry.Meter);

        PollTagSpec[] tags =
        [
            MakeTag("a", "HR:10", TagDataType.UInt16),
            MakeTag("b", "HR:12", TagDataType.UInt16),
        ];

        var options = new TargetPollerOptions(
            new TcpConnectionOptions("10.0.1.20", 502),
            UnitId: 1,
            PollPeriod: TimeSpan.FromMilliseconds(1000),
            PollTimeout: TimeSpan.FromMilliseconds(500),
            PollRetries: 3,
            ReconnectDelay: TimeSpan.FromMilliseconds(5000),
            Coalescing: new CoalescingOptions(MaxGap: 5),
            MaxCycles: 1);

        var cycles = new List<PollCycleEvent>();
        await using var poller = new TargetPoller(tags, options, server, time, NullModbusDiagnosticsSink.Instance, telemetry);
        await poller.RunAsync(c =>
        {
            cycles.Add(c);
            return Task.CompletedTask;
        });

        Assert.Single(server.RecordedRequests);
        Assert.Equal(1, server.ConnectionCount);
        Assert.DoesNotContain(metrics.Measurements, static m => m.InstrumentName == IpsMetricNames.ModbusRetries);
        Assert.Equal(2, cycles[0].Samples.Count);
        Assert.All(cycles[0].Samples, s => Assert.Equal(SampleQuality.BadModbusException, s.Quality));
        Assert.Equal(2, poller.Plan.Blocks[0].Tags.Count);
    }

    [Theory]
    [InlineData(ModbusExceptionCode.ServerDeviceBusy)]
    [InlineData(ModbusExceptionCode.GatewayTargetDeviceFailedToRespond)]
    public async Task TransientExceptions0x06And0x0BRetryInPlaceOnSameSocket(ModbusExceptionCode code)
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[10] = 77;

        server.EnqueueResponse(ScriptedServerResponse.ModbusException((byte)code));
        server.EnqueueResponse(ScriptedServerResponse.ModbusException((byte)code));
        // 3rd attempt succeeds.

        var resource = IpsResourceInfo.Create(time, sessionId: null);
        using var telemetry = new IpsTelemetry(resource);
        using var metrics = new TestMetricCollector(meterFilter: telemetry.Meter);

        PollTagSpec[] tags = [MakeTag("val", "HR:10", TagDataType.UInt16)];
        var options = new TargetPollerOptions(
            new TcpConnectionOptions("10.0.1.20", 502, InterFrameDelay: TimeSpan.FromMilliseconds(25)),
            UnitId: 1,
            PollPeriod: TimeSpan.FromMilliseconds(1000),
            PollTimeout: TimeSpan.FromMilliseconds(500),
            PollRetries: 2,
            ReconnectDelay: TimeSpan.FromMilliseconds(5000),
            MaxCycles: 1);

        var cycles = new List<PollCycleEvent>();
        await using var poller = new TargetPoller(tags, options, server, time, NullModbusDiagnosticsSink.Instance, telemetry);
        var runTask = poller.RunAsync(c =>
        {
            cycles.Add(c);
            return Task.CompletedTask;
        });

        await WaitUntilAsync(() => server.RecordedRequests.Count == 1);
        await Task.Delay(15);
        time.Advance(TimeSpan.FromMilliseconds(25)); // inter_frame_delay_ms
        await WaitUntilAsync(() => server.RecordedRequests.Count == 2);
        await Task.Delay(15);
        time.Advance(TimeSpan.FromMilliseconds(25)); // inter_frame_delay_ms

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(3, server.RecordedRequests.Count);
        Assert.Equal(1, server.ConnectionCount); // in-place retry on SAME open socket
        Assert.Equal(2, metrics.Measurements.Where(static m => m.InstrumentName == IpsMetricNames.ModbusRetries).Sum(static m => m.Value));
        Assert.DoesNotContain(metrics.Measurements, static m => m.InstrumentName == IpsMetricNames.ModbusReconnects);
        Assert.Single(cycles[0].Samples);
        Assert.Equal(SampleQuality.Good, cycles[0].Samples[0].Quality);
        Assert.Equal(77UL, cycles[0].Samples[0].Value!.Value.AsUnsignedInt());
    }

    [Fact]
    public async Task TimeoutExhaustionAbortsCycleTransitionsOfflineEmitsBadTimeoutAndRecoversWithoutOverrun()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 11;
        server.HoldingRegisters[100] = 22;

        // PollRetries = 1 -> 2 total attempts on block 1 (both hang -> timeout).
        server.EnqueueResponse(ScriptedServerResponse.Hang());
        server.EnqueueResponse(ScriptedServerResponse.Hang());
        // Recovery cycle succeeds on both blocks.

        var resource = IpsResourceInfo.Create(time, sessionId: null);
        using var telemetry = new IpsTelemetry(resource);
        using var metrics = new TestMetricCollector(meterFilter: telemetry.Meter);
        using var activities = new TestActivityCollector(filter: a => Equals(a.Source, telemetry.ActivitySource));

        PollTagSpec[] tags =
        [
            MakeTag("b1", "HR:0", TagDataType.UInt16),
            MakeTag("b2", "HR:100", TagDataType.UInt16),
        ];

        var options = new TargetPollerOptions(
            new TcpConnectionOptions("10.0.1.20", 502),
            UnitId: 1,
            PollPeriod: TimeSpan.FromMilliseconds(1000),
            PollTimeout: TimeSpan.FromMilliseconds(200),
            PollRetries: 1,
            ReconnectDelay: TimeSpan.FromMilliseconds(5000),
            Coalescing: new CoalescingOptions(MaxGap: 5),
            MaxCycles: 2);

        var cycles = new List<PollCycleEvent>();
        await using var poller = new TargetPoller(tags, options, server, time, NullModbusDiagnosticsSink.Instance, telemetry);
        telemetry.SetConnectionsOnlineObserver(() => poller.IsOnline ? 1 : 0);

        var runTask = poller.RunAsync(c =>
        {
            cycles.Add(c);
            return Task.CompletedTask;
        });

        // Attempt 1 hangs -> timeout at 200ms
        await WaitUntilAsync(() => server.RecordedRequests.Count == 1);
        await Task.Delay(15);
        time.Advance(TimeSpan.FromMilliseconds(200));

        // Attempt 2 opens fresh socket and hangs -> timeout at 200ms -> Offline
        await WaitUntilAsync(() => server.RecordedRequests.Count == 2);
        await Task.Delay(15);
        time.Advance(TimeSpan.FromMilliseconds(200));

        await WaitUntilAsync(() => cycles.Count == 1);
        Assert.False(poller.IsOnline);
        Assert.True(cycles[0].IsOfflineTransition);
        Assert.Equal(2, cycles[0].Samples.Count);
        Assert.All(cycles[0].Samples, s => Assert.Equal(SampleQuality.BadTimeout, s.Quality));
        metrics.RecordObservableInstruments();
        Assert.Equal(0, metrics.Measurements.Last(static m => m.InstrumentName == IpsMetricNames.ModbusConnectionsOnline).Value);

        // Wait reconnect_delay_ms (5000ms) -> immediate recovery poll, zero overruns!
        await Task.Delay(15);
        time.Advance(TimeSpan.FromMilliseconds(5000));
        var summary = await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(summary.CompletedByLimit);
        Assert.Equal(0, summary.OverrunCount);
        Assert.Equal(3, server.ConnectionCount); // initial + retry socket + reconnect socket
        Assert.Equal(1, metrics.Measurements.Where(static m => m.InstrumentName == IpsMetricNames.ModbusRetries).Sum(static m => m.Value));
        Assert.Equal(2, metrics.Measurements.Where(static m => m.InstrumentName == IpsMetricNames.ModbusReconnects).Sum(static m => m.Value));
        Assert.DoesNotContain(metrics.Measurements, static m => m.InstrumentName == IpsMetricNames.ModbusPollOverruns);

        // Cycle 1 (recovery) read BOTH blocks cleanly.
        Assert.Equal(2, cycles[1].Samples.Count);
        Assert.All(cycles[1].Samples, s => Assert.Equal(SampleQuality.Good, s.Quality));

        // Verify modbus.poll_cycle spans emitted.
        var pollSpans = activities.Activities.Where(a => a.OperationName == IpsActivityNames.ModbusPollCycle).ToList();
        Assert.Equal(2, pollSpans.Count);
    }

    [Fact]
    public async Task FixedRateOverrunSkipsMissedTicksWithoutCatchUpBursts()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 5;

        // First request takes 2500ms while poll_period_ms is 1000ms -> overrun skipping ticks 1 and 2,
        // next cycle executes at t = 3000ms (wait 500ms).
        server.EnqueueResponse(new ScriptedServerResponse
        {
            ExecuteAsync = async (req, stream, ct) =>
            {
                time.Advance(TimeSpan.FromMilliseconds(2500));
                await ScriptedServerResponse.ReadHoldingRegisters(5).ExecuteAsync(req, stream, ct).ConfigureAwait(false);
            },
        });

        var logger = new RecordingLogger();
        var resource = IpsResourceInfo.Create(time, sessionId: null);
        using var telemetry = new IpsTelemetry(resource);
        using var metrics = new TestMetricCollector(meterFilter: telemetry.Meter);

        PollTagSpec[] tags = [MakeTag("v", "HR:0", TagDataType.UInt16)];
        var options = new TargetPollerOptions(
            new TcpConnectionOptions("10.0.1.20", 502),
            UnitId: 1,
            PollPeriod: TimeSpan.FromMilliseconds(1000),
            PollTimeout: TimeSpan.FromMilliseconds(5000),
            PollRetries: 0,
            ReconnectDelay: TimeSpan.FromMilliseconds(5000),
            MaxCycles: 2);

        var cycles = new List<PollCycleEvent>();
        await using var poller = new TargetPoller(tags, options, server, time, NullModbusDiagnosticsSink.Instance, telemetry, logger);
        var runTask = poller.RunAsync(c =>
        {
            cycles.Add(c);
            return Task.CompletedTask;
        });

        await WaitUntilAsync(() => cycles.Count == 1);
        await Task.Delay(20);
        Assert.False(runTask.IsCompleted);

        // Advancing 499ms must NOT trigger cycle 2 (no catch-up burst).
        time.Advance(TimeSpan.FromMilliseconds(499));
        await Task.Delay(20);
        Assert.Single(cycles);

        // Advancing the final 1ms reaches t = 3000ms and executes cycle 2.
        time.Advance(TimeSpan.FromMilliseconds(1));
        var summary = await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, summary.CyclesCompleted);
        Assert.Equal(1, summary.OverrunCount);
        Assert.Equal(1, metrics.Measurements.Where(static m => m.InstrumentName == IpsMetricNames.ModbusPollOverruns).Sum(static m => m.Value));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.EventId == IpsEventIds.ModbusPollOverrun);
    }

    [Fact]
    public async Task PinnedPortAddressAlreadyInUseLogsTimeWaitHintAndRecoversOnReconnect()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 99;
        server.EnqueueConnectFailure(new SocketException((int)SocketError.AddressAlreadyInUse));

        var logger = new RecordingLogger();
        var resource = IpsResourceInfo.Create(time, sessionId: null);
        using var telemetry = new IpsTelemetry(resource);
        using var metrics = new TestMetricCollector(meterFilter: telemetry.Meter);

        PollTagSpec[] tags = [MakeTag("v", "HR:0", TagDataType.UInt16)];
        var options = new TargetPollerOptions(
            new TcpConnectionOptions("10.0.1.20", 502, ClientPort: 50000),
            UnitId: 1,
            PollPeriod: TimeSpan.FromMilliseconds(1000),
            PollTimeout: TimeSpan.FromMilliseconds(500),
            PollRetries: 3,
            ReconnectDelay: TimeSpan.FromMilliseconds(2000),
            MaxCycles: 2);

        var cycles = new List<PollCycleEvent>();
        await using var poller = new TargetPoller(tags, options, server, time, NullModbusDiagnosticsSink.Instance, telemetry, logger);
        var runTask = poller.RunAsync(c =>
        {
            cycles.Add(c);
            return Task.CompletedTask;
        });

        await WaitUntilAsync(() => cycles.Count == 1);
        Assert.True(cycles[0].IsOfflineTransition);
        Assert.Equal(SampleQuality.BadDisconnected, cycles[0].Samples[0].Quality);
        Assert.Equal(0, server.ConnectionCount); // MUST wait reconnect_delay_ms instead of tight-looping through PollRetries
        Assert.DoesNotContain(metrics.Measurements, static m => m.InstrumentName == IpsMetricNames.ModbusRetries);

        var hint = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.EventId == IpsEventIds.ModbusPinnedPortAddressInUse);
        Assert.Contains("TIME_WAIT", hint.Message, StringComparison.Ordinal);

        await Task.Delay(15);
        time.Advance(TimeSpan.FromMilliseconds(1999));
        await Task.Delay(15);
        Assert.Equal(0, server.ConnectionCount);

        time.Advance(TimeSpan.FromMilliseconds(1));
        var summary = await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, summary.CyclesCompleted);
        Assert.Equal(0, summary.OverrunCount);
        Assert.Equal(SampleQuality.Good, cycles[1].Samples[0].Quality);
        Assert.Equal(99UL, cycles[1].Samples[0].Value!.Value.AsUnsignedInt());
        Assert.Equal(1, metrics.Measurements.Where(static m => m.InstrumentName == IpsMetricNames.ModbusReconnects).Sum(static m => m.Value));
    }

    [Fact]
    public async Task TransportErrorAndProtocolErrorRetryOnFreshSocketsAndRecover()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 123;

        // Attempt 1: TransportError (EOF) -> fresh socket
        server.EnqueueResponse(ScriptedServerResponse.PartialThenEof([]));
        // Attempt 2: ProtocolError (MBAP Transaction ID mismatch) -> fresh socket
        server.EnqueueResponse(new ScriptedServerResponse
        {
            ExecuteAsync = async (req, stream, ct) =>
            {
                var frame = new byte[9];
                var wrongTid = (ushort)(((req[0] << 8) | req[1]) + 1);
                frame[0] = (byte)(wrongTid >> 8);
                frame[1] = (byte)(wrongTid & 0xFF);
                frame[2] = 0;
                frame[3] = 0;
                frame[4] = 0;
                frame[5] = 3;
                frame[6] = req[6];
                frame[7] = 0x03;
                frame[8] = 0x00;
                await stream.WriteAsync(frame, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            },
        });
        // Attempt 3: succeeds with 123.

        var resource = IpsResourceInfo.Create(time, sessionId: null);
        using var telemetry = new IpsTelemetry(resource);
        using var metrics = new TestMetricCollector(meterFilter: telemetry.Meter);

        PollTagSpec[] tags = [MakeTag("v", "HR:0", TagDataType.UInt16)];
        var options = new TargetPollerOptions(
            new TcpConnectionOptions("10.0.1.20", 502),
            UnitId: 1,
            PollPeriod: TimeSpan.FromMilliseconds(1000),
            PollTimeout: TimeSpan.FromMilliseconds(500),
            PollRetries: 2,
            ReconnectDelay: TimeSpan.FromMilliseconds(2000),
            MaxCycles: 1);

        var cycles = new List<PollCycleEvent>();
        await using var poller = new TargetPoller(tags, options, server, time, NullModbusDiagnosticsSink.Instance, telemetry);
        var summary = await poller.RunAsync(c =>
        {
            cycles.Add(c);
            return Task.CompletedTask;
        });

        Assert.True(summary.CompletedByLimit);
        Assert.Equal(3, server.ConnectionCount); // fresh TCP socket per comms retry
        Assert.Equal(2, metrics.Measurements.Where(static m => m.InstrumentName == IpsMetricNames.ModbusRetries).Sum(static m => m.Value));
        Assert.Equal(2, metrics.Measurements.Where(static m => m.InstrumentName == IpsMetricNames.ModbusReconnects).Sum(static m => m.Value));
        Assert.Single(cycles[0].Samples);
        Assert.Equal(SampleQuality.Good, cycles[0].Samples[0].Quality);
        Assert.Equal(123UL, cycles[0].Samples[0].Value!.Value.AsUnsignedInt());
    }

    private static PollTagSpec MakeTag(
        string name,
        string address,
        TagDataType dataType,
        int pollMultiplier = 1) =>
        new(
            name,
            ModbusAddress.Parse(address),
            TagAccess.Ro,
            dataType,
            RegisterEndianness.Abcd,
            LinearScale.Identity,
            Units: null,
            pollMultiplier);

    private static ushort GetQuantity(RecordedServerRequest req) =>
        (ushort)((req.Frame[10] << 8) | req.Frame[11]);

    private static (ushort Start, ushort Quantity) GetStartAndQuantity(RecordedServerRequest req) =>
        ((ushort)((req.Frame[8] << 8) | req.Frame[9]), (ushort)((req.Frame[10] << 8) | req.Frame[11]));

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

    private sealed class RecordingLogger : ILogger
    {
        private readonly List<LogEntry> _entries = [];
        private readonly object _gate = new();

        public IReadOnlyList<LogEntry> Entries
        {
            get
            {
                lock (_gate)
                {
                    return [.. _entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (_gate)
            {
                _entries.Add(new LogEntry(logLevel, eventId, message));
            }
        }

        public sealed record LogEntry(LogLevel Level, EventId EventId, string Message);
    }
}
