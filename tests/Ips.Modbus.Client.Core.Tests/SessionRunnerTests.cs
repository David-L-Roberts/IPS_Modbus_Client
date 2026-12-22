using System.Net.Sockets;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Polling;
using Ips.Modbus.Protocol;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class SessionRunnerTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 22, 21, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ConcurrentMultiServerPollingUsesIndependentCadencesAndTracksOnlineGauge()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var serverA = new InMemoryModbusTcpServer(time);
        await using var serverB = new InMemoryModbusTcpServer(time);
        serverA.HoldingRegisters[0] = 100;
        serverB.HoldingRegisters[0] = 200;

        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.10", 502, serverA);
        router.Register("10.0.1.11", 502, serverB);

        var manifest = BuildManifest(
            MakeServer("PLC_A", "10.0.1.10", 502, unitId: 1, pollPeriodMs: 500, tags: [MakeTag("A_Val", "HR:0")]),
            MakeServer("PLC_B", "10.0.1.11", 502, unitId: 2, pollPeriodMs: 1000, tags: [MakeTag("B_Val", "HR:0")]));

        var sessionId = UuidV7.NewGuid(time).ToString("D");
        var resource = IpsResourceInfo.Create(time, sessionId);
        using var telemetry = new IpsTelemetry(resource);
        using var metrics = new TestMetricCollector(meterFilter: telemetry.Meter);

        var events = new List<SessionPollEvent>();
        var eventsLock = new object();

        await using var runner = new SessionRunner(manifest, sessionId, router, time, NullModbusDiagnosticsSink.Instance, telemetry);
        using var cts = new CancellationTokenSource();

        var runTask = runner.RunAsync(
            ev =>
            {
                lock (eventsLock)
                {
                    events.Add(ev);
                }

                return Task.CompletedTask;
            },
            cts.Token);

        // Tick 0: both A and B poll immediately.
        await WaitUntilAsync(() => CountTarget(events, eventsLock, "PLC_A") == 1 && CountTarget(events, eventsLock, "PLC_B") == 1);
        metrics.RecordObservableInstruments();
        Assert.Equal(2, metrics.Measurements.Last(static m => m.InstrumentName == IpsMetricNames.ModbusConnectionsOnline).Value);

        // At +500ms: only PLC_A polls again.
        time.Advance(TimeSpan.FromMilliseconds(500));
        await WaitUntilAsync(() => CountTarget(events, eventsLock, "PLC_A") == 2);
        await Task.Delay(15);
        Assert.Equal(1, CountTarget(events, eventsLock, "PLC_B"));

        // At +1000ms: both PLC_A (3rd) and PLC_B (2nd) poll.
        time.Advance(TimeSpan.FromMilliseconds(500));
        await WaitUntilAsync(() => CountTarget(events, eventsLock, "PLC_A") == 3 && CountTarget(events, eventsLock, "PLC_B") == 2);

        await cts.CancelAsync();
        var summary = await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(sessionId, summary.SessionId);
        Assert.Equal(5, summary.TotalCyclesCompleted);
        Assert.All(Snapshot(events, eventsLock).SelectMany(e => e.Cycle.Samples), s => Assert.Equal(sessionId, s.SessionId));
        Assert.Contains(Snapshot(events, eventsLock), e => e.TargetServerName == "PLC_A" && e.Cycle.Samples[0].Target == "PLC_A");
        Assert.Contains(Snapshot(events, eventsLock), e => e.TargetServerName == "PLC_B" && e.Cycle.Samples[0].Target == "PLC_B");
    }

    [Fact]
    public async Task ShareConnectionMultiplexesSingleTcpSocketAndEnforcesInterFrameDelayAcrossUnitIds()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var gateway = new InMemoryModbusTcpServer(time);
        gateway.HoldingRegisters[0] = 55;

        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.50", 502, gateway);

        var manifest = BuildManifest(
            MakeServer("GW_UID1", "10.0.1.50", 502, unitId: 1, pollPeriodMs: 1000, interFrameDelayMs: 40, shareConnection: true, tags: [MakeTag("U1_V", "HR:0")]),
            MakeServer("GW_UID2", "10.0.1.50", 502, unitId: 2, pollPeriodMs: 1000, interFrameDelayMs: 40, shareConnection: true, tags: [MakeTag("U2_V", "HR:0")]));

        var sessionId = UuidV7.NewGuid(time).ToString("D");
        var events = new List<SessionPollEvent>();
        var eventsLock = new object();

        await using var runner = new SessionRunner(manifest, sessionId, router, time, NullModbusDiagnosticsSink.Instance);
        using var cts = new CancellationTokenSource();

        var runTask = runner.RunAsync(
            ev =>
            {
                lock (eventsLock)
                {
                    events.Add(ev);
                }

                return Task.CompletedTask;
            },
            cts.Token);

        await WaitUntilAsync(() => gateway.RecordedRequests.Count == 1);
        await Task.Delay(20);
        // Second unit ID must wait for inter_frame_delay_ms (40ms) on the shared connection.
        Assert.Single(gateway.RecordedRequests);

        time.Advance(TimeSpan.FromMilliseconds(40));
        await WaitUntilAsync(() => gateway.RecordedRequests.Count == 2);
        await WaitUntilAsync(() => CountTarget(events, eventsLock, "GW_UID1") == 1 && CountTarget(events, eventsLock, "GW_UID2") == 1);

        Assert.Equal(1, gateway.ConnectionCount);
        Assert.Single(runner.Connections);
        var uids = gateway.RecordedRequests.Select(static r => r.UnitId).OrderBy(static u => u).ToArray();
        Assert.Equal([(byte)1, (byte)2], uids);

        await cts.CancelAsync();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ShareConnectionModbusException0x0BIsolatesFaultToFailingUnitIdOnly()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var gateway = new InMemoryModbusTcpServer(time);
        gateway.HoldingRegisters[0] = 321;

        gateway.ResponseSelector = req =>
            req.UnitId == 1
                ? ScriptedServerResponse.ModbusException((byte)ModbusExceptionCode.GatewayTargetDeviceFailedToRespond)
                : null;

        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.50", 502, gateway);

        var manifest = BuildManifest(
            MakeServer("GW_UID1", "10.0.1.50", 502, unitId: 1, pollPeriodMs: 1000, pollRetries: 0, shareConnection: true, tags: [MakeTag("U1_V", "HR:0")]),
            MakeServer("GW_UID2", "10.0.1.50", 502, unitId: 2, pollPeriodMs: 1000, pollRetries: 0, shareConnection: true, tags: [MakeTag("U2_V", "HR:0")]));

        var sessionId = UuidV7.NewGuid(time).ToString("D");
        var resource = IpsResourceInfo.Create(time, sessionId);
        using var telemetry = new IpsTelemetry(resource);
        using var metrics = new TestMetricCollector(meterFilter: telemetry.Meter);

        var events = new List<SessionPollEvent>();
        var eventsLock = new object();

        await using var runner = new SessionRunner(manifest, sessionId, router, time, NullModbusDiagnosticsSink.Instance, telemetry);
        using var cts = new CancellationTokenSource();

        var runTask = runner.RunAsync(
            ev =>
            {
                lock (eventsLock)
                {
                    events.Add(ev);
                }

                return Task.CompletedTask;
            },
            cts.Token);

        await WaitUntilAsync(() => CountTarget(events, eventsLock, "GW_UID1") == 1 && CountTarget(events, eventsLock, "GW_UID2") == 1);

        // Advance one cycle: UID 1 stays BadModbusException (suppressed because same reason!), UID 2 keeps polling Good.
        time.Advance(TimeSpan.FromMilliseconds(1000));
        await WaitUntilAsync(() => CountTarget(events, eventsLock, "GW_UID1") == 2 && CountTarget(events, eventsLock, "GW_UID2") == 2);

        metrics.RecordObservableInstruments();
        Assert.Equal(1, metrics.Measurements.Last(static m => m.InstrumentName == IpsMetricNames.ModbusConnectionsOnline).Value);
        Assert.Equal(1, gateway.ConnectionCount);

        var snap = Snapshot(events, eventsLock);
        var uid1Samples = snap.Where(e => e.TargetServerName == "GW_UID1").SelectMany(e => e.Cycle.Samples).ToList();
        var uid2Samples = snap.Where(e => e.TargetServerName == "GW_UID2").SelectMany(e => e.Cycle.Samples).ToList();

        Assert.Single(uid1Samples); // transition-only: 2nd identical 0x0B suppressed
        Assert.Equal(SampleQuality.BadModbusException, uid1Samples[0].Quality);
        Assert.Null(uid1Samples[0].RawHex);
        Assert.Null(uid1Samples[0].Value);
        Assert.Contains("0x0B", uid1Samples[0].QualityDetail, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(2, uid2Samples.Count);
        Assert.All(uid2Samples, s =>
        {
            Assert.Equal(SampleQuality.Good, s.Quality);
            Assert.Equal(321UL, s.Value!.Value.AsUnsignedInt());
        });

        await cts.CancelAsync();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ShareConnectionExhaustedTimeoutPausesAndRecoversAllSiblingUnitIdsTogether()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var gateway = new InMemoryModbusTcpServer(time);
        gateway.HoldingRegisters[0] = 88;

        var hangUid1 = false;
        gateway.ResponseSelector = req =>
            hangUid1 && req.UnitId == 1 ? ScriptedServerResponse.Hang() : null;

        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.50", 502, gateway);

        var manifest = BuildManifest(
            MakeServer("GW_UID1", "10.0.1.50", 502, unitId: 1, pollPeriodMs: 1000, pollTimeoutMs: 200, pollRetries: 0, reconnectDelayMs: 5000, shareConnection: true, tags: [MakeTag("U1_V", "HR:0")]),
            MakeServer("GW_UID2", "10.0.1.50", 502, unitId: 2, pollPeriodMs: 10000, pollTimeoutMs: 200, pollRetries: 0, reconnectDelayMs: 5000, shareConnection: true, tags: [MakeTag("U2_V", "HR:0")]));

        var sessionId = UuidV7.NewGuid(time).ToString("D");
        var resource = IpsResourceInfo.Create(time, sessionId);
        using var telemetry = new IpsTelemetry(resource);
        using var metrics = new TestMetricCollector(meterFilter: telemetry.Meter);

        var events = new List<SessionPollEvent>();
        var eventsLock = new object();

        await using var runner = new SessionRunner(manifest, sessionId, router, time, NullModbusDiagnosticsSink.Instance, telemetry);
        using var cts = new CancellationTokenSource();

        var runTask = runner.RunAsync(
            ev =>
            {
                lock (eventsLock)
                {
                    events.Add(ev);
                }

                return Task.CompletedTask;
            },
            cts.Token);

        // Initial cycle: both succeed on the shared connection.
        await WaitUntilAsync(() => CountTarget(events, eventsLock, "GW_UID1") == 1 && CountTarget(events, eventsLock, "GW_UID2") == 1);
        Assert.Equal(1, gateway.ConnectionCount);

        // Now UID 2 is sleeping for 10,000ms. Make UID 1 hang at t=1000ms -> timeout at t=1200ms.
        hangUid1 = true;
        time.Advance(TimeSpan.FromMilliseconds(1000));
        await WaitUntilAsync(() => gateway.RecordedRequests.Count == 3);
        await Task.Delay(15);
        time.Advance(TimeSpan.FromMilliseconds(200));

        // BOTH UID 1 and UID 2 must immediately emit BadTimeout (even though UID 2 was sleeping!).
        await WaitUntilAsync(() =>
            Snapshot(events, eventsLock).Any(e => e.TargetServerName == "GW_UID1" && e.Cycle.Samples.Any(s => s.Quality == SampleQuality.BadTimeout))
            && Snapshot(events, eventsLock).Any(e => e.TargetServerName == "GW_UID2" && e.Cycle.Samples.Any(s => s.Quality == SampleQuality.BadTimeout)));

        metrics.RecordObservableInstruments();
        Assert.Equal(0, metrics.Measurements.Last(static m => m.InstrumentName == IpsMetricNames.ModbusConnectionsOnline).Value);

        // Recover after reconnect_delay_ms (5000ms) -> single reconnect, BOTH resume polling Good with zero overruns.
        hangUid1 = false;
        var connsBeforeReconnect = gateway.ConnectionCount;
        await Task.Delay(15);
        time.Advance(TimeSpan.FromMilliseconds(5000));

        await WaitUntilAsync(() =>
            Snapshot(events, eventsLock).Where(e => e.TargetServerName == "GW_UID1").SelectMany(e => e.Cycle.Samples).Count(s => s.Quality == SampleQuality.Good) >= 2
            && Snapshot(events, eventsLock).Where(e => e.TargetServerName == "GW_UID2").SelectMany(e => e.Cycle.Samples).Count(s => s.Quality == SampleQuality.Good) >= 2);

        Assert.Equal(connsBeforeReconnect + 1, gateway.ConnectionCount);
        metrics.RecordObservableInstruments();
        Assert.Equal(1, metrics.Measurements.Last(static m => m.InstrumentName == IpsMetricNames.ModbusConnectionsOnline).Value);
        Assert.DoesNotContain(metrics.Measurements, static m => m.InstrumentName == IpsMetricNames.ModbusPollOverruns);

        await cts.CancelAsync();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task NonFatalStartupReachabilityAndTransitionOnlyBadMarkersAcrossSustainedOutage()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var healthyServer = new InMemoryModbusTcpServer(time);
        await using var failingServer = new InMemoryModbusTcpServer(time);
        healthyServer.HoldingRegisters[0] = 42;
        failingServer.HoldingRegisters[0] = 77;

        // Fail startup + 2 reconnects (same reason -> no flooding), then 3rd reconnect fails with TimeoutException (reason change -> 1 new marker), then recover!
        failingServer.EnqueueConnectFailure(new SocketException((int)SocketError.ConnectionRefused));
        failingServer.EnqueueConnectFailure(new SocketException((int)SocketError.ConnectionRefused));
        failingServer.EnqueueConnectFailure(new SocketException((int)SocketError.ConnectionRefused));
        failingServer.EnqueueConnectFailure(new TimeoutException("Connect timed out."));

        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.10", 502, healthyServer);
        router.Register("10.0.1.11", 502, failingServer);

        var manifest = BuildManifest(
            MakeServer("Healthy", "10.0.1.10", 502, unitId: 1, pollPeriodMs: 1000, reconnectDelayMs: 2000, tags: [MakeTag("H_Val", "HR:0")]),
            MakeServer("Unreachable", "10.0.1.11", 502, unitId: 1, pollPeriodMs: 1000, reconnectDelayMs: 2000, tags: [MakeTag("U_Val", "HR:0")]));

        var logger = new RecordingLogger();
        var sessionId = UuidV7.NewGuid(time).ToString("D");
        var events = new List<SessionPollEvent>();
        var eventsLock = new object();

        await using var runner = new SessionRunner(manifest, sessionId, router, time, NullModbusDiagnosticsSink.Instance, logger: logger);
        using var cts = new CancellationTokenSource();

        var runTask = runner.RunAsync(
            ev =>
            {
                lock (eventsLock)
                {
                    events.Add(ev);
                }

                return Task.CompletedTask;
            },
            cts.Token);

        // Immediately at startup: Healthy polls Good; Unreachable emits BadDisconnected & logs warning.
        await WaitUntilAsync(() =>
            CountTarget(events, eventsLock, "Healthy") == 1
            && Snapshot(events, eventsLock).Any(e => e.TargetServerName == "Unreachable" && e.Cycle.Samples.Count == 1));

        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.EventId == IpsEventIds.ModbusStartupConnectFailed);

        // 2 more failed reconnects with same SocketException -> MUST NOT flood BadDisconnected.
        await Task.Delay(15);
        time.Advance(TimeSpan.FromMilliseconds(2000));
        await Task.Delay(30);
        time.Advance(TimeSpan.FromMilliseconds(2000));
        await Task.Delay(30);

        var badSamplesBeforeReasonChange = Snapshot(events, eventsLock)
            .Where(e => e.TargetServerName == "Unreachable")
            .SelectMany(e => e.Cycle.Samples)
            .ToList();
        Assert.Single(badSamplesBeforeReasonChange);
        Assert.Equal(SampleQuality.BadDisconnected, badSamplesBeforeReasonChange[0].Quality);
        Assert.Null(badSamplesBeforeReasonChange[0].RawHex);
        Assert.Null(badSamplesBeforeReasonChange[0].Value);
        Assert.False(string.IsNullOrWhiteSpace(badSamplesBeforeReasonChange[0].QualityDetail));

        // 3rd reconnect fails with TimeoutException -> Bad reason changed -> emits ONE BadTimeout marker.
        time.Advance(TimeSpan.FromMilliseconds(2000));
        await WaitUntilAsync(() =>
            Snapshot(events, eventsLock)
                .Where(e => e.TargetServerName == "Unreachable")
                .SelectMany(e => e.Cycle.Samples)
                .Any(s => s.Quality == SampleQuality.BadTimeout));

        // 4th reconnect succeeds -> emits Good immediately.
        await Task.Delay(15);
        time.Advance(TimeSpan.FromMilliseconds(2000));
        await WaitUntilAsync(() =>
            Snapshot(events, eventsLock)
                .Where(e => e.TargetServerName == "Unreachable")
                .SelectMany(e => e.Cycle.Samples)
                .Any(s => s.Quality == SampleQuality.Good));

        var allUnreachable = Snapshot(events, eventsLock)
            .Where(e => e.TargetServerName == "Unreachable")
            .SelectMany(e => e.Cycle.Samples)
            .ToList();
        Assert.Equal(
            [SampleQuality.BadDisconnected, SampleQuality.BadTimeout, SampleQuality.Good],
            allUnreachable.Select(static s => s.Quality).ToArray());

        await cts.CancelAsync();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WriteToOfflineTargetFailsFastAndGracefulShutdownClosesSocketsWithoutFaults()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var serverA = new InMemoryModbusTcpServer(time);
        await using var serverB = new InMemoryModbusTcpServer(time);
        serverA.HoldingRegisters[0] = 10;
        serverB.EnqueueConnectFailure(new SocketException((int)SocketError.ConnectionRefused));

        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.10", 502, serverA);
        router.Register("10.0.1.11", 502, serverB);

        var manifest = BuildManifest(
            MakeServer("PLC_A", "10.0.1.10", 502, unitId: 1, pollPeriodMs: 1000, reconnectDelayMs: 30000, tags: [MakeTag("A_V", "HR:0")]),
            MakeServer("PLC_B", "10.0.1.11", 502, unitId: 1, pollPeriodMs: 1000, reconnectDelayMs: 30000, tags: [MakeTag("B_V", "HR:0")]));

        var sessionId = UuidV7.NewGuid(time).ToString("D");
        await using var runner = new SessionRunner(manifest, sessionId, router, time, NullModbusDiagnosticsSink.Instance);
        using var cts = new CancellationTokenSource();

        var bOfflineReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aOnlineReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runTask = runner.RunAsync(
            ev =>
            {
                if (ev.TargetServerName == "PLC_A")
                {
                    aOnlineReceived.TrySetResult();
                }

                if (ev.TargetServerName == "PLC_B" && ev.Cycle.IsOfflineTransition)
                {
                    bOfflineReceived.TrySetResult();
                }

                return Task.CompletedTask;
            },
            cts.Token);

        await Task.WhenAll(aOnlineReceived.Task, bOfflineReceived.Task).WaitAsync(TimeSpan.FromSeconds(5));

        var writeToB = new RawWriteRequest(
            manifest.EnabledTargetServers[1].ToTcpConnectionOptions(),
            UnitId: 1,
            ModbusAddress.Parse("HR:0"),
            RawWriteOperationKind.Register,
            ExplicitFunctionCode: null,
            EffectiveFunctionCode: ModbusFunctionCode.WriteSingleRegister,
            TagDataType.UInt16,
            RegisterEndianness.Abcd,
            LinearScale.Identity,
            RawBypass: false,
            ForceMultipleWrites: false,
            ReadOnly: false,
            Timeout: TimeSpan.FromSeconds(2),
            Verify: false,
            VerifyDelay: TimeSpan.Zero,
            VerifyRetries: 0,
            Coils: null,
            Registers: [5],
            AndMask: null,
            OrMask: null,
            RequestedValues: [DecodedModbusValue.FromUnsignedInt(5)],
            RequestedMaskText: null,
            RawHex: "0x0005");

        var offlineWriteResult = await RawWriteService.ExecuteOnConnectionAsync(writeToB, runner.GetConnection("PLC_B"))
            .WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(offlineWriteResult.Succeeded);
        Assert.Equal(RawWriteOutcomeKind.Offline, offlineWriteResult.OutcomeKind);

        await cts.CancelAsync();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        await runner.DisposeAsync();

        Assert.Equal(0, serverA.FaultedConnectionCount);
        Assert.Equal(1, serverA.GracefulClosedConnectionCount);
    }

    private static SessionManifest BuildManifest(params TargetServerConfig[] servers)
    {
        var tags = servers.SelectMany(static s => s.Tags).ToList();
        return new SessionManifest(
            "1.0",
            "Test_Session",
            fileLogging: false,
            fileLoggingMaxFileSizeMb: 10,
            fileLoggingMaxFiles: 10,
            servers,
            servers,
            tags,
            "/tmp/test-manifest.jsonc",
            "{}",
            "0000");
    }

    private static TargetServerConfig MakeServer(
        string name,
        string host,
        int port,
        byte unitId,
        int pollPeriodMs = 1000,
        int pollTimeoutMs = 500,
        int pollRetries = 3,
        int reconnectDelayMs = 5000,
        int interFrameDelayMs = 0,
        bool shareConnection = false,
        params TagDefinition[] tags)
    {
        var server = new TargetServerConfig(
            Enabled: true,
            Name: name,
            Protocol: ProtocolKind.ModbusTcp,
            ServerIp: host,
            ServerPort: port,
            UnitId: unitId,
            ClientIp: null,
            ClientPort: null,
            PollPeriodMs: pollPeriodMs,
            PollTimeoutMs: pollTimeoutMs,
            PollRetries: pollRetries,
            ConnectTimeoutMs: 3000,
            ReconnectDelayMs: reconnectDelayMs,
            InterFrameDelayMs: interFrameDelayMs,
            CoalesceMaxGap: 10,
            MaxRegistersPerRead: 125,
            MaxCoilsPerRead: 2000,
            ReadOnly: false,
            ForceMultipleWrites: false,
            EnableTagHistory: false,
            ShareConnection: shareConnection,
            TagPrefix: null,
            RawTagMappingCsvPath: "tags.csv",
            ResolvedTagMappingCsvPath: "/tmp/tags.csv",
            Tags: []);

        var resolved = tags.Select(t => new ResolvedTag(t.BaseTagName, t, server)).ToList();
        var finalized = server with { Tags = resolved };
        for (var i = 0; i < resolved.Count; i++)
        {
            resolved[i] = resolved[i] with { TargetServer = finalized };
        }

        return finalized;
    }

    private static TagDefinition MakeTag(string name, string address) =>
        new(
            ProtocolKind.ModbusTcp,
            ModbusAddress.Parse(address),
            name,
            TagAccess.Rw,
            TagDataType.UInt16,
            RegisterEndianness.Abcd,
            LinearScale.Identity,
            Units: "V",
            PollMultiplier: 1,
            HistoryMode.None,
            HistoryDeadband: null,
            HistoryMinSampleTimeMs: null,
            HistoryMaxSampleTimeMs: null,
            Description: null,
            SourceFile: "/tmp/tags.csv",
            SourceLine: 2);

    private static int CountTarget(List<SessionPollEvent> events, object lockObj, string target)
    {
        lock (lockObj)
        {
            return events.Count(e => e.TargetServerName == target);
        }
    }

    private static List<SessionPollEvent> Snapshot(List<SessionPollEvent> events, object lockObj)
    {
        lock (lockObj)
        {
            return [.. events];
        }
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

    private sealed class RecordingLogger : ILogger
    {
        private readonly List<(LogLevel Level, EventId EventId, string Message)> _entries = [];
        private readonly object _gate = new();

        public IReadOnlyList<(LogLevel Level, EventId EventId, string Message)> Entries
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
            var msg = formatter(state, exception);
            lock (_gate)
            {
                _entries.Add((logLevel, eventId, msg));
            }
        }
    }
}
