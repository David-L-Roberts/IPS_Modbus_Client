using System.Diagnostics;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.Client.Persistence;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Persistence.Tests;

public sealed class TagHistoryWriterTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 23, 1, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task RegistersSessionAndTagsFlushesOnBatchSizeAndIntervalCompletesAndEmitsTelemetry()
    {
        var time = new FakeTimeProvider(T0);
        var resource = IpsResourceInfo.Create(time);
        using var telemetry = new IpsTelemetry(resource);
        using var activities = new TestActivityCollector(telemetry.ActivitySource.Name);
        using var metrics = new TestMetricCollector(telemetry.Meter.Name, meterFilter: telemetry.Meter);

        var options = new DatabaseOptions(
            ConnectionString: "Host=localhost;Database=ips",
            SanitizedConnectionString: "Host=localhost;Database=ips",
            ConnectTimeoutSeconds: 15,
            CommandTimeoutSeconds: 30,
            MaxPoolSize: 10,
            AllowOfflineStart: false,
            NoAutoMigrate: false,
            SpoolDir: "/nonexistent/should-never-touch",
            SpoolSegmentMb: 4,
            SpoolMaxMb: 256,
            BatchSize: 3,
            FlushIntervalMs: 1000,
            MemoryBufferCapacity: 100,
            WriteBufferCapacity: 50,
            ReconnectMinDelayMs: 1000,
            ReconnectMaxDelayMs: 30000,
            ReplayBatchSize: 2000,
            ReplayBatchDelayMs: 50,
            ShutdownFlushTimeoutMs: 5000);

        await using var repo = new FakeTagHistoryRepository();
        await using var writer = new TagHistoryWriter(repo, options, time, telemetry);

        var sessionId = UuidV7.NewGuid(time);
        var session = new SessionRecord(
            sessionId,
            "Test_Session",
            T0,
            EndedAt: null,
            SessionStatus.Running,
            "0.1.0",
            "host-1",
            "abc123",
            "{\"schema_version\":\"1.0\"}");
        var tags = new[]
        {
            new SessionTagRecord(sessionId, 1, "PLC.Volt", "Volt", "PLC", "HR:0", "UINT16", "ABCD", 1m, 0m, "V", "OnChange", null),
            new SessionTagRecord(sessionId, 2, "PLC.Reset", "Reset", "PLC", "COIL:0", "BOOL", "ABCD", 1m, 0m, null, "None", "WO Tag"),
        };

        await writer.StartAsync(session, tags);
        Assert.Equal(DbWriterState.Healthy, writer.State);
        Assert.Single(repo.Sessions);
        Assert.Equal(2, repo.SessionTags.Count);
        Assert.Contains(repo.SessionTags, static t => t.TagName == "PLC.Reset");

        // Enqueue 3 samples == batch_size => flushes immediately without advancing timer.
        for (var i = 0; i < 3; i++)
        {
            Assert.True(writer.TryEnqueueSample(new TagSampleRecord(T0.AddMilliseconds(i * 10), sessionId, 1, SampleQuality.Good, null, null, 230 + i, null, null)));
        }

        await WaitUntilAsync(() => repo.Samples.Count == 3);
        Assert.Single(repo.SampleBatches);
        Assert.Equal(3, repo.SampleBatches[0].Count);

        // Enqueue 1 partial sample (< batch_size) => stays buffered until flush_interval_ms elapses.
        Assert.True(writer.TryEnqueueSample(new TagSampleRecord(T0.AddMilliseconds(500), sessionId, 1, SampleQuality.Good, null, null, 240, null, null)));
        await Task.Delay(30);
        Assert.Equal(3, repo.Samples.Count);

        time.Advance(TimeSpan.FromMilliseconds(1000));
        await WaitUntilAsync(() => repo.Samples.Count == 4);
        Assert.Equal(2, repo.SampleBatches.Count);
        Assert.Single(repo.SampleBatches[1]);

        // Enqueue write audit => persisted promptly.
        var writeId = UuidV7.NewGuid(time);
        Assert.True(writer.TryEnqueueWriteAudit(new WriteAuditRecord(writeId, T0.AddSeconds(1), sessionId, 2, "true", 5, Verified: null, Succeeded: true, ErrorDetail: null)));
        await WaitUntilAsync(() => repo.Writes.Count == 1);
        Assert.Equal(writeId, repo.Writes[0].WriteId);

        // CompleteAsync updates ended_at and status = 'completed'.
        time.Advance(TimeSpan.FromSeconds(5));
        await writer.CompleteAsync(SessionStatus.Completed);
        Assert.Single(repo.CompletionUpdates);
        Assert.Equal(SessionStatus.Completed, repo.CompletionUpdates[0].Status);
        Assert.Equal(T0.AddSeconds(6), repo.CompletionUpdates[0].EndedAt);
        Assert.Equal(4, writer.SamplesWritten);
        Assert.Equal(1, writer.WritesAudited);

        // Verify db.flush_batch Activity spans and metrics.
        Assert.Contains(activities.Activities, static a => a.OperationName == IpsActivityNames.DbFlushBatch && a.Kind == ActivityKind.Client);
        metrics.RecordObservableInstruments();
        Assert.Equal(4.0, metrics.Measurements.Where(static m => m.InstrumentName == IpsMetricNames.DbSamplesWritten).Sum(static m => m.Value));
        Assert.Equal(1.0, metrics.Measurements.Where(static m => m.InstrumentName == IpsMetricNames.DbWritesAudited).Sum(static m => m.Value));
        Assert.False(Directory.Exists(options.SpoolDir));
    }

    [Fact]
    public async Task RepeatedSessionNameRegistersDistinctSessionIds()
    {
        var time = new FakeTimeProvider(T0);
        var options = new DatabaseOptions(
            "Host=localhost;Database=ips",
            "Host=localhost;Database=ips",
            15, 30, 10, false, false, "/nonexistent", 4, 256, 500, 1000, 1000, 100, 1000, 30000, 2000, 50, 5000);

        await using var repo = new FakeTagHistoryRepository();
        var id1 = UuidV7.NewGuid(time);
        time.Advance(TimeSpan.FromMilliseconds(10));
        var id2 = UuidV7.NewGuid(time);

        await using (var writer1 = new TagHistoryWriter(repo, options, time))
        {
            await writer1.StartAsync(new SessionRecord(id1, "Same_Name", T0, null, SessionStatus.Running, "0.1.0", "h", "sha", "{}"), []);
            await writer1.CompleteAsync(SessionStatus.Completed);
        }

        await using (var writer2 = new TagHistoryWriter(repo, options, time))
        {
            await writer2.StartAsync(new SessionRecord(id2, "Same_Name", T0.AddMilliseconds(10), null, SessionStatus.Running, "0.1.0", "h", "sha", "{}"), []);
            await writer2.CompleteAsync(SessionStatus.Failed);
        }

        Assert.NotEqual(id1, id2);
        Assert.Equal(2, repo.Sessions.Count);
        Assert.Equal(SessionStatus.Completed, repo.Sessions.Single(s => s.SessionId == id1).Status);
        Assert.Equal(SessionStatus.Failed, repo.Sessions.Single(s => s.SessionId == id2).Status);
    }

    [Fact]
    public async Task WriterStopsAcceptingNewItemsAfterWorkerLoopFaults()
    {
        var time = new FakeTimeProvider(T0);
        var options = new DatabaseOptions(
            "Host=localhost;Database=ips",
            "Host=localhost;Database=ips",
            15, 30, 10, false, false, "/nonexistent", 4, 256, 1, 1000, 100, 100, 1000, 30000, 2000, 50, 5000);

        await using var repo = new FakeTagHistoryRepository
        {
            FailOnInsertSamples = new InvalidOperationException("simulated fatal write failure"),
        };

        await using var writer = new TagHistoryWriter(repo, options, time);
        var sessionId = UuidV7.NewGuid(time);
        await writer.StartAsync(new SessionRecord(sessionId, "Fault_Test", T0, null, SessionStatus.Running, "0.1.0", "h", "sha", "{}"), []);

        Assert.True(writer.TryEnqueueSample(new TagSampleRecord(T0, sessionId, 1, SampleQuality.Good, null, null, 1, null, null)));
        await WaitUntilAsync(() => writer.State == DbWriterState.Failed);

        Assert.False(writer.TryEnqueueSample(new TagSampleRecord(T0.AddSeconds(1), sessionId, 1, SampleQuality.Good, null, null, 2, null, null)));
        Assert.False(writer.TryEnqueueWriteAudit(new WriteAuditRecord(UuidV7.NewGuid(time), T0.AddSeconds(1), sessionId, 1, "2", 6, null, true, null)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.CompleteAsync(SessionStatus.Completed));
    }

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
}
