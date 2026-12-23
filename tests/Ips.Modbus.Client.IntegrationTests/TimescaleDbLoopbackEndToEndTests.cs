using System.Text.Json;
using Ips.Modbus.Client.Cli;
using Ips.Modbus.Client.IntegrationTests.Infrastructure;
using Ips.Modbus.Client.Persistence;
using Npgsql;
using Xunit;

namespace Ips.Modbus.Client.IntegrationTests;

/// <summary>
/// Full-stack live loopback TCP + TimescaleDB end-to-end tests exercising <c>run</c> and
/// <c>batch</c> from real sockets into hypertable rows and write audits (spec §11.2).
/// </summary>
public sealed class TimescaleDbLoopbackEndToEndTests
{
    [IntegrationFact(Suite = "TimescaleDb")]
    public async Task RunAndBatchOverLoopbackTcpPersistSessionsSamplesAndWriteAudits()
    {
        var config = IntegrationTestConfig.Load();
        var migrator = new DbUpSchemaMigrator();
        var migration = await migrator.MigrateAsync(config.Database);
        Assert.True(migration.Succeeded, migration.ErrorMessage);

        await using var repo = new NpgsqlTagHistoryRepository(config.Database);
        await using var tracker = new TestSessionTracker(repo, config.KeepTestData);
        await using var dataSource = new NpgsqlDataSourceBuilder(config.Database.ConnectionString).Build();
        await using var server = new LoopbackModbusTcpServer();
        server.SetHoldingRegister(0, 123);

        using var temp = new TempDirectory();
        var csvPath = Path.Combine(temp.Path, "tags.csv");
        var manifestPath = Path.Combine(temp.Path, "manifest.jsonc");
        var batchPath = Path.Combine(temp.Path, "batch.jsonc");

        File.WriteAllText(
            csvPath,
            """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,PowerKw,RW,UINT16,ABCD,1,0,kW,1,EveryPoll,NA,NA,NA,Power setpoint
            """);

        File.WriteAllText(
            manifestPath,
            $$"""
            {
              "schema_version": "1.0",
              "session_name": "IT_Loopback_Timescale_E2E",
              "defaults": {
                "enable_tag_history": true
              },
              "target_servers": [
                {
                  "enabled": true,
                  "name": "Loopback_PLC",
                  "protocol": "ModbusTCP",
                  "server_ip": "127.0.0.1",
                  "server_port": {{server.Port}},
                  "server_protocol_address_id": 1,
                  "poll_period_ms": 50,
                  "poll_timeout_ms": 1000,
                  "poll_retries": 1,
                  "tag_mapping_csv": "tags.csv"
                }
              ]
            }
            """);

        File.WriteAllText(
            batchPath,
            """
            {
              "schema_version": "1.0",
              "name": "Loopback Timescale Batch",
              "manifest": "manifest.jsonc",
              "verify_writes": true,
              "steps": [
                { "name": "write_kw", "op": "write", "tag": "PowerKw", "value": 456, "verify": true },
                { "name": "read_kw", "op": "read", "tag": "PowerKw" },
                { "name": "assert_kw", "op": "assert", "tag": "PowerKw", "condition": "eq", "expected": 456 }
              ]
            }
            """);

        var runtime = IntegrationTestHelpers.CreateCliRuntime(config, temp.Path);

        // 1. Run `run` briefly over loopback TCP into TimescaleDB.
        using var cts = new CancellationTokenSource();
        var runOut = new StringWriter();
        var runErr = new StringWriter();
        var runTask = CliApplication.RunAsync(
            ["run", "--manifest", manifestPath, "--format", "ndjson"],
            runOut,
            runErr,
            runtime,
            cts.Token);

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (server.RequestCount < 2 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(25).ConfigureAwait(false);
        }

        await cts.CancelAsync();
        var runExit = await runTask.ConfigureAwait(false);
        Assert.True(runExit == ExitCodes.Success, $"Expected exit 0 from 'run', got {runExit}. stderr:\n{runErr}");

        var firstSampleLine = runOut.ToString()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .First();
        using var runDoc = JsonDocument.Parse(firstSampleLine);
        var runSessionId = tracker.Track(Guid.Parse(runDoc.RootElement.GetProperty("session_id").GetString()!));

        // 2. Run `batch` over loopback TCP into TimescaleDB.
        var batchOut = new StringWriter();
        var batchErr = new StringWriter();
        var batchExit = await CliApplication.RunAsync(
            ["batch", batchPath, "--yes", "--format", "json"],
            batchOut,
            batchErr,
            runtime);
        Assert.True(batchExit == ExitCodes.Success, $"Expected exit 0 from 'batch', got {batchExit}. stderr:\n{batchErr}");

        using var batchDoc = JsonDocument.Parse(batchOut.ToString());
        var batchSessionId = tracker.Track(Guid.Parse(batchDoc.RootElement.GetProperty("session_id").GetString()!));

        await using var conn = await dataSource.OpenConnectionAsync();

        Assert.True(await CountAsync(conn, "SELECT COUNT(*) FROM tag_samples WHERE session_id = @sid;", runSessionId) >= 1);
        Assert.True(await CountAsync(conn, "SELECT COUNT(*) FROM tag_samples WHERE session_id = @sid;", batchSessionId) >= 1);
        Assert.Equal(1L, await CountAsync(conn, "SELECT COUNT(*) FROM tag_writes WHERE session_id = @sid;", batchSessionId));
    }

    private static async Task<long> CountAsync(NpgsqlConnection conn, string sql, Guid sessionId)
    {
#pragma warning disable CA2100
        await using var cmd = new NpgsqlCommand(sql, conn);
#pragma warning restore CA2100
        cmd.Parameters.AddWithValue("sid", sessionId);
        return (long)(await cmd.ExecuteScalarAsync().ConfigureAwait(false) ?? 0L);
    }
}
