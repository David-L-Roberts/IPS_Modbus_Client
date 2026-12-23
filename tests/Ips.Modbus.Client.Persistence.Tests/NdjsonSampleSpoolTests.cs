using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.Client.Persistence;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Persistence.Tests;

public sealed class NdjsonSampleSpoolTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 23, 3, 0, 0, TimeSpan.Zero);
    private readonly string _tempDir;

    public NdjsonSampleSpoolTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ips-spool-tests-{Guid.NewGuid():N}");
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
    public async Task DoesNotCreateDirectoryUntilWrittenAndListsEmpty()
    {
        var spool = new NdjsonSampleSpool(_tempDir);

        Assert.False(Directory.Exists(_tempDir));
        var pending = await spool.ListPendingSessionsAsync();
        Assert.Empty(pending);
        Assert.False(Directory.Exists(_tempDir));
    }

    [Fact]
    public async Task RoundTripsMetadataSamplesWithSpecialFloatsAndWrites()
    {
        var time = new FakeTimeProvider(T0);
        var sessionId = UuidV7.NewGuid(time);
        var spool = new NdjsonSampleSpool(_tempDir);

        var session = new SessionRecord(
            sessionId,
            "Spool_RoundTrip",
            T0,
            EndedAt: null,
            SessionStatus.Running,
            "0.1.0",
            "field-host",
            "deadbeef",
            "{\"schema_version\":\"1.0\"}");
        var tags = new[]
        {
            new SessionTagRecord(sessionId, 1, "PLC.Temp", "Temp", "PLC", "HR:0", "FLOAT64", "ABCD", 1m, 0m, "C", "EveryPoll", null),
            new SessionTagRecord(sessionId, 2, "PLC.Cmd", "Cmd", "PLC", "COIL:1", "BOOL", "ABCD", 1m, 0m, null, "None", "Command"),
        };

        await spool.SaveSessionMetadataAsync(new SpoolSessionMetadata(session, tags));

        var samples = new[]
        {
            new TagSampleRecord(T0, sessionId, 1, SampleQuality.Good, null, double.NaN, null, null, null),
            new TagSampleRecord(T0.AddSeconds(1), sessionId, 1, SampleQuality.Good, null, double.PositiveInfinity, null, null, null),
            new TagSampleRecord(T0.AddSeconds(2), sessionId, 1, SampleQuality.Good, null, double.NegativeInfinity, null, null, null),
            new TagSampleRecord(T0.AddSeconds(3), sessionId, 1, SampleQuality.Good, null, null, 42, null, null),
            new TagSampleRecord(T0.AddSeconds(4), sessionId, 1, SampleQuality.Good, null, null, null, 123.456m, null),
            new TagSampleRecord(T0.AddSeconds(5), sessionId, 2, SampleQuality.Good, null, null, null, null, true),
            new TagSampleRecord(T0.AddSeconds(6), sessionId, 1, SampleQuality.BadTimeout, "timeout", null, null, null, null),
        };
        var writeId = UuidV7.NewGuid(time);
        var writes = new[]
        {
            new WriteAuditRecord(writeId, T0.AddSeconds(2), sessionId, 2, "true", 5, Verified: true, Succeeded: true, ErrorDetail: null),
        };

        await spool.AppendSamplesAsync(sessionId, samples);
        await spool.AppendWritesAsync(sessionId, writes);

        var sessionDir = Path.Combine(_tempDir, sessionId.ToString("D"));
        Assert.True(File.Exists(Path.Combine(sessionDir, "session.json")));
        Assert.True(File.Exists(Path.Combine(sessionDir, "samples-000001.ndjson")));
        Assert.True(File.Exists(Path.Combine(sessionDir, "writes-000002.ndjson")) || File.Exists(Path.Combine(sessionDir, "writes-000001.ndjson")));
        Assert.True(spool.GetSessionSizeBytes(sessionId) > 0);

        // Update session.json atomically with completion metadata.
        var completed = session with { EndedAt = T0.AddMinutes(5), Status = SessionStatus.Completed };
        await spool.SaveSessionMetadataAsync(new SpoolSessionMetadata(completed, tags));

        var loadedMeta = await spool.ReadSessionMetadataAsync(sessionId);
        Assert.NotNull(loadedMeta);
        Assert.Equal(SessionStatus.Completed, loadedMeta.Session.Status);
        Assert.Equal(T0.AddMinutes(5), loadedMeta.Session.EndedAt);
        Assert.Equal(2, loadedMeta.Tags.Count);

        var segments = await spool.ListSegmentsAsync(sessionId);
        Assert.Equal(2, segments.Count);

        var sampleSeg = Assert.Single(segments, static s => s.Kind == SpoolSegmentKind.Samples);
        var loadedSamples = await spool.ReadSampleSegmentAsync(sessionId, sampleSeg);
        Assert.Equal(7, loadedSamples.Count);
        Assert.True(double.IsNaN(loadedSamples[0].ValueDouble!.Value));
        Assert.True(double.IsPositiveInfinity(loadedSamples[1].ValueDouble!.Value));
        Assert.True(double.IsNegativeInfinity(loadedSamples[2].ValueDouble!.Value));
        Assert.Equal(42L, loadedSamples[3].ValueInt);
        Assert.Equal(123.456m, loadedSamples[4].ValueNumeric);
        Assert.True(loadedSamples[5].ValueBool);
        Assert.Equal(SampleQuality.BadTimeout, loadedSamples[6].Quality);
        Assert.Equal("timeout", loadedSamples[6].QualityDetail);

        var writeSeg = Assert.Single(segments, static s => s.Kind == SpoolSegmentKind.Writes);
        var loadedWrites = await spool.ReadWriteSegmentAsync(sessionId, writeSeg);
        Assert.Single(loadedWrites);
        Assert.Equal(writeId, loadedWrites[0].WriteId);
        Assert.True(loadedWrites[0].Verified);

        // Delete session cleans up the folder completely.
        await spool.DeleteSessionAsync(sessionId);
        Assert.False(Directory.Exists(sessionDir));
        Assert.Equal(0, spool.GetSessionSizeBytes(sessionId));
    }

    [Fact]
    public async Task RotatesSegmentsAndEvictsOldestClosedSampleSegmentsWhileProtectingWrites()
    {
        var time = new FakeTimeProvider(T0);
        var sessionId = UuidV7.NewGuid(time);
        var spool = new NdjsonSampleSpool(_tempDir, maxSegmentBytes: 450, maxSessionBytes: 1500);

        var session = new SessionRecord(sessionId, "Evict_Test", T0, null, SessionStatus.Running, "0.1.0", "h", "sha", "{}");
        await spool.SaveSessionMetadataAsync(new SpoolSessionMetadata(session, []));

        var writeId = UuidV7.NewGuid(time);
        await spool.AppendWritesAsync(sessionId,
        [
            new WriteAuditRecord(writeId, T0, sessionId, 1, "123", 6, Verified: true, Succeeded: true, ErrorDetail: null),
        ]);

        var totalSamples = 25;
        var totalEvictedSamples = 0L;
        var totalEvictedWrites = 0L;
        for (var i = 0; i < totalSamples; i++)
        {
            var sample = new TagSampleRecord(
                T0.AddSeconds(i),
                sessionId,
                1,
                SampleQuality.Good,
                null,
                null,
                i,
                null,
                null);
            var res = await spool.AppendSamplesAsync(sessionId, [sample]);
            totalEvictedSamples += res.EvictedSampleCount;
            totalEvictedWrites += res.EvictedWriteCount;
        }

        Assert.True(totalEvictedSamples > 0);
        Assert.Equal(0, totalEvictedWrites);

        var segments = await spool.ListSegmentsAsync(sessionId);
        var survivingSamples = new List<TagSampleRecord>();
        var survivingWrites = new List<WriteAuditRecord>();
        foreach (var seg in segments)
        {
            if (seg.Kind == SpoolSegmentKind.Samples)
            {
                survivingSamples.AddRange(await spool.ReadSampleSegmentAsync(sessionId, seg));
            }
            else
            {
                survivingWrites.AddRange(await spool.ReadWriteSegmentAsync(sessionId, seg));
            }
        }

        // Exact accounting: evicted + surviving == totalSamples.
        Assert.Equal(totalSamples, totalEvictedSamples + survivingSamples.Count);
        // Newest sample is preserved.
        Assert.Contains(survivingSamples, s => s.ValueInt == totalSamples - 1);
        // Write audit is protected from sample flooding.
        Assert.Single(survivingWrites);
        Assert.Equal(writeId, survivingWrites[0].WriteId);
    }

    [Fact]
    public async Task ReadingSegmentSealsItSoSubsequentAppendsUseNextSequenceNumber()
    {
        var time = new FakeTimeProvider(T0);
        var sessionId = UuidV7.NewGuid(time);
        var spool = new NdjsonSampleSpool(_tempDir);

        await spool.AppendSamplesAsync(sessionId,
        [
            new TagSampleRecord(T0, sessionId, 1, SampleQuality.Good, null, null, 1, null, null),
        ]);

        var firstSeg = Assert.Single(await spool.ListSegmentsAsync(sessionId));
        var read1 = await spool.ReadSampleSegmentAsync(sessionId, firstSeg);
        Assert.Single(read1);

        // Append after reading must go to a new segment so deleting firstSeg never loses new data.
        await spool.AppendSamplesAsync(sessionId,
        [
            new TagSampleRecord(T0.AddSeconds(1), sessionId, 1, SampleQuality.Good, null, null, 2, null, null),
        ]);

        await spool.DeleteSegmentAsync(sessionId, firstSeg);
        var remaining = await spool.ListSegmentsAsync(sessionId);
        var secondSeg = Assert.Single(remaining);
        Assert.True(secondSeg.SequenceNumber > firstSeg.SequenceNumber);

        var read2 = await spool.ReadSampleSegmentAsync(sessionId, secondSeg);
        Assert.Single(read2);
        Assert.Equal(2L, read2[0].ValueInt);
    }

    [Fact]
    public async Task ListPendingSessionsReturnsUuidV7FoldersChronologically()
    {
        var time = new FakeTimeProvider(T0);
        var id1 = UuidV7.NewGuid(time);
        time.Advance(TimeSpan.FromMilliseconds(50));
        var id2 = UuidV7.NewGuid(time);
        time.Advance(TimeSpan.FromMilliseconds(50));
        var id3 = UuidV7.NewGuid(time);

        var spool = new NdjsonSampleSpool(_tempDir);
        await spool.AppendSamplesAsync(id3, [new TagSampleRecord(T0, id3, 1, SampleQuality.Good, null, null, 3, null, null)]);
        await spool.AppendSamplesAsync(id1, [new TagSampleRecord(T0, id1, 1, SampleQuality.Good, null, null, 1, null, null)]);
        await spool.AppendSamplesAsync(id2, [new TagSampleRecord(T0, id2, 1, SampleQuality.Good, null, null, 2, null, null)]);

        // Non-GUID folder should be ignored cleanly.
        Directory.CreateDirectory(Path.Combine(_tempDir, "not-a-session"));

        var pending = await spool.ListPendingSessionsAsync();
        Assert.Equal([id1, id2, id3], pending);
    }

    [Fact]
    public void DatabaseOptionsConstructorResolvesDefaultSpoolPathAndMbLimits()
    {
        var options = new DatabaseOptions(
            "Host=localhost;Database=ips",
            "Host=localhost;Database=ips",
            15, 30, 10, false, false,
            Path.Combine(AppContext.BaseDirectory, "spool"),
            SpoolSegmentMb: 4,
            SpoolMaxMb: 256,
            500, 1000, 10000, 1000, 1000, 30000, 2000, 50, 5000);

        var spool = new NdjsonSampleSpool(options);
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "spool"), spool.RootDirectory);
        Assert.Equal(4L * 1024 * 1024, spool.MaxSegmentBytes);
        Assert.Equal(256L * 1024 * 1024, spool.MaxSessionBytes);
    }
}
