using System.Collections.Concurrent;
using System.Text.Json;
using Ips.Modbus.Client.Cli;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Xunit;

namespace Ips.Modbus.Client.Cli.Tests;

public sealed class DbOutageAndReplayCliTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 23, 6, 0, 0, TimeSpan.Zero);
    private readonly string _tempDir;
    private readonly string _spoolDir;

    public DbOutageAndReplayCliTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ips-dboutage-cli-{Guid.NewGuid():N}");
        _spoolDir = Path.Combine(_tempDir, "spool");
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

    [Fact]
    public async Task RunWithAllowOfflineStartPollsImmediatelyAndBootstrapsOnRecovery()
    {
        var manifestPath = CreateManifestAndCsv("offline");
        var time = new TrackingFakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 240;

        var dbOnline = 0;
        var callOrder = new ConcurrentQueue<string>();
        var migrator = new FakeSchemaMigrator
        {
            OnMigrateAsync = (_, _) =>
            {
                if (Volatile.Read(ref dbOnline) == 0)
                {
                    return Task.FromResult(new SchemaMigrationResult(
                        false,
                        [],
                        "connection refused",
                        new NpgsqlException("refused", new IOException("refused"))));
                }

                callOrder.Enqueue("migrate");
                return Task.FromResult(new SchemaMigrationResult(true, ["001_initial_schema.sql"], null));
            },
        };
        var repo = new FakeTagHistoryRepository
        {
            OnRegisterAsync = (_, _, _) =>
            {
                callOrder.Enqueue("register");
                return Task.CompletedTask;
            },
            OnInsertSamplesAsync = (_, _) =>
            {
                if (Volatile.Read(ref dbOnline) == 0)
                {
                    throw new NpgsqlException("down", new IOException("down"));
                }

                callOrder.Enqueue("insert");
                return Task.CompletedTask;
            },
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
            BaseDirectory: _tempDir,
            CreateSchemaMigrator: (_, _, _) => migrator,
            CreateTagHistoryRepository: (_, _, _) => repo);

        var runTask = CliApplication.RunAsync(
            ["run", "--manifest", manifestPath, "--db-host", "db.local", "--db-name", "ips", "--db-allow-offline-start", "--db-spool-dir", _spoolDir, "--format", "ndjson"],
            stdout,
            stderr,
            runtime,
            cts.Token);

        var completed = false;
        int exitCode;
        try
        {
            await WaitUntilAsync(() =>
                CountLines(ReadWriter(stdout, rawStdout)) >= 1
                && time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(1000)) >= 1);
            Assert.Empty(repo.Sessions);

            // Bring DB online and advance time past reconnect backoff (up to 1.2s with +20% jitter).
            // Advance gently if the 1s PeriodicTimer re-armed the backoff delay concurrently.
            Volatile.Write(ref dbOnline, 1);
            time.Advance(TimeSpan.FromSeconds(2));
            var polls = 0;
            await WaitUntilAsync(() =>
            {
                if (repo.Samples.Count >= 1)
                {
                    return true;
                }

                if (++polls % 10 == 0)
                {
                    time.Advance(TimeSpan.FromMilliseconds(500));
                }

                return false;
            });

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
        Assert.Equal(["migrate", "register", "insert"], callOrder.Take(3).ToArray());
        Assert.Single(repo.Sessions);
        Assert.Equal(SessionStatus.Completed, repo.Sessions[0].Status);
    }

    [Fact]
    public async Task RunWithAllowOfflineStartStillFailsFastOnPermanentAuthError()
    {
        var manifestPath = CreateManifestAndCsv("authfail");
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        var repo = new FakeTagHistoryRepository
        {
            FailOnRegister = new PostgresException("password auth failed", "FATAL", "FATAL", "28P01"),
        };

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(
            server,
            time,
            IsOutputRedirected: true,
            NoColorEnv: null,
            BaseDirectory: _tempDir,
            CreateSchemaMigrator: (_, _, _) => new FakeSchemaMigrator(),
            CreateTagHistoryRepository: (_, _, _) => repo);

        var exitCode = await CliApplication.RunAsync(
            ["run", "--manifest", manifestPath, "--db-host", "db.local", "--db-name", "ips", "--db-allow-offline-start", "--no-auto-migrate"],
            stdout,
            stderr,
            runtime);

        Assert.Equal(ExitCodes.DatabaseError, exitCode);
        Assert.Equal(0, server.ConnectionCount);
    }

    [Fact]
    public async Task RunMidSessionPermanentPrivilegeErrorStopsPollingAndExits6()
    {
        var manifestPath = CreateManifestAndCsv("privfail");
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 100;

        var env = new Dictionary<string, string?>
        {
            ["IPS_DB_HOST"] = "db.local",
            ["IPS_DB_NAME"] = "ips",
            ["IPS_DB_BATCH_SIZE"] = "1",
        };
        var repo = new FakeTagHistoryRepository
        {
            FailOnInsertSamples = new PostgresException("permission denied", "ERROR", "ERROR", "42501"),
        };

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(
            server,
            time,
            IsOutputRedirected: true,
            NoColorEnv: null,
            GetEnvironmentVariable: key => env.GetValueOrDefault(key),
            BaseDirectory: _tempDir,
            CreateSchemaMigrator: (_, _, _) => new FakeSchemaMigrator(),
            CreateTagHistoryRepository: (_, _, _) => repo);

        var exitCode = await CliApplication.RunAsync(
            ["run", "--manifest", manifestPath, "--no-auto-migrate", "--format", "ndjson"],
            stdout,
            stderr,
            runtime).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ExitCodes.DatabaseError, exitCode);
        Assert.Contains("permission denied", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunOutageShutdownDumpsToSpoolAndDbReplayRecoversAndCleansFolder()
    {
        var manifestPath = CreateManifestAndCsv("shutdown_replay");
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 220;

        var env = new Dictionary<string, string?>
        {
            ["IPS_DB_HOST"] = "db.local",
            ["IPS_DB_NAME"] = "ips",
            ["IPS_DB_BATCH_SIZE"] = "1",
        };
        var outageRepo = new FakeTagHistoryRepository
        {
            FailOnInsertSamples = new NpgsqlException("db down", new IOException("reset")),
        };

        // 1) Run hits outage and shuts down gracefully, dumping samples + completed session.json to spool.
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
                GetEnvironmentVariable: key => env.GetValueOrDefault(key),
                BaseDirectory: _tempDir,
                CreateSchemaMigrator: (_, _, _) => new FakeSchemaMigrator(),
                CreateTagHistoryRepository: (_, _, _) => outageRepo);

            var runTask = CliApplication.RunAsync(
                ["run", "--manifest", manifestPath, "--db-spool-dir", _spoolDir, "--no-auto-migrate", "--format", "ndjson"],
                stdout,
                stderr,
                runtime,
                cts.Token);

            var completed = false;
            int exitCode;
            try
            {
                await WaitUntilAsync(() => CountLines(ReadWriter(stdout, rawStdout)) >= 1);
                await Task.Delay(50);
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
            Assert.Contains("db replay", ReadWriter(stderr, rawStderr), StringComparison.OrdinalIgnoreCase);
        }

        Assert.True(Directory.Exists(_spoolDir));
        var sessionDirs = Directory.GetDirectories(_spoolDir);
        Assert.Single(sessionDirs);

        // 2) db replay recovers all records, marks completed, and deletes spool session folder.
        var recoveryRepo = new FakeTagHistoryRepository();
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(
                server,
                time,
                IsOutputRedirected: true,
                NoColorEnv: null,
                BaseDirectory: _tempDir,
                CreateTagHistoryRepository: (_, _, _) => recoveryRepo);

            var replayExit = await CliApplication.RunAsync(
                ["db", "replay", "--spool-dir", _spoolDir, "--db-host", "db.local", "--db-name", "ips", "--format", "json"],
                stdout,
                stderr,
                runtime);

            Assert.Equal(ExitCodes.Success, replayExit);
            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.Equal(1, doc.RootElement.GetProperty("sessions_succeeded").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("sessions_failed").GetInt32());
        }

        Assert.Single(recoveryRepo.Sessions);
        Assert.Equal(SessionStatus.Completed, recoveryRepo.Sessions[0].Status);
        Assert.NotNull(recoveryRepo.Sessions[0].EndedAt);
        Assert.NotEmpty(recoveryRepo.Samples);
        Assert.Empty(Directory.GetDirectories(_spoolDir));
    }

    [Fact]
    public async Task RunSecondCtrlCForceAbortSkipsShutdownTimeoutAndDumpsToSpool()
    {
        var manifestPath = CreateManifestAndCsv("force_abort");
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 333;

        var blockTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var env = new Dictionary<string, string?>
        {
            ["IPS_DB_HOST"] = "db.local",
            ["IPS_DB_NAME"] = "ips",
            ["IPS_DB_BATCH_SIZE"] = "1",
        };
        var repo = new FakeTagHistoryRepository
        {
            OnInsertSamplesAsync = async (_, ct) => await blockTcs.Task.WaitAsync(ct),
        };

        using var rawStdout = new StringWriter();
        using var rawStderr = new StringWriter();
        var stdout = TextWriter.Synchronized(rawStdout);
        var stderr = TextWriter.Synchronized(rawStderr);
        using var cancelCts = new CancellationTokenSource();
        using var forceAbortCts = new CancellationTokenSource();

        var runtime = new CliRuntimeContext(
            server,
            time,
            IsOutputRedirected: true,
            NoColorEnv: null,
            GetEnvironmentVariable: key => env.GetValueOrDefault(key),
            BaseDirectory: _tempDir,
            CreateSchemaMigrator: (_, _, _) => new FakeSchemaMigrator(),
            CreateTagHistoryRepository: (_, _, _) => repo,
            ForceAbortToken: forceAbortCts.Token);

        var runTask = CliApplication.RunAsync(
            ["run", "--manifest", manifestPath, "--db-spool-dir", _spoolDir, "--db-shutdown-timeout-ms", "60000", "--no-auto-migrate", "--format", "ndjson"],
            stdout,
            stderr,
            runtime,
            cancelCts.Token);

        var completed = false;
        int exitCode;
        try
        {
            await WaitUntilAsync(() => CountLines(ReadWriter(stdout, rawStdout)) >= 1);
            await cancelCts.CancelAsync();
            await Task.Delay(30);
            await forceAbortCts.CancelAsync();

            exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
            completed = true;
        }
        finally
        {
            if (!completed)
            {
                await cancelCts.CancelAsync();
                await forceAbortCts.CancelAsync();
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
        Assert.True(Directory.Exists(_spoolDir));
        Assert.Single(Directory.GetDirectories(_spoolDir));
    }

    [Fact]
    public async Task DbReplayHandlesEmptyDirMissingConfigInvalidFormatAndRedactsErrors()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        // 1) Empty spool dir => exit 0
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(
                server,
                time,
                IsOutputRedirected: true,
                NoColorEnv: null,
                CreateTagHistoryRepository: (_, _, _) => new FakeTagHistoryRepository());

            var exitCode = await CliApplication.RunAsync(
                ["db", "replay", "--db-spool-dir", _spoolDir, "--db-host", "db.local", "--db-name", "ips", "--format", "json"],
                stdout,
                stderr,
                runtime);

            Assert.Equal(ExitCodes.Success, exitCode);
            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.Equal(0, doc.RootElement.GetProperty("sessions_succeeded").GetInt32());
        }

        // 2) Missing DB config => exit 6
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);
            var exitCode = await CliApplication.RunAsync(["db", "replay", "--spool-dir", _spoolDir], stdout, stderr, runtime);
            Assert.Equal(ExitCodes.DatabaseError, exitCode);
        }

        // 3) Invalid format => exit 2
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);
            var exitCode = await CliApplication.RunAsync(["db", "replay", "--format", "yaml"], stdout, stderr, runtime);
            Assert.Equal(ExitCodes.ValidationError, exitCode);
        }

        // 4) DB error during replay => exit 6 with password redacted
        var sid = UuidV7.NewGuid(time);
        var spool = new Ips.Modbus.Client.Persistence.NdjsonSampleSpool(_spoolDir);
        await spool.SaveSessionMetadataAsync(new SpoolSessionMetadata(
            new SessionRecord(sid, "Fail_Replay", FixedNow, null, SessionStatus.Running, "0.1.0", "h", "sha", "{}"),
            []));

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(
                server,
                time,
                IsOutputRedirected: true,
                NoColorEnv: null,
                CreateTagHistoryRepository: (_, _, _) => new FakeTagHistoryRepository
                {
                    FailOnRegister = new InvalidOperationException("auth failed password=ReplaySecret!"),
                });

            var exitCode = await CliApplication.RunAsync(
                ["db", "replay", "--spool-dir", _spoolDir, "--db-host", "db.local", "--db-name", "ips", "--db-password", "ReplaySecret!"],
                stdout,
                stderr,
                runtime);

            Assert.Equal(ExitCodes.DatabaseError, exitCode);
            Assert.DoesNotContain("ReplaySecret!", stderr.ToString(), StringComparison.Ordinal);
            Assert.Contains("***REDACTED***", stderr.ToString(), StringComparison.Ordinal);
        }
    }

    private string CreateManifestAndCsv(string prefix)
    {
        var csvPath = Path.Combine(_tempDir, $"{prefix}.csv");
        File.WriteAllText(csvPath, """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Volt_A,RO,UINT16,ABCD,1.0,0.0,V,1,EveryPoll,,,,Voltage A
            """);

        var manifestPath = Path.Combine(_tempDir, $"{prefix}.jsonc");
        File.WriteAllText(manifestPath, $$"""
            {
              "schema_version": "1.0",
              "session_name": "{{prefix}}_Session",
              "target_servers": [
                {
                  "name": "PLC_A",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.10",
                  "server_protocol_address_id": 1,
                  "poll_period_ms": 1000,
                  "tag_mapping_csv": "{{csvPath.Replace("\\", "\\\\", StringComparison.Ordinal)}}",
                  "enable_tag_history": true
                }
              ]
            }
            """);
        return manifestPath;
    }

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
