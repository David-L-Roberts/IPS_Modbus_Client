using System.Text.Json;
using Ips.Modbus.Client.Cli;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.Client.IntegrationTests.Infrastructure;
using Ips.Modbus.Client.Persistence;
using Ips.Modbus.Protocol;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Ips.Modbus.Client.IntegrationTests;

/// <summary>
/// Suite 2: Live TimescaleDB persistence across all 11 <see cref="TagDataType"/>s, Outage Spool
/// recovery via <c>db replay</c>, <c>tag_writes</c> auditing, atomic <c>delete_session(UUID)</c>,
/// and execution of all 5 Grafana reference queries plus both variable queries (spec §6.6, §11.2).
/// </summary>
public sealed class TimescaleDbPersistenceAndGrafanaTests
{
    private const long ExactInt64Value = long.MaxValue;               // 9223372036854775807
    private const decimal ExactUInt64Value = 18446744073709551615m;    // ulong.MaxValue
    private const decimal ScaledInt32Value = 123.456m;                 // 123456 * 0.001
    private const long Hex16Value = 0x00FF;                            // "0x00FF"
    private const long Hex32Value = 0x0000ABCD;                        // "0x0000ABCD"

    [IntegrationFact(Suite = "TimescaleDb")]
    public async Task UnnestPersistenceCoversAll11TagDataTypesScaledIntegersNanHexAndBadQualityNulls()
    {
        var config = IntegrationTestConfig.Load();
        await EnsureMigratedAsync(config);

        await using var repo = new NpgsqlTagHistoryRepository(config.Database);
        await using var tracker = new TestSessionTracker(repo, config.KeepTestData);
        await using var dataSource = new NpgsqlDataSourceBuilder(config.Database.ConnectionString).Build();

        var sessionId = tracker.Track(UuidV7.NewGuid(TimeProvider.System));
        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-5);
        var (session, tags) = BuildAllTypesSession(sessionId, "IT_AllTypes_Unnest", baseTime);

        await repo.RegisterSessionAsync(session, tags);

        var samples = BuildAllTypesSamples(sessionId, baseTime);
        await repo.InsertTagSamplesBatchAsync(samples);

        // Verify idempotent duplicate handling via ON CONFLICT (session_id, tag_id, time) DO NOTHING.
        await repo.InsertTagSamplesBatchAsync(samples);

        await using var conn = await dataSource.OpenConnectionAsync();
        await using var countCmd = new NpgsqlCommand("SELECT COUNT(*) FROM tag_samples WHERE session_id = @sid;", conn);
        countCmd.Parameters.AddWithValue("sid", sessionId);
        Assert.Equal((long)samples.Count, await countCmd.ExecuteScalarAsync());

        // Read back and verify sparse exact column storage per tag_id.
        await using var readCmd = new NpgsqlCommand(
            """
            SELECT tag_id, quality, quality_detail, value_double, value_int, value_numeric, value_bool
            FROM tag_samples
            WHERE session_id = @sid
            ORDER BY tag_id, time;
            """,
            conn);
        readCmd.Parameters.AddWithValue("sid", sessionId);

        var rows = new List<SampleRow>();
        await using (var reader = await readCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                rows.Add(new SampleRow(
                    reader.GetInt32(0),
                    reader.GetInt16(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetDouble(3),
                    reader.IsDBNull(4) ? null : reader.GetInt64(4),
                    reader.IsDBNull(5) ? null : reader.GetDecimal(5),
                    reader.IsDBNull(6) ? null : reader.GetBoolean(6)));
            }
        }

        Assert.Equal(true, rows.Single(static r => r.TagId == 1).Bool);
        Assert.Equal(-12345L, rows.Single(static r => r.TagId == 2).Int);
        Assert.Equal(54321L, rows.Single(static r => r.TagId == 3).Int);
        Assert.Equal(-1_234_567L, rows.Single(static r => r.TagId == 4).Int);
        Assert.Equal(3_000_000_000L, rows.Single(static r => r.TagId == 5).Int);
        Assert.Equal(ExactInt64Value, rows.Single(static r => r.TagId == 6).Int);
        Assert.Equal(ExactUInt64Value, rows.Single(static r => r.TagId == 7).Numeric);
        Assert.Equal(123.5, rows.Single(static r => r.TagId == 8 && r.Quality == 0).Double);
        Assert.Equal(98765.4321, rows.Single(static r => r.TagId == 9 && r.Quality == 0).Double);
        Assert.Equal(Hex16Value, rows.Single(static r => r.TagId == 10).Int);
        Assert.Equal(Hex32Value, rows.Single(static r => r.TagId == 11).Int);
        Assert.Equal(ScaledInt32Value, rows.Single(static r => r.TagId == 12).Numeric);
        Assert.True(double.IsNaN(rows.Single(static r => r.TagId == 13).Double!.Value));
        Assert.True(double.IsNaN(rows.Single(static r => r.TagId == 14).Double!.Value));

        var badRows = rows.Where(static r => r.Quality != 0).ToList();
        Assert.Equal(4, badRows.Count);
        foreach (var bad in badRows)
        {
            Assert.Null(bad.Double);
            Assert.Null(bad.Int);
            Assert.Null(bad.Numeric);
            Assert.Null(bad.Bool);
            Assert.NotNull(bad.Detail);
        }
    }

    [IntegrationFact(Suite = "TimescaleDb")]
    public async Task WriteAuditsAndOutageSpoolDbReplayRecoverIdempotentlyAndCleanSpoolFolder()
    {
        var config = IntegrationTestConfig.Load();
        await EnsureMigratedAsync(config);

        await using var repo = new NpgsqlTagHistoryRepository(config.Database);
        await using var tracker = new TestSessionTracker(repo, config.KeepTestData);
        await using var dataSource = new NpgsqlDataSourceBuilder(config.Database.ConnectionString).Build();

        using var temp = new TempDirectory();
        var spoolDir = Path.Combine(temp.Path, "spool");
        var spool = new NdjsonSampleSpool(spoolDir);

        var sessionId = tracker.Track(UuidV7.NewGuid(TimeProvider.System));
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
        var endedAt = startedAt.AddMinutes(1);
        var (session, tags) = BuildAllTypesSession(sessionId, "IT_SpoolReplay", startedAt);
        var completedSession = session with { EndedAt = endedAt, Status = SessionStatus.Completed };

        var samples = BuildAllTypesSamples(sessionId, startedAt);
        WriteAuditRecord[] writes =
        [
            new(
                UuidV7.NewGuid(TimeProvider.System),
                startedAt.AddSeconds(10),
                sessionId,
                TagId: 1,
                RequestedValue: "true",
                FunctionCode: (short)ModbusFunctionCode.WriteSingleCoil,
                Verified: true,
                Succeeded: true,
                ErrorDetail: null),
            new(
                UuidV7.NewGuid(TimeProvider.System),
                startedAt.AddSeconds(20),
                sessionId,
                TagId: 15, // WO Tag
                RequestedValue: "1",
                FunctionCode: (short)ModbusFunctionCode.WriteSingleRegister,
                Verified: null,
                Succeeded: false,
                ErrorDetail: "Modbus exception 0x03 (IllegalDataValue)"),
        ];

        await spool.SaveSessionMetadataAsync(new SpoolSessionMetadata(completedSession, tags));
        await spool.AppendSamplesAsync(sessionId, samples);
        await spool.AppendWritesAsync(sessionId, writes);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runtime = IntegrationTestHelpers.CreateCliRuntime(config);

        var exitCode = await CliApplication.RunAsync(
            ["db", "replay", "--spool-dir", spoolDir, "--format", "json"],
            stdout,
            stderr,
            runtime);

        Assert.True(exitCode == ExitCodes.Success, $"Expected exit 0 from 'db replay', got {exitCode}. stderr:\n{stderr}");

        using var doc = JsonDocument.Parse(stdout.ToString());
        Assert.Equal(1, doc.RootElement.GetProperty("sessions_succeeded").GetInt32());
        Assert.Equal(0, doc.RootElement.GetProperty("sessions_failed").GetInt32());
        var sessionSummary = doc.RootElement.GetProperty("sessions")[0];
        Assert.True(sessionSummary.GetProperty("completion_applied").GetBoolean());
        Assert.True(sessionSummary.GetProperty("folder_deleted").GetBoolean());
        Assert.False(Directory.Exists(spool.GetSessionDirectory(sessionId)));

        // Verify replayed rows + completion status in TimescaleDB.
        await using var conn = await dataSource.OpenConnectionAsync();
        await using (var statusCmd = new NpgsqlCommand("SELECT status, ended_at FROM sessions WHERE session_id = @sid;", conn))
        {
            statusCmd.Parameters.AddWithValue("sid", sessionId);
            await using var reader = await statusCmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(SessionStatus.Completed, reader.GetString(0));
            Assert.False(reader.IsDBNull(1));
        }

        await using (var sampleCountCmd = new NpgsqlCommand("SELECT COUNT(*) FROM tag_samples WHERE session_id = @sid;", conn))
        {
            sampleCountCmd.Parameters.AddWithValue("sid", sessionId);
            Assert.Equal((long)samples.Count, await sampleCountCmd.ExecuteScalarAsync());
        }

        await using (var writeCountCmd = new NpgsqlCommand("SELECT COUNT(*) FROM tag_writes WHERE session_id = @sid;", conn))
        {
            writeCountCmd.Parameters.AddWithValue("sid", sessionId);
            Assert.Equal(2L, await writeCountCmd.ExecuteScalarAsync());
        }

        // Verify idempotent re-replay of identical segments creates zero duplicates.
        await repo.InsertTagSamplesBatchAsync(samples);
        await repo.InsertWriteAuditRecordsAsync(writes);

        await using (var writeCountCmd2 = new NpgsqlCommand("SELECT COUNT(*) FROM tag_writes WHERE session_id = @sid;", conn))
        {
            writeCountCmd2.Parameters.AddWithValue("sid", sessionId);
            Assert.Equal(2L, await writeCountCmd2.ExecuteScalarAsync());
        }
    }

    [IntegrationFact(Suite = "TimescaleDb")]
    public async Task DeleteSessionAtomicallyRemovesHypertableSamplesSessionTagsAndWriteAudits()
    {
        var config = IntegrationTestConfig.Load();
        await EnsureMigratedAsync(config);

        await using var repo = new NpgsqlTagHistoryRepository(config.Database);
        await using var tracker = new TestSessionTracker(repo, config.KeepTestData);
        await using var dataSource = new NpgsqlDataSourceBuilder(config.Database.ConnectionString).Build();

        var now = DateTimeOffset.UtcNow.AddMinutes(-2);
        var targetId = UuidV7.NewGuid(TimeProvider.System);
        var controlId = tracker.Track(UuidV7.NewGuid(TimeProvider.System));

        var (targetSession, targetTags) = BuildAllTypesSession(targetId, "IT_Delete_Target", now);
        var (controlSession, controlTags) = BuildAllTypesSession(controlId, "IT_Delete_Control", now);
        var targetSamples = BuildAllTypesSamples(targetId, now);
        var controlSamples = BuildAllTypesSamples(controlId, now);

        await repo.RegisterSessionAsync(targetSession, targetTags);
        await repo.InsertTagSamplesBatchAsync(targetSamples);
        await repo.InsertWriteAuditRecordsAsync(
        [
            new(UuidV7.NewGuid(TimeProvider.System), now.AddSeconds(5), targetId, 1, "true", 5, true, true, null),
        ]);

        await repo.RegisterSessionAsync(controlSession, controlTags);
        await repo.InsertTagSamplesBatchAsync(controlSamples);
        await repo.InsertWriteAuditRecordsAsync(
        [
            new(UuidV7.NewGuid(TimeProvider.System), now.AddSeconds(5), controlId, 1, "false", 5, true, true, null),
        ]);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exitCode = await CliApplication.RunAsync(
            ["db", "delete-session", targetId.ToString("D"), "--format", "json"],
            stdout,
            stderr,
            IntegrationTestHelpers.CreateCliRuntime(config));

        Assert.True(exitCode == ExitCodes.Success, $"Expected exit 0 from 'db delete-session', got {exitCode}. stderr:\n{stderr}");

        using var doc = JsonDocument.Parse(stdout.ToString());
        Assert.Equal(1L, doc.RootElement.GetProperty("deleted_sessions").GetInt64());
        Assert.Equal((long)targetSamples.Count, doc.RootElement.GetProperty("deleted_samples").GetInt64());

        await using var conn = await dataSource.OpenConnectionAsync();
        foreach (var table in new[] { "sessions", "session_tags", "tag_samples", "tag_writes" })
        {
            Assert.Equal(0L, await CountRowsForSessionAsync(conn, table, targetId));
        }

        // Control Session remains completely intact.
        Assert.Equal(1L, await CountRowsForSessionAsync(conn, "sessions", controlId));
        Assert.Equal((long)controlSamples.Count, await CountRowsForSessionAsync(conn, "tag_samples", controlId));
        Assert.Equal(1L, await CountRowsForSessionAsync(conn, "tag_writes", controlId));
    }

    [IntegrationTheory(Suite = "TimescaleDb")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GrafanaReferenceQueriesExecuteAgainstRealTimescaleDbRows(bool useAllSessionsFilter)
    {
        var config = IntegrationTestConfig.Load();
        await EnsureMigratedAsync(config);

        await using var repo = new NpgsqlTagHistoryRepository(config.Database);
        await using var tracker = new TestSessionTracker(repo, config.KeepTestData);
        await using var dataSource = new NpgsqlDataSourceBuilder(config.Database.ConnectionString).Build();

        var fromTime = DateTimeOffset.UtcNow.AddMinutes(-10);
        var toTime = DateTimeOffset.UtcNow.AddMinutes(5);
        var session1Time = DateTimeOffset.UtcNow.AddMinutes(-4);
        var session2Time = DateTimeOffset.UtcNow.AddMinutes(-3);

        var session1Id = tracker.Track(UuidV7.NewGuid(TimeProvider.System));
        var session2Id = tracker.Track(UuidV7.NewGuid(TimeProvider.System));

        var (s1, t1) = BuildAllTypesSession(session1Id, "IT_Grafana_S1", session1Time);
        var (s2, t2) = BuildAllTypesSession(session2Id, "IT_Grafana_S2", session2Time);

        await repo.RegisterSessionAsync(s1, t1);
        await repo.InsertTagSamplesBatchAsync(BuildAllTypesSamples(session1Id, session1Time));
        await repo.InsertWriteAuditRecordsAsync(
        [
            new(UuidV7.NewGuid(TimeProvider.System), session1Time.AddSeconds(15), session1Id, 1, "true", 5, true, true, null),
        ]);

        await repo.RegisterSessionAsync(s2, t2);
        await repo.InsertTagSamplesBatchAsync(BuildAllTypesSamples(session2Id, session2Time));
        await repo.InsertWriteAuditRecordsAsync(
        [
            new(UuidV7.NewGuid(TimeProvider.System), session2Time.AddSeconds(15), session2Id, 1, "false", 15, true, true, null),
        ]);

        string[] sessionFilter = useAllSessionsFilter ? ["__all__"] : [session1Id.ToString("D")];
        string[] tagFilter = ["__all__"];

        await using var conn = await dataSource.OpenConnectionAsync();

        // Variable: $session_id
        var sessionOptions = new List<(string Value, string Text)>();
        await using (var cmd = CreateGrafanaCommand(conn, GrafanaReferenceQueries.SessionIdVariableSql))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                sessionOptions.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        Assert.Contains(sessionOptions, o => o.Value == session1Id.ToString("D") && o.Text.Contains("IT_Grafana_S1", StringComparison.Ordinal));
        Assert.Contains(sessionOptions, o => o.Value == session2Id.ToString("D") && o.Text.Contains("IT_Grafana_S2", StringComparison.Ordinal));

        // Variable: $tag_name
        var tagNames = new List<string>();
        await using (var cmd = CreateGrafanaCommand(conn, GrafanaReferenceQueries.TagNameVariableSql))
        {
            cmd.Parameters.Add(new NpgsqlParameter("session_ids", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = sessionFilter });
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tagNames.Add(reader.GetString(0));
            }
        }

        Assert.Contains("Tag_Int64", tagNames);
        Assert.Contains("Tag_UInt64", tagNames);
        Assert.Contains("Tag_Hex32", tagNames);

        // Query 1: Single-session Time Series panel
        var singleSeriesCount = 0;
        await using (var cmd = CreateGrafanaCommand(conn, GrafanaReferenceQueries.SingleSessionTimeSeriesSql))
        {
            cmd.Parameters.Add(new NpgsqlParameter("__from", NpgsqlDbType.TimestampTz) { Value = fromTime });
            cmd.Parameters.Add(new NpgsqlParameter("__to", NpgsqlDbType.TimestampTz) { Value = toTime });
            cmd.Parameters.Add(new NpgsqlParameter("__interval", NpgsqlDbType.Interval) { Value = TimeSpan.FromSeconds(1) });
            cmd.Parameters.Add(new NpgsqlParameter("session_id", NpgsqlDbType.Uuid) { Value = session1Id });
            cmd.Parameters.Add(new NpgsqlParameter("tag_names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = tagFilter });
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                singleSeriesCount++;
            }
        }

        Assert.True(singleSeriesCount > 0);

        // Query 2: Multi-session / All-session Time Series panel
        var multiMetrics = new HashSet<string>(StringComparer.Ordinal);
        await using (var cmd = CreateGrafanaCommand(conn, GrafanaReferenceQueries.MultiSessionTimeSeriesSql))
        {
            cmd.Parameters.Add(new NpgsqlParameter("__from", NpgsqlDbType.TimestampTz) { Value = fromTime });
            cmd.Parameters.Add(new NpgsqlParameter("__to", NpgsqlDbType.TimestampTz) { Value = toTime });
            cmd.Parameters.Add(new NpgsqlParameter("__interval", NpgsqlDbType.Interval) { Value = TimeSpan.FromSeconds(1) });
            cmd.Parameters.Add(new NpgsqlParameter("session_ids", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = sessionFilter });
            cmd.Parameters.Add(new NpgsqlParameter("tag_names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = tagFilter });
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                multiMetrics.Add(reader.GetString(1));
            }
        }

        Assert.Contains(multiMetrics, static m => m.StartsWith("IT_Grafana_S1 / ", StringComparison.Ordinal));
        if (useAllSessionsFilter)
        {
            Assert.Contains(multiMetrics, static m => m.StartsWith("IT_Grafana_S2 / ", StringComparison.Ordinal));
        }

        // Query 3: Table / Latest exact values panel (honors sessionFilter: single vs __all__)
        var exactValues = new Dictionary<(string SessionName, string TagName), string?>();
        await using (var cmd = CreateGrafanaCommand(conn, GrafanaReferenceQueries.LatestExactValuesTableSql))
        {
            cmd.Parameters.Add(new NpgsqlParameter("__from", NpgsqlDbType.TimestampTz) { Value = fromTime });
            cmd.Parameters.Add(new NpgsqlParameter("__to", NpgsqlDbType.TimestampTz) { Value = toTime });
            cmd.Parameters.Add(new NpgsqlParameter("session_ids", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = sessionFilter });
            cmd.Parameters.Add(new NpgsqlParameter("tag_names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = tagFilter });
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                exactValues[(reader.GetString(1), reader.GetString(2))] = reader.IsDBNull(3) ? null : reader.GetString(3);
            }
        }

        Assert.Equal("true", exactValues[("IT_Grafana_S1", "Tag_Bool")]);
        Assert.Equal("9223372036854775807", exactValues[("IT_Grafana_S1", "Tag_Int64")]);
        Assert.Equal("18446744073709551615", exactValues[("IT_Grafana_S1", "Tag_UInt64")]);
        Assert.Equal("123.456", exactValues[("IT_Grafana_S1", "Tag_ScaledInt32")]);
        Assert.Equal("0x00FF", exactValues[("IT_Grafana_S1", "Tag_Hex16")]);
        Assert.Equal("0x0000ABCD", exactValues[("IT_Grafana_S1", "Tag_Hex32")]);
        Assert.Equal("NaN", exactValues[("IT_Grafana_S1", "Tag_Float32Nan")]);
        if (useAllSessionsFilter)
        {
            Assert.Contains(exactValues.Keys, static k => k.SessionName == "IT_Grafana_S2");
        }
        else
        {
            Assert.DoesNotContain(exactValues.Keys, static k => k.SessionName == "IT_Grafana_S2");
        }

        // Verify explicit non-__all__ $tag_name filtering on Query 1 and Query 3.
        string[] specificTags = ["Tag_Int64", "Tag_Hex32"];
        var filteredSeriesMetrics = new HashSet<string>(StringComparer.Ordinal);
        await using (var cmd = CreateGrafanaCommand(conn, GrafanaReferenceQueries.SingleSessionTimeSeriesSql))
        {
            cmd.Parameters.Add(new NpgsqlParameter("__from", NpgsqlDbType.TimestampTz) { Value = fromTime });
            cmd.Parameters.Add(new NpgsqlParameter("__to", NpgsqlDbType.TimestampTz) { Value = toTime });
            cmd.Parameters.Add(new NpgsqlParameter("__interval", NpgsqlDbType.Interval) { Value = TimeSpan.FromSeconds(1) });
            cmd.Parameters.Add(new NpgsqlParameter("session_id", NpgsqlDbType.Uuid) { Value = session1Id });
            cmd.Parameters.Add(new NpgsqlParameter("tag_names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = specificTags });
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                filteredSeriesMetrics.Add(reader.GetString(1));
            }
        }

        Assert.Equal(new HashSet<string>(specificTags, StringComparer.Ordinal), filteredSeriesMetrics);

        var filteredTableTags = new HashSet<string>(StringComparer.Ordinal);
        await using (var cmd = CreateGrafanaCommand(conn, GrafanaReferenceQueries.LatestExactValuesTableSql))
        {
            cmd.Parameters.Add(new NpgsqlParameter("__from", NpgsqlDbType.TimestampTz) { Value = fromTime });
            cmd.Parameters.Add(new NpgsqlParameter("__to", NpgsqlDbType.TimestampTz) { Value = toTime });
            cmd.Parameters.Add(new NpgsqlParameter("session_ids", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = new[] { session1Id.ToString("D") } });
            cmd.Parameters.Add(new NpgsqlParameter("tag_names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = specificTags });
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                filteredTableTags.Add(reader.GetString(2));
            }
        }

        Assert.Equal(new HashSet<string>(specificTags, StringComparer.Ordinal), filteredTableTags);

        // Query 4: Bad-quality annotations
        var badAnnotations = new List<string>();
        await using (var cmd = CreateGrafanaCommand(conn, GrafanaReferenceQueries.BadQualityAnnotationsSql))
        {
            cmd.Parameters.Add(new NpgsqlParameter("__from", NpgsqlDbType.TimestampTz) { Value = fromTime });
            cmd.Parameters.Add(new NpgsqlParameter("__to", NpgsqlDbType.TimestampTz) { Value = toTime });
            cmd.Parameters.Add(new NpgsqlParameter("session_ids", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = sessionFilter });
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                badAnnotations.Add(reader.GetString(1));
            }
        }

        Assert.True(badAnnotations.Count >= 4);
        Assert.Contains(badAnnotations, static a => a.Contains("quality=1", StringComparison.Ordinal));
        Assert.Contains(badAnnotations, static a => a.Contains("quality=2", StringComparison.Ordinal));
        Assert.Contains(badAnnotations, static a => a.Contains("quality=3", StringComparison.Ordinal));
        Assert.Contains(badAnnotations, static a => a.Contains("quality=4", StringComparison.Ordinal));

        // Query 5: Commissioning write annotations
        var writeAnnotations = new List<string>();
        await using (var cmd = CreateGrafanaCommand(conn, GrafanaReferenceQueries.CommissioningWriteAnnotationsSql))
        {
            cmd.Parameters.Add(new NpgsqlParameter("__from", NpgsqlDbType.TimestampTz) { Value = fromTime });
            cmd.Parameters.Add(new NpgsqlParameter("__to", NpgsqlDbType.TimestampTz) { Value = toTime });
            cmd.Parameters.Add(new NpgsqlParameter("session_ids", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = sessionFilter });
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                writeAnnotations.Add(reader.GetString(1));
            }
        }

        Assert.Contains(writeAnnotations, static a => a.Contains("Tag_Bool = true (FC 0x05, ok=true)", StringComparison.Ordinal));
        if (useAllSessionsFilter)
        {
            Assert.Contains(writeAnnotations, static a => a.Contains("Tag_Bool = false (FC 0x0F, ok=true)", StringComparison.Ordinal));
        }
    }

    private static async Task EnsureMigratedAsync(IntegrationTestConfig config)
    {
        var migrator = new DbUpSchemaMigrator();
        var result = await migrator.MigrateAsync(config.Database).ConfigureAwait(false);
        Assert.True(result.Succeeded, result.ErrorMessage);
    }

    private static async Task<long> CountRowsForSessionAsync(NpgsqlConnection conn, string tableName, Guid sessionId)
    {
        // Table name comes strictly from a hardcoded literal list in DeleteSession test.
#pragma warning disable CA2100
        await using var cmd = new NpgsqlCommand($"SELECT COUNT(*) FROM {tableName} WHERE session_id = @sid;", conn);
#pragma warning restore CA2100
        cmd.Parameters.AddWithValue("sid", sessionId);
        return (long)(await cmd.ExecuteScalarAsync().ConfigureAwait(false) ?? 0L);
    }

    private static NpgsqlCommand CreateGrafanaCommand(NpgsqlConnection conn, string templateSql)
    {
        var expanded = GrafanaReferenceQueries.ExpandForNpgsql(templateSql);
        // SQL originates strictly from compile-time constants in GrafanaReferenceQueries.
#pragma warning disable CA2100
        return new NpgsqlCommand(expanded, conn);
#pragma warning restore CA2100
    }

    private static (SessionRecord Session, List<SessionTagRecord> Tags) BuildAllTypesSession(
        Guid sessionId,
        string sessionName,
        DateTimeOffset startedAt)
    {
        var session = new SessionRecord(
            sessionId,
            sessionName,
            startedAt,
            EndedAt: null,
            SessionStatus.Running,
            "0.1.0+test",
            Environment.MachineName,
            new string('0', 64),
            "{\"schema_version\":\"1.0\"}");

        List<SessionTagRecord> tags =
        [
            new(sessionId, 1, "Tag_Bool", "Tag_Bool", "Srv1", "COIL:0", "BOOL", "ABCD", 1m, 0m, null, "EveryPoll", null),
            new(sessionId, 2, "Tag_Int16", "Tag_Int16", "Srv1", "HR:0", "INT16", "ABCD", 1m, 0m, null, "EveryPoll", null),
            new(sessionId, 3, "Tag_UInt16", "Tag_UInt16", "Srv1", "HR:1", "UINT16", "ABCD", 1m, 0m, null, "EveryPoll", null),
            new(sessionId, 4, "Tag_Int32", "Tag_Int32", "Srv1", "HR:2", "INT32", "ABCD", 1m, 0m, null, "EveryPoll", null),
            new(sessionId, 5, "Tag_UInt32", "Tag_UInt32", "Srv1", "HR:4", "UINT32", "ABCD", 1m, 0m, null, "EveryPoll", null),
            new(sessionId, 6, "Tag_Int64", "Tag_Int64", "Srv1", "HR:6", "INT64", "ABCD", 1m, 0m, null, "EveryPoll", null),
            new(sessionId, 7, "Tag_UInt64", "Tag_UInt64", "Srv1", "HR:10", "UINT64", "ABCD", 1m, 0m, null, "EveryPoll", null),
            new(sessionId, 8, "Tag_Float32", "Tag_Float32", "Srv1", "HR:14", "FLOAT32", "ABCD", 1m, 0m, "kW", "EveryPoll", null),
            new(sessionId, 9, "Tag_Float64", "Tag_Float64", "Srv1", "HR:16", "FLOAT64", "ABCD", 1m, 0m, "MWh", "EveryPoll", null),
            new(sessionId, 10, "Tag_Hex16", "Tag_Hex16", "Srv1", "HR:20", "HEX16", "ABCD", 1m, 0m, null, "EveryPoll", null),
            new(sessionId, 11, "Tag_Hex32", "Tag_Hex32", "Srv1", "HR:21", "HEX32", "ABCD", 1m, 0m, null, "EveryPoll", null),
            new(sessionId, 12, "Tag_ScaledInt32", "Tag_ScaledInt32", "Srv1", "HR:23", "INT32", "ABCD", 0.001m, 0m, "Hz", "EveryPoll", null),
            new(sessionId, 13, "Tag_Float32Nan", "Tag_Float32Nan", "Srv1", "HR:25", "FLOAT32", "ABCD", 1m, 0m, null, "EveryPoll", null),
            new(sessionId, 14, "Tag_Float64Nan", "Tag_Float64Nan", "Srv1", "HR:27", "FLOAT64", "ABCD", 1m, 0m, null, "EveryPoll", null),
            new(sessionId, 15, "Tag_WoCmd", "Tag_WoCmd", "Srv1", "HR:31", "UINT16", "ABCD", 1m, 0m, null, "None", "Write-only command"),
        ];

        return (session, tags);
    }

    private static List<TagSampleRecord> BuildAllTypesSamples(Guid sessionId, DateTimeOffset baseTime) =>
    [
        new(baseTime.AddSeconds(1), sessionId, 1, SampleQuality.Good, null, null, null, null, true),
        new(baseTime.AddSeconds(1), sessionId, 2, SampleQuality.Good, null, null, -12345L, null, null),
        new(baseTime.AddSeconds(1), sessionId, 3, SampleQuality.Good, null, null, 54321L, null, null),
        new(baseTime.AddSeconds(1), sessionId, 4, SampleQuality.Good, null, null, -1_234_567L, null, null),
        new(baseTime.AddSeconds(1), sessionId, 5, SampleQuality.Good, null, null, 3_000_000_000L, null, null),
        new(baseTime.AddSeconds(1), sessionId, 6, SampleQuality.Good, null, null, ExactInt64Value, null, null),
        new(baseTime.AddSeconds(1), sessionId, 7, SampleQuality.Good, null, null, null, ExactUInt64Value, null),
        new(baseTime.AddSeconds(1), sessionId, 8, SampleQuality.Good, null, 123.5, null, null, null),
        new(baseTime.AddSeconds(1), sessionId, 9, SampleQuality.Good, null, 98765.4321, null, null, null),
        new(baseTime.AddSeconds(1), sessionId, 10, SampleQuality.Good, null, null, Hex16Value, null, null),
        new(baseTime.AddSeconds(1), sessionId, 11, SampleQuality.Good, null, null, Hex32Value, null, null),
        new(baseTime.AddSeconds(1), sessionId, 12, SampleQuality.Good, null, null, null, ScaledInt32Value, null),
        new(baseTime.AddSeconds(1), sessionId, 13, SampleQuality.Good, null, double.NaN, null, null, null),
        new(baseTime.AddSeconds(1), sessionId, 14, SampleQuality.Good, null, double.NaN, null, null, null),
        new(baseTime.AddSeconds(2), sessionId, 8, SampleQuality.BadTimeout, "Request timed out", null, null, null, null),
        new(baseTime.AddSeconds(3), sessionId, 8, SampleQuality.BadDisconnected, "Connection dropped", null, null, null, null),
        new(baseTime.AddSeconds(2), sessionId, 9, SampleQuality.BadModbusException, "0x02 (IllegalDataAddress)", null, null, null, null),
        new(baseTime.AddSeconds(3), sessionId, 9, SampleQuality.BadDecodeError, "Register decode failed", null, null, null, null),
    ];

    private sealed record SampleRow(
        int TagId,
        short Quality,
        string? Detail,
        double? Double,
        long? Int,
        decimal? Numeric,
        bool? Bool);
}
