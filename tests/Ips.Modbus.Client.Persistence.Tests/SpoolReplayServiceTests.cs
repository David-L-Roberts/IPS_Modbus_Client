using System.Diagnostics;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.Client.Persistence;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Xunit;

namespace Ips.Modbus.Client.Persistence.Tests;

public sealed class SpoolReplayServiceTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 23, 5, 0, 0, TimeSpan.Zero);
    private readonly string _tempDir;

    public SpoolReplayServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ips-replay-tests-{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task ReturnsEmptyResultWhenNoPendingSessionsExist()
    {
        var time = new FakeTimeProvider(T0);
        var spool = new NdjsonSampleSpool(_tempDir);
        await using var repo = new FakeTagHistoryRepository();
        var options = CreateOptions(replayBatchSize: 2, replayBatchDelayMs: 10);

        var service = new SpoolReplayService(spool, repo, options, time);
        var result = await service.ReplayAllAsync();

        Assert.Null(result.ErrorMessage);
        Assert.Equal(0, result.SessionsSucceeded);
        Assert.Equal(0, result.SessionsFailed);
        Assert.Empty(result.Sessions);
    }

    [Fact]
    public async Task ReplaysMultiplePendingSessionsChronologicallyAppliesCompletionMetadataAndCleansFolders()
    {
        var time = new FakeTimeProvider(T0);
        var resource = IpsResourceInfo.Create(time);
        using var telemetry = new IpsTelemetry(resource);
        using var activities = new TestActivityCollector(telemetry.ActivitySource.Name);

        var spool = new NdjsonSampleSpool(_tempDir);

        // Session 1: crashed while running (ended_at == null, status == 'running')
        var id1 = UuidV7.NewGuid(time);
        var s1 = new SessionRecord(id1, "Crashed_Session", T0, null, SessionStatus.Running, "0.1.0", "host", "sha1", "{}");
        var t1 = new SessionTagRecord(id1, 1, "A.V", "V", "A", "HR:0", "UINT16", "ABCD", 1m, 0m, "V", "EveryPoll", null);
        await spool.SaveSessionMetadataAsync(new SpoolSessionMetadata(s1, [t1]));
        await spool.AppendWritesAsync(id1, [new WriteAuditRecord(UuidV7.NewGuid(time), T0, id1, 1, "10", 6, true, true, null)]);
        await spool.AppendSamplesAsync(id1,
        [
            new TagSampleRecord(T0, id1, 1, SampleQuality.Good, null, null, 1, null, null),
            new TagSampleRecord(T0.AddSeconds(1), id1, 1, SampleQuality.Good, null, null, 2, null, null),
            new TagSampleRecord(T0.AddSeconds(2), id1, 1, SampleQuality.Good, null, null, 3, null, null),
        ]);

        // Session 2: gracefully dumped on shutdown (ended_at set, status == 'completed')
        time.Advance(TimeSpan.FromMinutes(10));
        var id2 = UuidV7.NewGuid(time);
        var s2 = new SessionRecord(id2, "Graceful_Session", T0.AddMinutes(10), T0.AddMinutes(15), SessionStatus.Completed, "0.1.0", "host", "sha2", "{}");
        await spool.SaveSessionMetadataAsync(new SpoolSessionMetadata(s2, []));
        await spool.AppendSamplesAsync(id2,
        [
            new TagSampleRecord(T0.AddMinutes(11), id2, 1, SampleQuality.Good, null, null, 4, null, null),
        ]);

        await using var repo = new FakeTagHistoryRepository();
        var options = CreateOptions(replayBatchSize: 2, replayBatchDelayMs: 0);
        var service = new SpoolReplayService(spool, repo, options, time, telemetry);

        var result = await service.ReplayAllAsync();

        Assert.Null(result.ErrorMessage);
        Assert.Equal(2, result.SessionsSucceeded);
        Assert.Equal(0, result.SessionsFailed);
        Assert.Equal([id1, id2], result.Sessions.Select(static s => s.SessionId).ToArray());

        // Session 1 stays running (no completion update), Session 2 receives completion update.
        Assert.Equal(SessionStatus.Running, repo.Sessions.Single(s => s.SessionId == id1).Status);
        Assert.Equal(SessionStatus.Completed, repo.Sessions.Single(s => s.SessionId == id2).Status);
        Assert.Equal(T0.AddMinutes(15), repo.Sessions.Single(s => s.SessionId == id2).EndedAt);
        Assert.Single(repo.CompletionUpdates);
        Assert.Equal(id2, repo.CompletionUpdates[0].SessionId);

        Assert.Equal(4, repo.Samples.Count);
        Assert.Single(repo.Writes);
        Assert.Empty(await spool.ListPendingSessionsAsync());
        Assert.False(Directory.Exists(spool.GetSessionDirectory(id1)));
        Assert.False(Directory.Exists(spool.GetSessionDirectory(id2)));
        Assert.Contains(activities.Activities, static a => a.OperationName == IpsActivityNames.DbReplaySegment && a.Kind == ActivityKind.Client);
    }

    [Fact]
    public async Task InterruptedReplayLeavesFolderIntactAndSubsequentReplaySucceedsIdempotently()
    {
        var time = new FakeTimeProvider(T0);
        var spool = new NdjsonSampleSpool(_tempDir);
        var sessionId = UuidV7.NewGuid(time);
        var session = new SessionRecord(sessionId, "Retry_Replay", T0, T0.AddSeconds(30), SessionStatus.Completed, "0.1.0", "host", "sha", "{}");
        await spool.SaveSessionMetadataAsync(new SpoolSessionMetadata(session, []));
        await spool.AppendSamplesAsync(sessionId,
        [
            new TagSampleRecord(T0, sessionId, 1, SampleQuality.Good, null, null, 10, null, null),
            new TagSampleRecord(T0.AddSeconds(1), sessionId, 1, SampleQuality.Good, null, null, 20, null, null),
            new TagSampleRecord(T0.AddSeconds(2), sessionId, 1, SampleQuality.Good, null, null, 30, null, null),
        ]);

        await using var repo = new FakeTagHistoryRepository();
        var batchCalls = 0;
        repo.OnInsertSamplesAsync = (_, _) =>
        {
            if (Interlocked.Increment(ref batchCalls) == 2)
            {
                throw new NpgsqlException("network drop", new IOException("reset"));
            }

            return Task.CompletedTask;
        };

        var options = CreateOptions(replayBatchSize: 2, replayBatchDelayMs: 0);
        var service = new SpoolReplayService(spool, repo, options, time);

        var firstRun = await service.ReplayAllAsync();
        Assert.Equal(0, firstRun.SessionsSucceeded);
        Assert.Equal(1, firstRun.SessionsFailed);
        Assert.True(Directory.Exists(spool.GetSessionDirectory(sessionId)));

        // Retry with DB healthy => idempotent ON CONFLICT DO NOTHING leaves exact 3 rows and cleans folder.
        var secondRun = await service.ReplayAllAsync();
        Assert.Equal(1, secondRun.SessionsSucceeded);
        Assert.Equal(0, secondRun.SessionsFailed);
        Assert.Equal(3, repo.Samples.Count);
        Assert.False(Directory.Exists(spool.GetSessionDirectory(sessionId)));
    }

    [Fact]
    public async Task PoisonPillBatchInReplayDropsOnlyFailingBatchAndCleansSession()
    {
        var time = new FakeTimeProvider(T0);
        var resource = IpsResourceInfo.Create(time);
        using var telemetry = new IpsTelemetry(resource);
        using var metrics = new TestMetricCollector(telemetry.Meter.Name, meterFilter: telemetry.Meter);

        var spool = new NdjsonSampleSpool(_tempDir);
        var sessionId = UuidV7.NewGuid(time);
        await spool.SaveSessionMetadataAsync(new SpoolSessionMetadata(
            new SessionRecord(sessionId, "Poison_Replay", T0, null, SessionStatus.Running, "0.1.0", "host", "sha", "{}"),
            []));
        await spool.AppendSamplesAsync(sessionId,
        [
            new TagSampleRecord(T0, sessionId, 1, SampleQuality.Good, null, null, 1, null, null),
            new TagSampleRecord(T0.AddSeconds(1), sessionId, 1, SampleQuality.Good, null, null, 2, null, null),
            new TagSampleRecord(T0.AddSeconds(2), sessionId, 1, SampleQuality.Good, null, null, 3, null, null),
        ]);

        await using var repo = new FakeTagHistoryRepository();
        var batchCalls = 0;
        repo.OnInsertSamplesAsync = (_, _) =>
        {
            if (Interlocked.Increment(ref batchCalls) == 1)
            {
                throw new PostgresException("bad value", "ERROR", "ERROR", "22P02");
            }

            return Task.CompletedTask;
        };

        var options = CreateOptions(replayBatchSize: 2, replayBatchDelayMs: 0);
        var service = new SpoolReplayService(spool, repo, options, time, telemetry);

        var result = await service.ReplayAllAsync();
        Assert.Equal(1, result.SessionsSucceeded);
        Assert.Equal(2, result.Sessions[0].SamplesDroppedPermanent);
        Assert.Equal(1, result.Sessions[0].SamplesReplayed);
        Assert.Single(repo.Samples);
        Assert.Equal(3L, repo.Samples[0].ValueInt);
        Assert.False(Directory.Exists(spool.GetSessionDirectory(sessionId)));
        Assert.Equal(2.0, metrics.Measurements.Where(static m => m.InstrumentName == IpsMetricNames.DbSamplesDropped && m.Tags.Contains(new KeyValuePair<string, object?>(IpsTelemetryAttributes.Reason, "permanent"))).Sum(static m => m.Value));
    }

    private DatabaseOptions CreateOptions(int replayBatchSize, int replayBatchDelayMs) =>
        new(
            "Host=localhost;Database=ips",
            "Host=localhost;Database=ips",
            15, 30, 10, false, false,
            _tempDir,
            4, 256, 500, 1000, 10000, 1000, 1000, 30000,
            replayBatchSize,
            replayBatchDelayMs,
            5000);
}
