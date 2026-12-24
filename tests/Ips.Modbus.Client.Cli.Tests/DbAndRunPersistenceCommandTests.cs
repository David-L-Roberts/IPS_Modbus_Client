using System.Text.Json;
using Ips.Modbus.Client.Cli;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Cli.Tests;

public sealed class DbAndRunPersistenceCommandTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 23, 2, 0, 0, TimeSpan.Zero);
    private readonly string _tempDir;

    public DbAndRunPersistenceCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ips-dbcli-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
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

    [Theory]
    [InlineData("repl", "--db-host", "localhost")]
    [InlineData("read", "--host", "127.0.0.1", "--address", "HR:0", "--db-host", "localhost")]
    [InlineData("db", "init", "--db-host", "localhost", "--db-name", "ips", "--no-auto-migrate")]
    public async Task DbFlagsAreStrictlyScopedToAuthorizedCommands(params string[] args)
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);
        var exitCode = await CliApplication.RunAsync(args, stdout, stderr, runtime);

        Assert.Equal(ExitCodes.ValidationError, exitCode);
        Assert.NotEmpty(stderr.ToString());
    }

    [Fact]
    public async Task DbInitRunsMigrationsAcrossFormatsAndHandlesMissingConfigAndFailureWithRedaction()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        var migrator = new FakeSchemaMigrator
        {
            ResultToReturn = new SchemaMigrationResult(true, ["001_initial_schema.sql"], null),
        };

        // 1) JSON success
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(
                server,
                time,
                IsOutputRedirected: true,
                NoColorEnv: null,
                CreateSchemaMigrator: (_, _, _) => migrator);

            var exitCode = await CliApplication.RunAsync(
                ["db", "init", "--db-host", "db.local", "--db-name", "ips", "--db-password", "TopSecretPw!", "--format", "json"],
                stdout,
                stderr,
                runtime);

            Assert.Equal(ExitCodes.Success, exitCode);
            Assert.Equal(1, migrator.CallCount);
            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.True(doc.RootElement.GetProperty("succeeded").GetBoolean());
            Assert.Equal(1, doc.RootElement.GetProperty("scripts_executed").GetInt32());
        }

        // 2) Missing DB config => exit 6
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);
            var exitCode = await CliApplication.RunAsync(["db", "init"], stdout, stderr, runtime);
            Assert.Equal(ExitCodes.DatabaseError, exitCode);
        }

        // 3) Same-layer conflict => exit 2
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);
            var exitCode = await CliApplication.RunAsync(
                ["db", "init", "--db-connection-string", "Host=a;Database=b", "--db-host", "c"],
                stdout,
                stderr,
                runtime);
            Assert.Equal(ExitCodes.ValidationError, exitCode);
        }

        // 4) Migration failure => exit 6 with password redacted
        migrator.ResultToReturn = new SchemaMigrationResult(false, [], "auth failed for password=TopSecretPw!");
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(
                server,
                time,
                IsOutputRedirected: true,
                NoColorEnv: null,
                CreateSchemaMigrator: (_, _, _) => migrator);

            var exitCode = await CliApplication.RunAsync(
                ["db", "init", "--db-host", "db.local", "--db-name", "ips", "--db-password", "TopSecretPw!"],
                stdout,
                stderr,
                runtime);

            Assert.Equal(ExitCodes.DatabaseError, exitCode);
            Assert.DoesNotContain("TopSecretPw!", stderr.ToString(), StringComparison.Ordinal);
            Assert.Contains("***REDACTED***", stderr.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DbDeleteSessionDeletesAtomicallyAndHandlesInvalidUuidAndDbFailure()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        var sessionId = UuidV7.NewGuid(time);
        var repo = new FakeTagHistoryRepository
        {
            DeleteResultFactory = _ => new DeleteSessionResult(DeletedSamples: 42, DeletedSessions: 1),
        };

        // 1) Success JSON
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(
                server,
                time,
                IsOutputRedirected: true,
                NoColorEnv: null,
                CreateTagHistoryRepository: (_, _, _) => repo);

            var exitCode = await CliApplication.RunAsync(
                ["db", "delete-session", sessionId.ToString("D"), "--db-host", "db.local", "--db-name", "ips", "--format", "json"],
                stdout,
                stderr,
                runtime);

            Assert.Equal(ExitCodes.Success, exitCode);
            Assert.Equal([sessionId], repo.DeletedSessionIds);
            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.Equal(sessionId.ToString("D"), doc.RootElement.GetProperty("session_id").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("deleted_sessions").GetInt32());
            Assert.Equal(42, doc.RootElement.GetProperty("deleted_samples").GetInt32());
        }

        // 2) Invalid UUID => exit 2
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);
            var exitCode = await CliApplication.RunAsync(
                ["db", "delete-session", "not-a-uuid", "--db-host", "db.local", "--db-name", "ips"],
                stdout,
                stderr,
                runtime);
            Assert.Equal(ExitCodes.ValidationError, exitCode);
        }

        // 3) DB failure => exit 6
        repo.FailOnDelete = new InvalidOperationException("connection reset");
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(
                server,
                time,
                IsOutputRedirected: true,
                NoColorEnv: null,
                CreateTagHistoryRepository: (_, _, _) => repo);

            var exitCode = await CliApplication.RunAsync(
                ["db", "delete-session", sessionId.ToString("D"), "--db-host", "db.local", "--db-name", "ips"],
                stdout,
                stderr,
                runtime);

            Assert.Equal(ExitCodes.DatabaseError, exitCode);
            Assert.Contains("connection reset", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task RunWithActiveTagHistoryAutoMigratesPersistsFilteredSamplesAndCompletesSession()
    {
        var csvPath = WriteFile("tags.csv", """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Volt_A,RO,UINT16,CDAB,1.0,0.0,V,1,OnChange,5,0,5000,Voltage A
            ModbusTCP,COIL:0,Reset_Cmd,WO,BOOL,ABCD,1.0,0.0,,1,None,,,,Write-only reset
            """);

        var manifestPath = WriteFile("manifest.jsonc", $$"""
            {
              // Comment stripped before storing manifest_json
              "schema_version": "1.0",
              "session_name": "Healthy_DB_Run",
              "target_servers": [
                {
                  "name": "PLC_A",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.10",
                  "server_protocol_address_id": 1,
                  "tag_prefix": "A.",
                  "poll_period_ms": 1000,
                  "tag_mapping_csv": "{{EscapeJson(csvPath)}}",
                  "enable_tag_history": true
                }
              ]
            }
            """);

        var time = new TrackingFakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 230;

        var migrator = new FakeSchemaMigrator();
        var repo = new FakeTagHistoryRepository();

        var env = new Dictionary<string, string?>
        {
            ["IPS_DB_HOST"] = "db.local",
            ["IPS_DB_NAME"] = "ips_hist",
            ["IPS_DB_PASSWORD"] = "EnvDbSecret99!",
            ["IPS_DB_BATCH_SIZE"] = "10",
            ["IPS_DB_FLUSH_INTERVAL_MS"] = "500",
        };

        using var rawStdout = new StringWriter();
        using var rawStderr = new StringWriter();
        var stdout = TextWriter.Synchronized(rawStdout);
        var stderr = TextWriter.Synchronized(rawStderr);
        using var cts = new CancellationTokenSource();
        var runtime = new CliRuntimeContext(
            server,
            time,
            IsOutputRedirected: true,
            NoColorEnv: null,
            GetEnvironmentVariable: key => env.GetValueOrDefault(key),
            BaseDirectory: _tempDir,
            CreateSchemaMigrator: (_, _, _) => migrator,
            CreateTagHistoryRepository: (_, _, _) => repo);

        var runTask = CliApplication.RunAsync(
            ["run", "--manifest", manifestPath, "--format", "ndjson"],
            stdout,
            stderr,
            runtime,
            cts.Token);

        var completed = false;
        int exitCode;
        try
        {
            // First poll: 230 logged to stdout AND history baseline.
            await WaitUntilAsync(() =>
                CountLines(ReadWriter(stdout, rawStdout)) >= 1
                && time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(1000)) >= 1);

            // Second poll (+1s): change to 232 (< deadband 5) => stdout emits, history suppresses!
            server.HoldingRegisters[0] = 232;
            time.Advance(TimeSpan.FromMilliseconds(1000));
            await WaitUntilAsync(() =>
                CountLines(ReadWriter(stdout, rawStdout)) >= 2
                && time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(1000)) >= 2);

            // Third poll (+1s): change to 236 (diff 6 >= deadband 5 vs 230) => history logs!
            server.HoldingRegisters[0] = 236;
            time.Advance(TimeSpan.FromMilliseconds(1000));
            await WaitUntilAsync(() => CountLines(ReadWriter(stdout, rawStdout)) >= 3);

            await cts.CancelAsync();
            exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
            completed = true;
        }
        finally
        {
            if (!completed)
            {
                await cts.CancelAsync();
                try
                {
                    await runTask.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch
                {
                }
            }
        }

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(1, migrator.CallCount);
        Assert.Single(repo.Sessions);

        var session = repo.Sessions[0];
        Assert.Equal("Healthy_DB_Run", session.SessionName);
        Assert.Equal(SessionStatus.Completed, session.Status);
        Assert.NotNull(session.EndedAt);
        Assert.DoesNotContain("//", session.ManifestJson, StringComparison.Ordinal);
        Assert.Equal(64, session.ManifestSha256.Length);

        // session_tags includes WO Tag and normalized endianness.
        Assert.Equal(2, repo.SessionTags.Count);
        var voltTag = Assert.Single(repo.SessionTags, static t => t.TagName == "A.Volt_A");
        Assert.Equal("CDAB", voltTag.Endianness);
        Assert.Contains(repo.SessionTags, static t => t.TagName == "A.Reset_Cmd" && t.HistoryMode == "None");

        // Only 2 samples persisted (230 and 236; 232 suppressed by deadband 5).
        Assert.Equal(2, repo.Samples.Count);
        Assert.Equal([230L, 236L], repo.Samples.OrderBy(static s => s.Time).Select(static s => s.ValueInt!.Value).ToArray());

        // Password never appears in stdout or stderr.
        Assert.DoesNotContain("EnvDbSecret99!", ReadWriter(stdout, rawStdout), StringComparison.Ordinal);
        Assert.DoesNotContain("EnvDbSecret99!", ReadWriter(stderr, rawStderr), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunSkipsAutoMigrationWithNoAutoMigrateAndFailsFastWhenUnreachable()
    {
        var csvPath = WriteFile("tags2.csv", """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Volt_A,RO,UINT16,ABCD,1.0,0.0,V,1,EveryPoll,,,,Voltage A
            """);

        var manifestPath = WriteFile("manifest2.jsonc", $$"""
            {
              "schema_version": "1.0",
              "session_name": "NoAutoMigrate_Run",
              "target_servers": [
                {
                  "name": "PLC_A",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.10",
                  "server_protocol_address_id": 1,
                  "tag_mapping_csv": "{{EscapeJson(csvPath)}}",
                  "enable_tag_history": true
                }
              ]
            }
            """);

        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 100;

        var migrator = new FakeSchemaMigrator();
        var repo = new FakeTagHistoryRepository();

        // 1) --no-auto-migrate skips migration
        using (var rawStdout = new StringWriter())
        using (var rawStderr = new StringWriter())
        using (var cts = new CancellationTokenSource())
        {
            var stdout = TextWriter.Synchronized(rawStdout);
            var stderr = TextWriter.Synchronized(rawStderr);
            var runtime = new CliRuntimeContext(
                server,
                time,
                IsOutputRedirected: true,
                NoColorEnv: null,
                CreateSchemaMigrator: (_, _, _) => migrator,
                CreateTagHistoryRepository: (_, _, _) => repo);

            var runTask = CliApplication.RunAsync(
                ["run", "--manifest", manifestPath, "--db-host", "db.local", "--db-name", "ips", "--no-auto-migrate", "--format", "ndjson"],
                stdout,
                stderr,
                runtime,
                cts.Token);

            var completed = false;
            int exitCode;
            try
            {
                await WaitUntilAsync(() => CountLines(ReadWriter(stdout, rawStdout)) >= 1);
                await cts.CancelAsync();
                exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
                completed = true;
            }
            finally
            {
                if (!completed)
                {
                    await cts.CancelAsync();
                    try
                    {
                        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    catch
                    {
                    }
                }
            }

            Assert.Equal(ExitCodes.Success, exitCode);
            Assert.Equal(0, migrator.CallCount);
        }

        // 2) Startup DB failure fails fast with exit 6 BEFORE connecting Modbus
        await using var untouchedServer = new InMemoryModbusTcpServer(time);
        var failingRepo = new FakeTagHistoryRepository
        {
            FailOnRegister = new InvalidOperationException("connection refused password=RunFailSecret!"),
        };
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(
                untouchedServer,
                time,
                IsOutputRedirected: true,
                NoColorEnv: null,
                CreateSchemaMigrator: (_, _, _) => migrator,
                CreateTagHistoryRepository: (_, _, _) => failingRepo);

            var exitCode = await CliApplication.RunAsync(
                ["run", "--manifest", manifestPath, "--db-host", "db.local", "--db-name", "ips", "--db-password", "RunFailSecret!", "--no-auto-migrate"],
                stdout,
                stderr,
                runtime);

            Assert.Equal(ExitCodes.DatabaseError, exitCode);
            Assert.Equal(0, untouchedServer.ConnectionCount);
            Assert.DoesNotContain("RunFailSecret!", stderr.ToString(), StringComparison.Ordinal);
            Assert.Contains("***REDACTED***", stderr.ToString(), StringComparison.Ordinal);
        }
    }

    private string WriteFile(string name, string content)
    {
        var path = Path.Combine(_tempDir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static string EscapeJson(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal);

    private static string ReadWriter(TextWriter syncWriter, StringWriter inner)
    {
        lock (syncWriter)
        {
            return inner.ToString();
        }
    }

    private static int CountLines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;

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
