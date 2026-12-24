using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.Client.Persistence;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Xunit;

namespace Ips.Modbus.Client.Persistence.Tests;

public sealed class TagHistoryWriterResilienceTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 23, 4, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task HealthyAndBriefInMemoryOutagePerformZeroSpoolIoEmitMetricsAndThrottleStatusSummary()
    {
        var time = new FakeTimeProvider(T0);
        var resource = IpsResourceInfo.Create(time);
        using var telemetry = new IpsTelemetry(resource);
        using var metrics = new TestMetricCollector(telemetry.Meter.Name, meterFilter: telemetry.Meter);
        var logger = new RecordingLogger();

        var options = CreateOptions(
            batchSize: 2,
            flushIntervalMs: 1000,
            memoryBufferCapacity: 20,
            writeBufferCapacity: 10,
            reconnectMinDelayMs: 1000,
            reconnectMaxDelayMs: 30000,
            replayBatchSize: 2,
            replayBatchDelayMs: 0);

        await using var repo = new FakeTagHistoryRepository();
        var spool = new InMemorySampleSpool();
        await using var writer = new TagHistoryWriter(
            repo,
            options,
            time,
            telemetry,
            logger,
            spool: spool,
            jitterRandom: static () => 0.5);

        var sessionId = UuidV7.NewGuid(time);
        var session = CreateSession(sessionId, "Brief_Outage");
        await writer.StartAsync(session, []);

        // Healthy write => zero spool I/O.
        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 0, 1)));
        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 1, 2)));
        await WaitUntilAsync(() => repo.Samples.Count == 2);
        Assert.Equal(0, spool.TotalWriteCalls);
        Assert.Equal(0, spool.TotalSaveMetadataCalls);

        // Trigger transient outage.
        repo.FailOnInsertSamples = new PostgresException("starting up", "FATAL", "FATAL", "57P03");
        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 2, 3)));
        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 3, 4)));
        await WaitUntilAsync(() => writer.State == DbWriterState.Degraded);
        Assert.Equal(0, spool.TotalWriteCalls);

        metrics.RecordObservableInstruments();
        Assert.Contains(metrics.Measurements, m => m.InstrumentName == IpsMetricNames.DbOutageActive && m.Value == 1.0);
        Assert.Equal(2, writer.BufferedSampleCount);

        // Advance past 30s summary threshold with DB still down => emits throttled 30s status summary.
        var summaryCountBefore = logger.CountEvent(IpsEventIds.DbOutageStatusSummary.Id);
        time.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(30);
        Assert.Equal(summaryCountBefore, logger.CountEvent(IpsEventIds.DbOutageStatusSummary.Id));

        time.Advance(TimeSpan.FromSeconds(21));
        await WaitUntilAsync(() => logger.CountEvent(IpsEventIds.DbOutageStatusSummary.Id) >= summaryCountBefore + 1);

        // Enqueue 2 more samples (4 total buffered) so batch 1 confirms recovery (Degraded -> Replaying)
        // and batch 2 blocks on insertGate while State == DbWriterState.Replaying.
        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 4, 5)));
        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 5, 6)));

        // Recover DB => transitions Replaying -> Healthy and drains memory backlog.
        var sawReplaying = false;
        var insertCalls = 0;
        var insertGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        repo.FailOnInsertSamples = null;
        repo.OnInsertSamplesAsync = async (_, ct) =>
        {
            var call = Interlocked.Increment(ref insertCalls);
            if (call >= 2)
            {
                if (writer.State == DbWriterState.Replaying)
                {
                    sawReplaying = true;
                }

                await insertGate.Task.WaitAsync(ct);
            }
        };

        await WaitUntilAsync(() => writer.NextReconnectAt is { } next && next > time.GetUtcNow());
        time.Advance(TimeSpan.FromSeconds(30));
        await WaitUntilAsync(() => writer.State == DbWriterState.Replaying && insertCalls >= 2);
        metrics.RecordObservableInstruments();
        Assert.Contains(metrics.Measurements, m => m.InstrumentName == IpsMetricNames.DbReplayActive && m.Value == 1.0);
        Assert.Contains(metrics.Measurements, m => m.InstrumentName == IpsMetricNames.DbOutageActive && m.Value == 0.0);

        insertGate.SetResult();
        await WaitUntilAsync(() => writer.State == DbWriterState.Healthy && repo.Samples.Count == 6);
        Assert.True(sawReplaying);
        Assert.Equal(0, spool.TotalWriteCalls);

        metrics.RecordObservableInstruments();
        Assert.Contains(metrics.Measurements, m => m.InstrumentName == IpsMetricNames.DbReconnectAttempts && m.Value >= 1.0);
        Assert.Equal(0.0, metrics.Measurements.Last(m => m.InstrumentName == IpsMetricNames.DbOutageActive).Value);
        Assert.Equal(0.0, metrics.Measurements.Last(m => m.InstrumentName == IpsMetricNames.DbReplayActive).Value);
    }

    [Fact]
    public async Task PoisonPillDataErrorDropsOnlyFailingBatchAndKeepsWriterHealthy()
    {
        var time = new FakeTimeProvider(T0);
        var resource = IpsResourceInfo.Create(time);
        using var telemetry = new IpsTelemetry(resource);
        using var metrics = new TestMetricCollector(telemetry.Meter.Name, meterFilter: telemetry.Meter);
        var logger = new RecordingLogger();

        var options = CreateOptions(batchSize: 2, flushIntervalMs: 1000);
        await using var repo = new FakeTagHistoryRepository();
        var batchCalls = 0;
        repo.OnInsertSamplesAsync = (batch, _) =>
        {
            if (Interlocked.Increment(ref batchCalls) == 1)
            {
                throw new PostgresException("invalid input syntax", "ERROR", "ERROR", "22P02");
            }

            return Task.CompletedTask;
        };

        await using var writer = new TagHistoryWriter(repo, options, time, telemetry, logger);
        var sessionId = UuidV7.NewGuid(time);
        await writer.StartAsync(CreateSession(sessionId, "Poison_Pill"), []);

        // Batch 1 fails with 22P02 and is dropped; Batch 2 succeeds.
        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 0, 10)));
        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 1, 11)));
        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 2, 12)));
        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 3, 13)));

        await WaitUntilAsync(() => repo.Samples.Count == 2);
        Assert.Equal(DbWriterState.Healthy, writer.State);
        Assert.Equal([12L, 13L], repo.Samples.OrderBy(static s => s.Time).Select(static s => s.ValueInt!.Value).ToArray());
        Assert.Equal(2.0, metrics.Measurements.Where(static m => m.InstrumentName == IpsMetricNames.DbSamplesDropped && m.Tags.Contains(new KeyValuePair<string, object?>(IpsTelemetryAttributes.Reason, "permanent"))).Sum(static m => m.Value));
        Assert.True(logger.CountEvent(IpsEventIds.DbPermanentDataError.Id) >= 1);
    }

    [Theory]
    [InlineData("28P01")]
    [InlineData("3D000")]
    [InlineData("42501")]
    [InlineData("42P01")]
    public async Task PermanentFatalAuthSchemaOrPrivilegeErrorStopsImmediatelyAndFiresFatalEvent(string sqlState)
    {
        var time = new FakeTimeProvider(T0);
        var options = CreateOptions(batchSize: 1, flushIntervalMs: 1000);
        await using var repo = new FakeTagHistoryRepository
        {
            FailOnInsertSamples = new PostgresException("fatal db error", "FATAL", "FATAL", sqlState),
        };

        await using var writer = new TagHistoryWriter(repo, options, time);
        var fatalTcs = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        writer.FatalFailure += ex => fatalTcs.TrySetResult(ex);

        var sessionId = UuidV7.NewGuid(time);
        await writer.StartAsync(CreateSession(sessionId, "Fatal_Mid_Run"), []);

        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 0, 1)));
        var fatalEx = await fatalTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsType<PostgresException>(fatalEx);
        Assert.Equal(DbWriterState.Failed, writer.State);
        Assert.False(writer.TryEnqueueSample(Sample(sessionId, 1, 2)));
        await Assert.ThrowsAsync<PostgresException>(() => writer.CompleteAsync(SessionStatus.Completed));
    }

    [Theory]
    [InlineData("53100")]
    [InlineData("53200")]
    public async Task ResourcePressureErrorsTransitionToDegradedWithLoudAlert(string sqlState)
    {
        var time = new FakeTimeProvider(T0);
        var logger = new RecordingLogger();
        var options = CreateOptions(batchSize: 1, flushIntervalMs: 1000);
        await using var repo = new FakeTagHistoryRepository
        {
            FailOnInsertSamples = new PostgresException("disk full / oom", "ERROR", "ERROR", sqlState),
        };

        await using var writer = new TagHistoryWriter(repo, options, time, logger: logger);
        var sessionId = UuidV7.NewGuid(time);
        await writer.StartAsync(CreateSession(sessionId, "Resource_Pressure"), []);

        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 0, 1)));
        await WaitUntilAsync(() => writer.State == DbWriterState.Degraded);
        Assert.True(logger.CountEvent(IpsEventIds.DbResourcePressureAlert.Id) >= 1);
    }

    [Fact]
    public async Task SpillsOverflowSamplesWhileProtectingWriteAuditBufferUnderFlood()
    {
        var time = new FakeTimeProvider(T0);
        var resource = IpsResourceInfo.Create(time);
        using var telemetry = new IpsTelemetry(resource);
        using var metrics = new TestMetricCollector(telemetry.Meter.Name, meterFilter: telemetry.Meter);

        var options = CreateOptions(
            batchSize: 2,
            flushIntervalMs: 1000,
            memoryBufferCapacity: 5,
            writeBufferCapacity: 5,
            spoolMaxMb: 256,
            replayBatchDelayMs: 0);

        await using var repo = new FakeTagHistoryRepository
        {
            FailOnInsertSamples = new NpgsqlException("down", new IOException("reset")),
            FailOnInsertWrites = new NpgsqlException("down", new IOException("reset")),
        };
        var spool = new InMemorySampleSpool();

        await using var writer = new TagHistoryWriter(repo, options, time, telemetry, spool: spool, jitterRandom: static () => 0.5);
        var sessionId = UuidV7.NewGuid(time);
        await writer.StartAsync(CreateSession(sessionId, "Flood_Test"), []);

        // Trigger Degraded state.
        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 0, 0)));
        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 1, 1)));
        await WaitUntilAsync(() => writer.State == DbWriterState.Degraded);

        // Enqueue 4 write audits and flood 50 samples while Degraded.
        var writeIds = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            var wid = UuidV7.NewGuid(time);
            writeIds.Add(wid);
            Assert.True(writer.TryEnqueueWriteAudit(new WriteAuditRecord(wid, T0.AddSeconds(i), sessionId, 1, i.ToString(CultureInfo.InvariantCulture), 6, true, true, null)));
        }

        for (var i = 2; i < 52; i++)
        {
            Assert.True(writer.TryEnqueueSample(Sample(sessionId, i, i)));
        }

        await WaitUntilAsync(() => writer.SpoolBytes > 0);
        metrics.RecordObservableInstruments();
        Assert.Contains(metrics.Measurements, m => m.InstrumentName == IpsMetricNames.DbSpoolBytes && m.Value > 0);

        // Recover DB and verify all 52 samples and all 4 writes are committed and spool cleaned up.
        repo.FailOnInsertSamples = null;
        repo.FailOnInsertWrites = null;
        time.Advance(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => repo.Samples.Count == 52 && repo.Writes.Count == 4 && writer.State == DbWriterState.Healthy);

        Assert.All(writeIds, wid => Assert.Contains(repo.Writes, w => w.WriteId == wid));
        Assert.Equal(0, writer.SpoolBytes);
        Assert.Empty(spool.PendingSessionIds);
    }

    [Fact]
    public async Task DropOldestSpoolEvictionRecordsExactOverflowDroppedCount()
    {
        var time = new FakeTimeProvider(T0);
        var resource = IpsResourceInfo.Create(time);
        using var telemetry = new IpsTelemetry(resource);
        using var metrics = new TestMetricCollector(telemetry.Meter.Name, meterFilter: telemetry.Meter);
        var logger = new RecordingLogger();

        var options = CreateOptions(batchSize: 2, flushIntervalMs: 1000, memoryBufferCapacity: 4, writeBufferCapacity: 4, replayBatchDelayMs: 0);
        await using var repo = new FakeTagHistoryRepository
        {
            FailOnInsertSamples = new NpgsqlException("down", new IOException("reset")),
        };
        var spool = new InMemorySampleSpool(maxSegmentBytes: 400, maxSessionBytes: 1200);

        await using var writer = new TagHistoryWriter(repo, options, time, telemetry, logger, spool: spool, jitterRandom: static () => 0.5);
        var sessionId = UuidV7.NewGuid(time);
        await writer.StartAsync(CreateSession(sessionId, "Evict_Writer"), []);

        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 0, 0)));
        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 1, 1)));
        await WaitUntilAsync(() => writer.State == DbWriterState.Degraded);

        var totalSamples = 40;
        for (var i = 2; i < totalSamples; i++)
        {
            Assert.True(writer.TryEnqueueSample(Sample(sessionId, i, i)));
        }

        await WaitUntilAsync(() => logger.CountEvent(IpsEventIds.DbSpoolSegmentEvicted.Id) >= 1);

        repo.FailOnInsertSamples = null;
        time.Advance(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => writer.State == DbWriterState.Healthy && writer.SpoolBytes == 0);

        var droppedOverflow = (long)metrics.Measurements
            .Where(static m => m.InstrumentName == IpsMetricNames.DbSamplesDropped && m.Tags.Contains(new KeyValuePair<string, object?>(IpsTelemetryAttributes.Reason, "overflow")))
            .Sum(static m => m.Value);
        Assert.True(droppedOverflow > 0);
        Assert.Equal(totalSamples, repo.Samples.Count + droppedOverflow);
    }

    [Fact]
    public async Task LocalSpoolDiskErrorFallsBackToInMemoryDropOldestRingBuffer()
    {
        var time = new FakeTimeProvider(T0);
        var resource = IpsResourceInfo.Create(time);
        using var telemetry = new IpsTelemetry(resource);
        using var metrics = new TestMetricCollector(telemetry.Meter.Name, meterFilter: telemetry.Meter);
        var logger = new RecordingLogger();

        var options = CreateOptions(batchSize: 1, flushIntervalMs: 1000, memoryBufferCapacity: 4, writeBufferCapacity: 4, replayBatchDelayMs: 0);
        await using var repo = new FakeTagHistoryRepository
        {
            FailOnInsertSamples = new NpgsqlException("down", new IOException("reset")),
        };
        var spool = new InMemorySampleSpool { FailOnWrite = new IOException("local disk full") };

        await using var writer = new TagHistoryWriter(repo, options, time, telemetry, logger, spool: spool, jitterRandom: static () => 0.5);
        var sessionId = UuidV7.NewGuid(time);
        await writer.StartAsync(CreateSession(sessionId, "Disk_Fallback"), []);

        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 0, 0)));
        await WaitUntilAsync(() => writer.State == DbWriterState.Degraded);

        for (var i = 1; i <= 10; i++)
        {
            Assert.True(writer.TryEnqueueSample(Sample(sessionId, i, i)));
        }

        await WaitUntilAsync(() => logger.CountEvent(IpsEventIds.DbSpoolDiskErrorFallback.Id) >= 1);

        // Recover DB => newest 4 samples survive and flush cleanly.
        repo.FailOnInsertSamples = null;
        time.Advance(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => writer.State == DbWriterState.Healthy && repo.Samples.Count == 4);
        Assert.Equal([7L, 8L, 9L, 10L], repo.Samples.OrderBy(static s => s.Time).Select(static s => s.ValueInt!.Value).ToArray());

        var droppedOverflow = (long)metrics.Measurements
            .Where(static m => m.InstrumentName == IpsMetricNames.DbSamplesDropped && m.Tags.Contains(new KeyValuePair<string, object?>(IpsTelemetryAttributes.Reason, "overflow")))
            .Sum(static m => m.Value);
        Assert.Equal(7L, droppedOverflow);
    }

    [Fact]
    public async Task ExponentialBackoffScalesFromMinToMaxWithJitterAndResetsAfterSuccess()
    {
        var time = new TrackingFakeTimeProvider(T0);
        var options = CreateOptions(batchSize: 1, flushIntervalMs: 60_000, reconnectMinDelayMs: 1000, reconnectMaxDelayMs: 30_000, replayBatchDelayMs: 0);
        var attemptTimes = new ConcurrentQueue<DateTimeOffset>();

        await using var repo = new FakeTagHistoryRepository();
        var fail = 1;
        repo.OnInsertSamplesAsync = (_, _) =>
        {
            attemptTimes.Enqueue(time.GetUtcNow());
            if (Volatile.Read(ref fail) != 0)
            {
                throw new NpgsqlException("down", new IOException("reset"));
            }

            return Task.CompletedTask;
        };

        // jitter = 0.5 => exact 1.0x multiplier for deterministic schedule checks.
        await using var writer = new TagHistoryWriter(repo, options, time, jitterRandom: static () => 0.5);
        var sessionId = UuidV7.NewGuid(time);
        await writer.StartAsync(CreateSession(sessionId, "Backoff_Test"), []);

        var timersBefore = time.TotalOneShotTimerCount;
        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 0, 1)));
        await WaitUntilAsync(() =>
            attemptTimes.Count == 1
            && writer.NextReconnectAt is { } next
            && next > time.GetUtcNow()
            && time.TotalOneShotTimerCount > timersBefore);

        var nextSummary = T0.AddSeconds(30);

        // Expected delays: 1s, 2s, 4s, 8s, 16s, 30s, 30s
        int[] expectedSeconds = [1, 2, 4, 8, 16, 30, 30];
        foreach (var delaySec in expectedSeconds)
        {
            var countBefore = attemptTimes.Count;
            var next = writer.NextReconnectAt!.Value;
            Assert.Equal(time.GetUtcNow().AddSeconds(delaySec), next);
            var beforeEdge = next - TimeSpan.FromMilliseconds(100);

            // Step cleanly through any 30s OutageSummaryInterval wake before advancing to the reconnect edge.
            while (nextSummary <= beforeEdge)
            {
                timersBefore = time.TotalOneShotTimerCount;
                time.Advance(nextSummary - time.GetUtcNow());
                await WaitUntilAsync(() => time.TotalOneShotTimerCount > timersBefore);
                nextSummary = nextSummary.AddSeconds(30);
            }

            var remainingToBeforeEdge = beforeEdge - time.GetUtcNow();
            if (remainingToBeforeEdge > TimeSpan.Zero)
            {
                time.Advance(remainingToBeforeEdge);
            }

            await Task.Delay(25);
            Assert.Equal(countBefore, attemptTimes.Count);

            timersBefore = time.TotalOneShotTimerCount;
            time.Advance(TimeSpan.FromMilliseconds(100));
            await WaitUntilAsync(() =>
                attemptTimes.Count == countBefore + 1
                && writer.NextReconnectAt is { } updated
                && updated > time.GetUtcNow()
                && time.TotalOneShotTimerCount > timersBefore);
        }

        // Recover for one write => resets backoff to 1s.
        Volatile.Write(ref fail, 0);
        var recoveryTarget = writer.NextReconnectAt!.Value;
        while (nextSummary < recoveryTarget)
        {
            timersBefore = time.TotalOneShotTimerCount;
            time.Advance(nextSummary - time.GetUtcNow());
            await WaitUntilAsync(() => time.TotalOneShotTimerCount > timersBefore);
            nextSummary = nextSummary.AddSeconds(30);
        }

        time.Advance(recoveryTarget - time.GetUtcNow());
        await WaitUntilAsync(() => writer.State == DbWriterState.Healthy && repo.Samples.Count == 1);

        // Trigger a new outage and confirm first retry happens after 1s (not 30s).
        Volatile.Write(ref fail, 1);
        var beforeNewOutage = attemptTimes.Count;
        timersBefore = time.TotalOneShotTimerCount;
        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 1, 2)));
        await WaitUntilAsync(() =>
            attemptTimes.Count == beforeNewOutage + 1
            && writer.NextReconnectAt is { } next2
            && next2 > time.GetUtcNow()
            && time.TotalOneShotTimerCount > timersBefore);

        time.Advance(TimeSpan.FromMilliseconds(1000));
        await WaitUntilAsync(() => attemptTimes.Count == beforeNewOutage + 2);
    }

    [Theory]
    [InlineData(0.0, 800)]
    [InlineData(1.0, 1200)]
    public async Task ExponentialBackoffAppliesPlusMinusTwentyPercentJitter(double jitterSample, int expectedFirstRetryMs)
    {
        var time = new FakeTimeProvider(T0);
        var options = CreateOptions(batchSize: 1, flushIntervalMs: 60_000, reconnectMinDelayMs: 1000, reconnectMaxDelayMs: 30_000, replayBatchDelayMs: 0);
        var attemptCount = 0;

        await using var repo = new FakeTagHistoryRepository
        {
            OnInsertSamplesAsync = (_, _) =>
            {
                Interlocked.Increment(ref attemptCount);
                throw new NpgsqlException("down", new IOException("reset"));
            },
        };

        await using var writer = new TagHistoryWriter(repo, options, time, jitterRandom: () => jitterSample);
        var sessionId = UuidV7.NewGuid(time);
        await writer.StartAsync(CreateSession(sessionId, "Jitter_Test"), []);

        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 0, 1)));
        await WaitUntilAsync(() => Volatile.Read(ref attemptCount) == 1 && writer.NextReconnectAt is { } next && next > time.GetUtcNow());
        Assert.Equal(T0.AddMilliseconds(expectedFirstRetryMs), writer.NextReconnectAt);
    }

    [Fact]
    public async Task ReplaysSpoolChronologicallyInThrottledBatchesWithSpansAndSurvivesMidReplayOutage()
    {
        var time = new FakeTimeProvider(T0);
        var resource = IpsResourceInfo.Create(time);
        using var telemetry = new IpsTelemetry(resource);
        using var activities = new TestActivityCollector(telemetry.ActivitySource.Name);

        var options = CreateOptions(
            batchSize: 2,
            flushIntervalMs: 60_000,
            memoryBufferCapacity: 2,
            writeBufferCapacity: 5,
            replayBatchSize: 2,
            replayBatchDelayMs: 50,
            reconnectMinDelayMs: 1000,
            reconnectMaxDelayMs: 30_000);

        await using var repo = new FakeTagHistoryRepository();
        var failSamples = true;
        var batchCounter = 0;
        var failOnBatchNumber = 0;
        var observedOrder = new List<long>();
        repo.OnInsertSamplesAsync = (batch, _) =>
        {
            if (failSamples)
            {
                throw new NpgsqlException("down", new IOException("reset"));
            }

            var current = Interlocked.Increment(ref batchCounter);
            if (failOnBatchNumber > 0 && current == failOnBatchNumber)
            {
                failSamples = true;
                throw new NpgsqlException("mid-replay drop", new IOException("reset"));
            }

            lock (observedOrder)
            {
                foreach (var s in batch)
                {
                    observedOrder.Add(s.ValueInt!.Value);
                }
            }

            return Task.CompletedTask;
        };

        var spool = new InMemorySampleSpool(maxSegmentBytes: 850, maxSessionBytes: 100_000);
        await using var writer = new TagHistoryWriter(repo, options, time, telemetry, spool: spool, jitterRandom: static () => 0.5);
        var sessionId = UuidV7.NewGuid(time);
        await writer.StartAsync(CreateSession(sessionId, "Replay_Test"), []);

        // Trigger Degraded and spill 6 samples + keep 2 in memory (total 8: values 0..7).
        for (var i = 0; i < 8; i++)
        {
            Assert.True(writer.TryEnqueueSample(Sample(sessionId, i, i)));
            if (i == 1)
            {
                await WaitUntilAsync(() => writer.State == DbWriterState.Degraded);
            }
        }

        await WaitUntilAsync(() => spool.GetSegments(sessionId).Count >= 2);
        var initialSegCount = spool.GetSegments(sessionId).Count;

        // Mid-replay failure on batch 2 => segment must NOT be deleted.
        failSamples = false;
        failOnBatchNumber = 2;
        await WaitUntilAsync(() => writer.NextReconnectAt is { } next && next > time.GetUtcNow());
        time.Advance(TimeSpan.FromSeconds(1));
        for (var step = 0; step < 30 && !(Volatile.Read(ref batchCounter) >= 2 && writer.State == DbWriterState.Degraded); step++)
        {
            await Task.Delay(15);
            time.Advance(TimeSpan.FromMilliseconds(50));
        }

        await WaitUntilAsync(() => batchCounter >= 2 && writer.State == DbWriterState.Degraded && writer.NextReconnectAt is { } next && next > time.GetUtcNow());
        Assert.Equal(initialSegCount, spool.GetSegments(sessionId).Count);

        // Now allow full recovery => advance time for reconnect and 50ms inter-batch replay delays.
        failOnBatchNumber = 0;
        failSamples = false;
        time.Advance(TimeSpan.FromSeconds(1));
        for (var step = 0; step < 30 && writer.State != DbWriterState.Healthy; step++)
        {
            await Task.Delay(15);
            time.Advance(TimeSpan.FromMilliseconds(50));
        }

        await WaitUntilAsync(() => writer.State == DbWriterState.Healthy && repo.Samples.Count == 8);
        Assert.Empty(spool.PendingSessionIds);
        Assert.Contains(activities.Activities, static a => a.OperationName == IpsActivityNames.DbReplaySegment && a.Kind == ActivityKind.Client);
        Assert.Equal([0L, 1L, 2L, 3L, 4L, 5L, 6L, 7L], repo.Samples.OrderBy(static s => s.Time).Select(static s => s.ValueInt!.Value).ToArray());
    }

    [Fact]
    public async Task OfflineStartDefersMigrationThenSessionUpsertAndFailsFastOnPermanentAuthError()
    {
        var time = new FakeTimeProvider(T0);
        var options = CreateOptions(allowOfflineStart: true, batchSize: 1, flushIntervalMs: 1000);
        var callOrder = new List<string>();

        // 1) Permanent auth error still throws even with AllowOfflineStart=true.
        await using (var authFailRepo = new FakeTagHistoryRepository
        {
            FailOnRegister = new PostgresException("bad password", "FATAL", "FATAL", "28P01"),
        })
        {
            var authMigrator = new FakeSchemaMigrator { ResultToReturn = new SchemaMigrationResult(true, [], null) };
            await using var writer = new TagHistoryWriter(authFailRepo, options, time, schemaMigrator: authMigrator);
            await Assert.ThrowsAsync<PostgresException>(() => writer.StartAsync(CreateSession(UuidV7.NewGuid(time), "Auth_Fail"), []));
        }

        // 2) Transient startup failure starts in Degraded, then bootstraps (1) migrate -> (2) register -> (3) replay.
        await using var repo = new FakeTagHistoryRepository();
        var dbUp = false;
        repo.OnRegisterAsync = (_, _, _) =>
        {
            callOrder.Add("register");
            return Task.CompletedTask;
        };
        repo.OnInsertSamplesAsync = (_, _) =>
        {
            callOrder.Add("insert");
            return Task.CompletedTask;
        };

        var migrator = new FakeSchemaMigrator
        {
            OnMigrateAsync = (_, _) =>
            {
                if (!dbUp)
                {
                    return Task.FromResult(new SchemaMigrationResult(
                        false,
                        [],
                        "connection refused",
                        new NpgsqlException("refused", new IOException("refused"))));
                }

                callOrder.Add("migrate");
                return Task.FromResult(new SchemaMigrationResult(true, ["001_initial_schema.sql"], null));
            },
        };

        var spool = new InMemorySampleSpool();
        await using var offlineWriter = new TagHistoryWriter(repo, options, time, spool: spool, schemaMigrator: migrator, jitterRandom: static () => 0.5);
        var sessionId = UuidV7.NewGuid(time);
        var tag = new SessionTagRecord(sessionId, 1, "PLC.V", "V", "PLC", "HR:0", "UINT16", "ABCD", 1m, 0m, "V", "EveryPoll", null);

        await offlineWriter.StartAsync(CreateSession(sessionId, "Offline_Start"), [tag]);
        Assert.Equal(DbWriterState.Degraded, offlineWriter.State);
        Assert.True(offlineWriter.TryEnqueueSample(Sample(sessionId, 0, 42)));

        dbUp = true;
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => offlineWriter.State == DbWriterState.Healthy && repo.Samples.Count == 1);

        Assert.Equal(["migrate", "register", "insert"], callOrder);
        Assert.Single(repo.Sessions);
        Assert.Single(repo.SessionTags);
    }

    [Fact]
    public async Task GracefulShutdownDumpsToSpoolWhenDegradedOrTimedOutAndRecordsSummary()
    {
        var time = new FakeTimeProvider(T0);
        var logger = new RecordingLogger();
        var options = CreateOptions(batchSize: 10, flushIntervalMs: 60_000, shutdownFlushTimeoutMs: 5000);

        // Case A: Degraded shutdown dumps immediately with completed session.json + summary notice.
        await using (var repo = new FakeTagHistoryRepository
        {
            FailOnInsertSamples = new NpgsqlException("down", new IOException("reset")),
            FailOnInsertWrites = new NpgsqlException("down", new IOException("reset")),
        })
        {
            var spool = new InMemorySampleSpool();
            await using var writer = new TagHistoryWriter(repo, options, time, logger: logger, spool: spool, jitterRandom: static () => 0.5);
            var sessionId = UuidV7.NewGuid(time);
            await writer.StartAsync(CreateSession(sessionId, "Shutdown_Degraded"), []);

            Assert.True(writer.TryEnqueueSample(Sample(sessionId, 0, 1)));
            Assert.True(writer.TryEnqueueSample(Sample(sessionId, 1, 2)));
            Assert.True(writer.TryEnqueueWriteAudit(new WriteAuditRecord(UuidV7.NewGuid(time), T0, sessionId, 1, "9", 6, true, true, null)));

            // Force Degraded transition before shutdown.
            time.Advance(TimeSpan.FromSeconds(60));
            await WaitUntilAsync(() => writer.State == DbWriterState.Degraded);

            await writer.CompleteAsync(SessionStatus.Completed);

            var summary = writer.LastShutdownSummary;
            Assert.NotNull(summary);
            Assert.True(summary.HasPendingSpool);
            Assert.Equal(2, summary.SamplesSpooled);
            Assert.Equal(1, summary.WritesSpooled);
            Assert.Equal(SessionStatus.Completed, spool.GetMetadata(sessionId)?.Session.Status);
            Assert.NotNull(spool.GetMetadata(sessionId)?.Session.EndedAt);
            Assert.True(logger.CountEvent(IpsEventIds.DbShutdownSummary.Id) >= 1);
            Assert.True(logger.CountEvent(IpsEventIds.DbShutdownSpooledNotice.Id) >= 1);
        }

        // Case B: Stalled Healthy DB flush aborted via cancellation token dumps remaining memory buffer to spool.
        await using (var stalledRepo = new FakeTagHistoryRepository())
        {
            var blockTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stalledRepo.OnInsertSamplesAsync = async (_, ct) => await blockTcs.Task.WaitAsync(ct);

            var spool = new InMemorySampleSpool();
            await using var writer = new TagHistoryWriter(stalledRepo, options, time, spool: spool);
            var sessionId = UuidV7.NewGuid(time);
            await writer.StartAsync(CreateSession(sessionId, "Shutdown_Abort"), []);

            Assert.True(writer.TryEnqueueSample(Sample(sessionId, 0, 99)));
            using var abortCts = new CancellationTokenSource();
            var completeTask = writer.CompleteAsync(SessionStatus.Completed, abortCts.Token);
            await Task.Delay(30);
            await abortCts.CancelAsync();

            await completeTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(writer.LastShutdownSummary);
            Assert.True(writer.LastShutdownSummary.HasPendingSpool);
            Assert.Equal(1, writer.LastShutdownSummary.SamplesSpooled);
        }

        // Case C: Degraded shutdown with zero buffered/spooled rows must not leave an orphan session.json folder.
        await using (var emptyOfflineRepo = new FakeTagHistoryRepository
        {
            FailOnRegister = new NpgsqlException("refused", new IOException("refused")),
        })
        {
            var offlineOptions = CreateOptions(allowOfflineStart: true, batchSize: 10, flushIntervalMs: 60_000);
            var spool = new InMemorySampleSpool();
            await using var writer = new TagHistoryWriter(emptyOfflineRepo, offlineOptions, time, spool: spool, jitterRandom: static () => 0.5);
            var sessionId = UuidV7.NewGuid(time);
            await writer.StartAsync(CreateSession(sessionId, "Empty_Degraded_Shutdown"), []);
            Assert.Equal(DbWriterState.Degraded, writer.State);

            await writer.CompleteAsync(SessionStatus.Completed);

            Assert.NotNull(writer.LastShutdownSummary);
            Assert.False(writer.LastShutdownSummary.HasPendingSpool);
            Assert.Null(writer.LastShutdownSummary.SpoolSessionPath);
            Assert.Empty(spool.PendingSessionIds);
            Assert.Equal(0, spool.TotalSaveMetadataCalls);
        }
    }

    [Fact]
    public async Task CompleteAsyncWhileReplayingSkipsThrottleDelayAndCompletesCleanly()
    {
        var time = new TrackingFakeTimeProvider(T0);
        var options = CreateOptions(
            allowOfflineStart: true,
            flushIntervalMs: 1000,
            reconnectMinDelayMs: 1000,
            reconnectMaxDelayMs: 1000,
            replayBatchSize: 1,
            replayBatchDelayMs: 5000);

        var dbOnline = 0;
        await using var repo = new FakeTagHistoryRepository
        {
            OnRegisterAsync = (_, _, _) =>
            {
                if (Volatile.Read(ref dbOnline) == 0)
                {
                    throw new NpgsqlException("refused", new IOException("refused"));
                }

                return Task.CompletedTask;
            },
        };

        await using var writer = new TagHistoryWriter(
            repo,
            options,
            time,
            jitterRandom: static () => 0.5);

        var sessionId = UuidV7.NewGuid(time);
        await writer.StartAsync(CreateSession(sessionId, "Replay_Shutdown_Test"), []);
        Assert.Equal(DbWriterState.Degraded, writer.State);

        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 0, 10)));
        Assert.True(writer.TryEnqueueSample(Sample(sessionId, 1, 20)));

        // Bring DB online and advance past the deterministic 1000ms reconnect delay.
        Volatile.Write(ref dbOnline, 1);
        time.Advance(TimeSpan.FromSeconds(1));

        // Batch 1 is inserted; worker now waits on the 5000ms replay throttle delay before Batch 2.
        await WaitUntilAsync(() =>
            repo.Samples.Count == 1
            && writer.State == DbWriterState.Replaying
            && time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(5000)) >= 1);

        // CompleteAsync must wake the replay throttle sleep without advancing fake time.
        await writer.CompleteAsync(SessionStatus.Completed).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(2, repo.Samples.Count);
        Assert.Equal(DbWriterState.Healthy, writer.State);
        var update = Assert.Single(repo.CompletionUpdates);
        Assert.Equal(SessionStatus.Completed, update.Status);
    }

    private static DatabaseOptions CreateOptions(
        bool allowOfflineStart = false,
        int batchSize = 500,
        int flushIntervalMs = 1000,
        int memoryBufferCapacity = 10_000,
        int writeBufferCapacity = 1000,
        int spoolMaxMb = 256,
        int reconnectMinDelayMs = 1000,
        int reconnectMaxDelayMs = 30_000,
        int replayBatchSize = 2000,
        int replayBatchDelayMs = 50,
        int shutdownFlushTimeoutMs = 5000) =>
        new(
            "Host=localhost;Database=ips",
            "Host=localhost;Database=ips",
            15, 30, 10,
            allowOfflineStart,
            NoAutoMigrate: false,
            "/tmp/ips-unused-spool",
            SpoolSegmentMb: 4,
            spoolMaxMb,
            batchSize,
            flushIntervalMs,
            memoryBufferCapacity,
            writeBufferCapacity,
            reconnectMinDelayMs,
            reconnectMaxDelayMs,
            replayBatchSize,
            replayBatchDelayMs,
            shutdownFlushTimeoutMs);

    private static SessionRecord CreateSession(Guid sessionId, string name) =>
        new(sessionId, name, T0, null, SessionStatus.Running, "0.1.0", "host-1", "sha256", "{}");

    private static TagSampleRecord Sample(Guid sessionId, int offsetSec, long value) =>
        new(T0.AddSeconds(offsetSec), sessionId, 1, SampleQuality.Good, null, null, value, null, null);

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Condition was not met within timeout.");
            }

            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly object _gate = new();
        private readonly List<(EventId EventId, LogLevel Level, string Message)> _entries = [];

        public int CountEvent(int eventId)
        {
            lock (_gate)
            {
                return _entries.Count(e => e.EventId.Id == eventId);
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
            lock (_gate)
            {
                _entries.Add((eventId, logLevel, formatter(state, exception)));
            }
        }
    }
}
