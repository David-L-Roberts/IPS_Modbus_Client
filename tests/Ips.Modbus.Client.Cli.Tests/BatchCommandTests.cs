using System.Text.Json;
using Ips.Modbus.Client.Cli;
using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Cli.Tests;

public sealed class BatchCommandTests : IDisposable
{
    private const string CsvHeader =
        "Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description";

    private static readonly DateTimeOffset FixedNow = new(2026, 12, 23, 13, 30, 0, TimeSpan.Zero);
    private readonly string _tempDir;

    public BatchCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ips-batch-cli-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DryRunValidatesAndEmitsPlanWithZeroNetworkAndZeroDb()
    {
        var manifestPath = CreateSingleServerManifest(enableHistory: true);
        var batchPath = WriteFile("dry.jsonc", """
            {
              "schema_version": "1.0",
              "name": "DryRunBatch",
              "steps": [
                { "name": "set_sp", "op": "write", "tag": "Setpoint", "value": 12.5, "verify": true },
                { "name": "check_sp", "op": "assert", "tag": "Setpoint", "condition": "eq", "expected": 12.5 }
              ]
            }
            """);

        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        var repoCreated = false;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(
            server,
            time,
            IsOutputRedirected: true,
            NoColorEnv: null,
            IsInputRedirected: true,
            CreateTagHistoryRepository: (_, _, _) =>
            {
                repoCreated = true;
                return new FakeTagHistoryRepository();
            });

        var exitCode = await CliApplication.RunAsync(
            ["batch", batchPath, "--manifest", manifestPath, "--dry-run", "--format", "json"],
            stdout,
            stderr,
            runtime);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(0, server.ConnectionCount);
        Assert.False(repoCreated);

        using var doc = JsonDocument.Parse(stdout.ToString());
        Assert.True(doc.RootElement.GetProperty("dry_run").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("succeeded").GetBoolean());
        Assert.Equal(2, doc.RootElement.GetProperty("steps").GetArrayLength());
        Assert.Equal("planned", doc.RootElement.GetProperty("steps")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task SingleUpfrontConfirmationHonorsNonTtyDeclineAcceptAndZeroWriteNoPrompt()
    {
        var manifestPath = CreateSingleServerManifest(enableHistory: false);
        var writeBatch = WriteFile("writes.jsonc", """
            {
              "schema_version": "1.0",
              "steps": [
                { "op": "write", "tag": "Setpoint", "value": 10.0 },
                { "op": "write", "tag": "Setpoint", "value": 20.0 }
              ]
            }
            """);
        var readBatch = WriteFile("reads.jsonc", """
            {
              "schema_version": "1.0",
              "steps": [ { "op": "read", "tag": "Temp" } ]
            }
            """);

        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        // 1. Non-TTY with writes and no --yes exits 2 before connecting.
        using (var o = new StringWriter())
        using (var e = new StringWriter())
        {
            var code = await CliApplication.RunAsync(
                ["batch", writeBatch, "--manifest", manifestPath],
                o, e,
                new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null, IsInputRedirected: true));
            Assert.Equal(ExitCodes.ValidationError, code);
            Assert.Equal(0, server.ConnectionCount);
        }

        // 2. TTY decline exits 2 before connecting and prompts once.
        using (var o = new StringWriter())
        using (var e = new StringWriter())
        {
            var code = await CliApplication.RunAsync(
                ["batch", writeBatch, "--manifest", manifestPath],
                o, e,
                new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null, IsInputRedirected: false, InputReader: new StringReader("n\n")));
            Assert.Equal(ExitCodes.ValidationError, code);
            Assert.Contains("Execute 2 write(s)? [y/N]", e.ToString(), StringComparison.Ordinal);
            Assert.Equal(0, server.ConnectionCount);
        }

        // 3. TTY single 'y' executes both writes.
        using (var o = new StringWriter())
        using (var e = new StringWriter())
        {
            var code = await CliApplication.RunAsync(
                ["batch", writeBatch, "--manifest", manifestPath, "--format", "json"],
                o, e,
                new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null, IsInputRedirected: false, InputReader: new StringReader("y\n")));
            Assert.Equal(ExitCodes.Success, code);
            Assert.Contains("Execute 2 write(s)? [y/N]", e.ToString(), StringComparison.Ordinal);
            Assert.Equal((ushort)200, server.HoldingRegisters[1]);
        }

        // 4. Zero-write batch never prompts even on non-TTY.
        using (var o = new StringWriter())
        using (var e = new StringWriter())
        {
            var code = await CliApplication.RunAsync(
                ["batch", readBatch, "--manifest", manifestPath, "--format", "json"],
                o, e,
                new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null, IsInputRedirected: true));
            Assert.Equal(ExitCodes.Success, code);
        }
    }

    [Fact]
    public async Task AutoDbPersistsWriteAuditAndCheckpointSamplesWhileNoDbSkipsPersistence()
    {
        var manifestPath = CreateSingleServerManifest(enableHistory: true);
        var batchPath = WriteFile("audit.jsonc", """
            {
              "schema_version": "1.0",
              "steps": [
                { "op": "write", "tag": "Setpoint", "value": 33.0, "verify": true },
                { "op": "write", "tag": "CmdOnly", "value": 7 },
                { "op": "write", "address": "HR:5", "value": 99 },
                { "op": "read", "tag": "Temp" },
                { "op": "assert", "tag": "Setpoint", "condition": "eq", "expected": 33.0 }
              ]
            }
            """);

        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 215;

        var repo = new FakeTagHistoryRepository();
        var migrator = new FakeSchemaMigrator();

        using (var o = new StringWriter())
        using (var e = new StringWriter())
        {
            var runtime = new CliRuntimeContext(
                server,
                time,
                IsOutputRedirected: true,
                NoColorEnv: null,
                IsInputRedirected: true,
                BaseDirectory: _tempDir,
                CreateSchemaMigrator: (_, _, _) => migrator,
                CreateTagHistoryRepository: (_, _, _) => repo);

            var code = await CliApplication.RunAsync(
                ["batch", batchPath, "--manifest", manifestPath, "--yes", "--format", "json", "--db-host", "db.local", "--db-name", "ips"],
                o, e, runtime);

            Assert.Equal(ExitCodes.Success, code);
            Assert.Equal(SessionStatus.Completed, repo.Sessions.Single().Status);
            // 2 mapped-Tag writes (Setpoint + CmdOnly WO); raw HR:5 write is log-only.
            Assert.Equal(2, repo.Writes.Count);
            // 2 checkpoint samples (read Temp + assert Setpoint).
            Assert.Equal(2, repo.Samples.Count);
        }

        // --no-db skips DB creation completely.
        var noDbRepoCreated = false;
        using (var o = new StringWriter())
        using (var e = new StringWriter())
        {
            var runtime = new CliRuntimeContext(
                server,
                time,
                IsOutputRedirected: true,
                NoColorEnv: null,
                IsInputRedirected: true,
                BaseDirectory: _tempDir,
                CreateTagHistoryRepository: (_, _, _) =>
                {
                    noDbRepoCreated = true;
                    return new FakeTagHistoryRepository();
                });

            var code = await CliApplication.RunAsync(
                ["batch", batchPath, "--manifest", manifestPath, "--yes", "--no-db", "--format", "json"],
                o, e, runtime);

            Assert.Equal(ExitCodes.Success, code);
            Assert.False(noDbRepoCreated);
        }
    }

    [Fact]
    public async Task IsolatesBatchOutCsvAndNdjsonFromBackgroundPollOut()
    {
        var manifestPath = CreateSingleServerManifest(enableHistory: true);
        var batchPath = WriteFile("isolate.jsonc", """
            {
              "schema_version": "1.0",
              "poll_on_start": true,
              "steps": [
                { "name": "await_poll", "op": "wait_until", "tag": "Temp", "condition": "eq", "expected": 24.0, "timeout_ms": 5000 },
                { "name": "bulk", "op": "read", "tags": ["Temp", "Setpoint"] },
                { "name": "stop", "op": "stop_polling" }
              ]
            }
            """);

        var outCsv = Path.Combine(_tempDir, "steps.csv");
        var pollOut = Path.Combine(_tempDir, "polls.ndjson");
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 240;
        server.HoldingRegisters[1] = 300;

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null, IsInputRedirected: true, BaseDirectory: _tempDir);

        var runTask = CliApplication.RunAsync(
            ["batch", batchPath, "--manifest", manifestPath, "--no-db", "--format", "ndjson", "--out", outCsv, "--poll-out", pollOut],
            stdout, stderr, runtime);
        var deadline = Environment.TickCount64 + 5000;
        while (!runTask.IsCompleted && Environment.TickCount64 < deadline)
        {
            await Task.Delay(10);
            time.Advance(TimeSpan.FromMilliseconds(250));
        }

        var code = await runTask;

        Assert.Equal(ExitCodes.Success, code);

        // NDJSON stdout ends with record_type=summary and has zero poll sample rows.
        var ndjsonLines = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.True(ndjsonLines.Length >= 3);
        using (var summaryDoc = JsonDocument.Parse(ndjsonLines[^1]))
        {
            Assert.Equal("summary", summaryDoc.RootElement.GetProperty("record_type").GetString());
        }

        // CSV --out expands bulk read into one row per Tag.
        var csvLines = File.ReadAllLines(outCsv);
        Assert.Equal("step_index,step_name,op,target,tag,address,status,duration_ms,value,raw_hex,units,expected,verified,error_category,error", csvLines[0]);
        Assert.Contains(csvLines, l => l.Contains(",bulk,read,PLC1,Temp,", StringComparison.Ordinal));
        Assert.Contains(csvLines, l => l.Contains(",bulk,read,PLC1,Setpoint,", StringComparison.Ordinal));

        // --poll-out contains only canonical sample records (no step_index / record_type).
        Assert.True(File.Exists(pollOut));
        var pollLines = File.ReadAllLines(pollOut);
        Assert.NotEmpty(pollLines);
        foreach (var line in pollLines)
        {
            using var pDoc = JsonDocument.Parse(line);
            Assert.False(pDoc.RootElement.TryGetProperty("step_index", out _));
            Assert.True(pDoc.RootElement.TryGetProperty("quality", out _));
        }
    }

    [Fact]
    public async Task SigIntMidDelayCancelsStopsPollersEmitsPartialSummaryMarksSessionFailedAndExits130()
    {
        var manifestPath = CreateSingleServerManifest(enableHistory: true);
        var batchPath = WriteFile("interrupt.jsonc", """
            {
              "schema_version": "1.0",
              "poll_on_start": true,
              "steps": [
                { "name": "long_wait", "op": "delay", "duration_ms": 60000 },
                { "name": "after_wait", "op": "read", "tag": "Temp" }
              ]
            }
            """);

        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        var repo = new FakeTagHistoryRepository();
        var migrator = new FakeSchemaMigrator();
        using var cts = new CancellationTokenSource();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(
            server,
            time,
            IsOutputRedirected: true,
            NoColorEnv: null,
            IsInputRedirected: true,
            BaseDirectory: _tempDir,
            CreateSchemaMigrator: (_, _, _) => migrator,
            CreateTagHistoryRepository: (_, _, _) => repo);

        var runTask = CliApplication.RunAsync(
            ["batch", batchPath, "--manifest", manifestPath, "--format", "json", "--db-host", "db.local", "--db-name", "ips"],
            stdout, stderr, runtime, cts.Token);

        await Task.Delay(100);
        await cts.CancelAsync();
        var exitCode = await runTask;

        Assert.Equal(ExitCodes.Interrupted, exitCode);
        Assert.Equal(SessionStatus.Failed, repo.Sessions.Single().Status);

        using var doc = JsonDocument.Parse(stdout.ToString());
        Assert.Equal(ExitCodes.Interrupted, doc.RootElement.GetProperty("exit_code").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("counts").GetProperty("skipped").GetInt32());
    }

    [Fact]
    public async Task UpfrontPolicyGateAbortsWithExitTwoEvenWithContinueOnErrorAndZeroConnections()
    {
        var manifestPath = CreateSingleServerManifest(enableHistory: false);
        var roAndVerifyBatch = WriteFile("policy_gate.jsonc", """
            {
              "schema_version": "1.0",
              "steps": [
                { "op": "read", "tag": "Temp" },
                { "op": "write", "tag": "Temp", "value": 10 },
                { "op": "write", "tag": "CmdOnly", "value": 1 }
              ]
            }
            """);

        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exitCode = await CliApplication.RunAsync(
            ["batch", roAndVerifyBatch, "--manifest", manifestPath, "--read-only", "--verify", "--continue-on-error", "--yes"],
            stdout,
            stderr,
            new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null, IsInputRedirected: true));

        Assert.Equal(ExitCodes.ValidationError, exitCode);
        Assert.Equal(0, server.ConnectionCount);
        var err = stderr.ToString();
        Assert.Contains("read-only", err, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("write-only", err, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MissingDbConfigWhenHistoryEnabledReturnsExitSixWithoutNoDb()
    {
        var manifestPath = CreateSingleServerManifest(enableHistory: true);
        var batchPath = WriteFile("needs_db.jsonc", """
            {
              "schema_version": "1.0",
              "steps": [ { "op": "read", "tag": "Temp" } ]
            }
            """);

        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exitCode = await CliApplication.RunAsync(
            ["batch", batchPath, "--manifest", manifestPath],
            stdout,
            stderr,
            new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null, IsInputRedirected: true, BaseDirectory: _tempDir));

        Assert.Equal(ExitCodes.DatabaseError, exitCode);
        Assert.Equal(0, server.ConnectionCount);
        Assert.Contains("--no-db", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ContinueOnErrorReturnsFirstFailureExitCodeAndTableNoColorStripsAnsi()
    {
        var manifestPath = CreateSingleServerManifest(enableHistory: false);
        var batchPath = WriteFile("continue_cli.jsonc", """
            {
              "schema_version": "1.0",
              "steps": [
                { "name": "ok_read", "op": "read", "tag": "Temp" },
                { "name": "bad_assert", "op": "assert", "tag": "Temp", "condition": "eq", "expected": 99.0 },
                { "name": "after_fail", "op": "delay", "duration_ms": 0 }
              ]
            }
            """);

        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 240;

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exitCode = await CliApplication.RunAsync(
            ["batch", batchPath, "--manifest", manifestPath, "--continue-on-error", "--format", "table", "--no-color"],
            stdout,
            stderr,
            new CliRuntimeContext(server, time, IsOutputRedirected: false, NoColorEnv: null, IsInputRedirected: true));

        Assert.Equal(ExitCodes.VerifyMismatch, exitCode);
        var text = stdout.ToString();
        Assert.DoesNotContain("\x1b[", text, StringComparison.Ordinal);
        Assert.Contains("PASSED", text, StringComparison.Ordinal);
        Assert.Contains("FAILED", text, StringComparison.Ordinal);
        Assert.Contains("passed=2 failed=1 skipped=0", text, StringComparison.Ordinal);
    }

    private string CreateSingleServerManifest(bool enableHistory)
    {
        WriteFile("tags.csv", string.Join(
            '\n',
            CsvHeader,
            "ModbusTCP,HR:0,Temp,RO,UINT16,ABCD,0.1,0,C,1,OnChange,0,0,1000,Temperature",
            "ModbusTCP,HR:1,Setpoint,RW,UINT16,ABCD,0.1,0,C,1,OnChange,0,0,1000,Setpoint",
            "ModbusTCP,HR:2,CmdOnly,WO,UINT16,ABCD,1,0,/,1,None,0,0,0,Command"));
        return WriteFile("session.jsonc", $$"""
            {
              "schema_version": "1.0",
              "session_name": "CliBatchTest",
              "target_servers": [
                {
                  "enabled": true,
                  "name": "PLC1",
                  "protocol": "ModbusTCP",
                  "server_ip": "127.0.0.1",
                  "server_protocol_address_id": 1,
                  "poll_period_ms": 1000,
                  "poll_timeout_ms": 500,
                  "enable_tag_history": {{(enableHistory ? "true" : "false")}},
                  "tag_mapping_csv": "tags.csv"
                }
              ]
            }
            """);
    }

    private string WriteFile(string relativePath, string content)
    {
        var fullPath = Path.Combine(_tempDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
        return fullPath;
    }
}
