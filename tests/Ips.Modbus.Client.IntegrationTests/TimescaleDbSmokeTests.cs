using System.Text.Json;
using Ips.Modbus.Client.Cli;
using Ips.Modbus.Client.IntegrationTests.Infrastructure;
using Ips.Modbus.Client.Persistence;
using Npgsql;
using Xunit;

namespace Ips.Modbus.Client.IntegrationTests;

/// <summary>
/// Suite 1: Live TimescaleDB connectivity, idempotent DbUp migrations, hypertable, view, and
/// <c>delete_session(UUID)</c> function smoke tests (spec §6.3, §11.2).
/// </summary>
public sealed class TimescaleDbSmokeTests
{
    [IntegrationFact(Suite = "TimescaleDb")]
    public async Task ConnectivityAndTimescaleDbExtensionAreAvailable()
    {
        var config = IntegrationTestConfig.Load();
        await using var dataSource = new NpgsqlDataSourceBuilder(config.Database.ConnectionString).Build();
        await using var conn = await dataSource.OpenConnectionAsync();

        await using (var pingCmd = new NpgsqlCommand("SELECT 1;", conn))
        {
            var scalar = await pingCmd.ExecuteScalarAsync();
            Assert.Equal(1, scalar);
        }

        await using (var extCmd = new NpgsqlCommand(
            "SELECT extname FROM pg_extension WHERE extname = 'timescaledb';",
            conn))
        {
            var extName = await extCmd.ExecuteScalarAsync() as string;
            Assert.Equal("timescaledb", extName);
        }
    }

    [IntegrationFact(Suite = "TimescaleDb")]
    public async Task DbUpMigrationsAreIdempotentAndProvisionExpectedSchemaObjects()
    {
        var config = IntegrationTestConfig.Load();
        var migrator = new DbUpSchemaMigrator();

        var firstRun = await migrator.MigrateAsync(config.Database);
        Assert.True(firstRun.Succeeded, firstRun.ErrorMessage);

        var secondRun = await migrator.MigrateAsync(config.Database);
        Assert.True(secondRun.Succeeded, secondRun.ErrorMessage);
        Assert.Empty(secondRun.ExecutedScripts);

        // Also exercise CLI `db init` against live TimescaleDB.
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runtime = IntegrationTestHelpers.CreateCliRuntime(config);

        var exitCode = await CliApplication.RunAsync(
            ["db", "init", "--format", "json"],
            stdout,
            stderr,
            runtime);
        Assert.True(exitCode == ExitCodes.Success, $"Expected exit 0 from 'db init', got {exitCode}. stderr:\n{stderr}");

        using var doc = JsonDocument.Parse(stdout.ToString());
        Assert.True(doc.RootElement.GetProperty("succeeded").GetBoolean());
        Assert.Equal(0, doc.RootElement.GetProperty("scripts_executed").GetInt32());

        await using var dataSource = new NpgsqlDataSourceBuilder(config.Database.ConnectionString).Build();
        await using var conn = await dataSource.OpenConnectionAsync();

        // Confirm core tables exist.
        foreach (var tableName in new[] { "sessions", "session_tags", "tag_samples", "tag_writes" })
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = @name);",
                conn);
            cmd.Parameters.AddWithValue("name", tableName);
            Assert.True((bool)(await cmd.ExecuteScalarAsync() ?? false), $"Table '{tableName}' is missing.");
        }

        // Confirm tag_samples is a TimescaleDB hypertable.
        await using (var htCmd = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM timescaledb_information.hypertables WHERE hypertable_name = 'tag_samples');",
            conn))
        {
            Assert.True((bool)(await htCmd.ExecuteScalarAsync() ?? false), "tag_samples is not registered as a TimescaleDB hypertable.");
        }

        // Confirm v_tag_samples view exists.
        await using (var viewCmd = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM information_schema.views WHERE table_schema = 'public' AND table_name = 'v_tag_samples');",
            conn))
        {
            Assert.True((bool)(await viewCmd.ExecuteScalarAsync() ?? false), "View 'v_tag_samples' is missing.");
        }

        // Confirm delete_session(uuid) function exists.
        await using (var fnCmd = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'public' AND p.proname = 'delete_session');",
            conn))
        {
            Assert.True((bool)(await fnCmd.ExecuteScalarAsync() ?? false), "Function 'delete_session(UUID)' is missing.");
        }
    }
}
