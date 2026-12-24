using System.Text;
using Ips.Modbus.Client.Cli;
using Ips.Modbus.Client.Cli.Interactive;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Interactive;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.Protocol;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Xunit;

namespace Ips.Modbus.Client.Cli.Tests;

public sealed class RunInteractiveCommandTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    private readonly string _tempDir;

    public RunInteractiveCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ips-run-interactive-tests-{Guid.NewGuid():N}");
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
    [InlineData("--interactive")]
    [InlineData("-i")]
    public async Task RunInteractiveFailsFastWithExitCode2WhenInputIsRedirected(string flag)
    {
        var manifestPath = CreateSingleServerManifest("redirected_test");
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        var migratorCalled = false;
        var repoCalled = false;

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(
            server,
            time,
            IsOutputRedirected: true,
            NoColorEnv: null,
            IsInputRedirected: true,
            BaseDirectory: _tempDir,
            CreateSchemaMigrator: (_, _, _) => new FakeSchemaMigrator
            {
                OnMigrateAsync = (_, _) =>
                {
                    migratorCalled = true;
                    return Task.FromResult(new SchemaMigrationResult(true, [], null));
                },
            },
            CreateTagHistoryRepository: (_, _, _) =>
            {
                repoCalled = true;
                return new FakeTagHistoryRepository();
            });

        var exitCode = await CliApplication.RunAsync(
            ["run", "--manifest", manifestPath, flag, "--db-host", "db.local", "--db-name", "ips"],
            stdout,
            stderr,
            runtime);

        Assert.Equal(ExitCodes.ValidationError, exitCode);
        Assert.Contains("redirected", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, server.ConnectionCount);
        Assert.False(migratorCalled);
        Assert.False(repoCalled);
    }

    [Fact]
    public void InteractiveNoticeQueueDropsOldestWithSingleNoticeWhenFull()
    {
        var queue = new InteractiveNoticeQueue(capacity: 3);
        queue.Enqueue("first");
        queue.Enqueue("second");
        queue.Enqueue("third");
        queue.Enqueue("fourth");
        queue.Enqueue("fifth");

        using var writer = new StringWriter();
        queue.Flush(writer);
        var output = writer.ToString();

        Assert.Contains("2 older async notice(s) dropped", output, StringComparison.Ordinal);
        Assert.DoesNotContain("first", output, StringComparison.Ordinal);
        Assert.DoesNotContain("second", output, StringComparison.Ordinal);
        Assert.Contains("third", output, StringComparison.Ordinal);
        Assert.Contains("fourth", output, StringComparison.Ordinal);
        Assert.Contains("fifth", output, StringComparison.Ordinal);

        // Subsequent flush emits nothing when empty.
        using var second = new StringWriter();
        queue.Flush(second);
        Assert.Empty(second.ToString());
    }

    [Fact]
    public async Task RunInteractiveSuppressesBackgroundStdoutQueuesAsyncNoticesBetweenPromptsAndWritesFileLogAndOutFileInRealTime()
    {
        var manifestPath = CreateSingleServerManifest("modal_isolation", pollPeriodMs: 1000);
        var logFile = Path.Combine(_tempDir, "live.log");
        var outFile = Path.Combine(_tempDir, "live.ndjson");
        var time = new TrackingFakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 240;

        var repo = new FakeTagHistoryRepository();
        var migrator = new FakeSchemaMigrator();

        using var rawStdout = new StringWriter();
        using var rawStderr = new StringWriter();
        var stdout = TextWriter.Synchronized(rawStdout);
        var stderr = TextWriter.Synchronized(rawStderr);

        string? stdoutWhilePromptActive = null;
        string? stderrWhilePromptActive = null;
        string? logWhilePromptActive = null;
        string? outWhilePromptActive = null;

        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueAsync(async (prompt, _) =>
            {
                Assert.Equal("ips[modal_isolation]> ", prompt);

                // Wait for initial poll cycle to complete and enqueue sample (visible via --out).
                await WaitUntilAsync(() =>
                    CountLinesSafe(ReadSharedText(outFile)) >= 1
                    && time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(1000)) >= 1);
                time.Advance(TimeSpan.FromMilliseconds(1000));
                await WaitUntilAsync(() =>
                    repo.Samples.Count >= 1
                    && CountLinesSafe(ReadSharedText(outFile)) >= 2
                    && time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(1000)) >= 2);

                // Advance time through an extra poll cycle while prompt is active.
                var beforeExtraOutLines = CountLinesSafe(ReadSharedText(outFile));
                time.Advance(TimeSpan.FromMilliseconds(1000));
                await WaitUntilAsync(() =>
                    CountLinesSafe(ReadSharedText(outFile)) >= beforeExtraOutLines + 1
                    && time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(1000)) >= 3);

                // Trigger a transient DB failure so an async notice is emitted while prompt is active.
                repo.FailOnInsertSamples = new NpgsqlException("transient outage", new IOException("net down"));
                time.Advance(TimeSpan.FromMilliseconds(1000));
                // Wait for the rolling file logger's 1 s periodic flush timer (backed by FakeTimeProvider).
                await WaitUntilAsync(
                    () =>
                    {
                        time.Advance(TimeSpan.FromSeconds(1));
                        return ReadSharedText(logFile).Contains("Degraded", StringComparison.OrdinalIgnoreCase);
                    });

                stdoutWhilePromptActive = ReadWriter(stdout, rawStdout);
                stderrWhilePromptActive = ReadWriter(stderr, rawStderr);
                logWhilePromptActive = ReadSharedText(logFile);
                outWhilePromptActive = ReadSharedText(outFile);

                return ReplReadResult.FromLine("status");
            })
            .EnqueueLine("exit");

        var runtime = CreateInteractiveRuntime(server, time, reader, repo, migrator);

        var exitCode = await CliApplication.RunAsync(
            [
                "run",
                "--manifest", manifestPath,
                "-i",
                "--db-host", "db.local",
                "--db-name", "ips",
                "--db-spool-dir", Path.Combine(_tempDir, "spool"),
                "--log-file", logFile,
                "--out", outFile,
                "--format", "ndjson",
            ],
            stdout,
            stderr,
            runtime);

        Assert.True(exitCode == ExitCodes.Success, $"exit={exitCode}, stderr={ReadWriter(stderr, rawStderr)}");
        Assert.NotNull(stdoutWhilePromptActive);
        Assert.Empty(stdoutWhilePromptActive!);
        Assert.NotNull(stderrWhilePromptActive);
        Assert.DoesNotContain("Degraded", stderrWhilePromptActive!, StringComparison.OrdinalIgnoreCase);

        // Rolling file log and --out recorded in real time while prompt was open.
        Assert.Contains("Degraded", logWhilePromptActive!, StringComparison.OrdinalIgnoreCase);
        Assert.True(CountLinesSafe(outWhilePromptActive!) >= 1);

        // Queued async notices flushed cleanly to stderr between prompts.
        var finalStderr = ReadWriter(stderr, rawStderr);
        Assert.Contains("Degraded", finalStderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunInteractiveRejectsReplOnlyCommandsAndDisplaysLiveTagsStatusAndPromptIndicators()
    {
        var manifestPath = CreateMultiServerManifest(
            "modal_inspect",
            pollPeriodMs: 1000,
            serverBReadOnly: true,
            serverBEnableHistory: false);

        var time = new TrackingFakeTimeProvider(FixedNow);
        await using var serverA = new InMemoryModbusTcpServer(time);
        await using var serverB = new InMemoryModbusTcpServer(time);
        serverA.HoldingRegisters[0] = 240;
        serverA.HoldingRegisters[1] = 100;
        serverB.HoldingRegisters[0] = 55;

        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.10", 502, serverA);
        router.Register("10.0.1.20", 502, serverB);

        var logFile = Path.Combine(_tempDir, "modal_inspect.log");
        var repo = new FakeTagHistoryRepository();
        var spool = new InMemorySampleSpool();

        using var rawStdout = new StringWriter();
        using var rawStderr = new StringWriter();
        var stdout = TextWriter.Synchronized(rawStdout);
        var stderr = TextWriter.Synchronized(rawStderr);

        List<string> watchFlagCompletions = [];
        List<string> writeFlagCompletions = [];
        List<string> cmdCompletions = [];

        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueAsync(async (prompt, ct) =>
            {
                Assert.Equal("ips[modal_inspect]> ", prompt);
                await WaitUntilAsync(() =>
                    serverA.RecordedRequests.Count >= 1
                    && serverB.RecordedRequests.Count >= 1
                    && time.GetOneShotTimerCount(TimeSpan.FromSeconds(1)) >= 2);
                time.Advance(TimeSpan.FromSeconds(1));
                await WaitUntilAsync(() => repo.Samples.Count >= 1);
                return ReplReadResult.FromLine("help");
            })
            .EnqueueLine("connect 10.0.1.99 502")
            .EnqueueLine("disconnect")
            .EnqueueLine("load-tags some.csv")
            .EnqueueLine("tags")
            .EnqueueLine("status")
            .EnqueueLine("read A_Voltage")
            .EnqueueLine("target PLC_B")
            .EnqueueAsync((prompt, _) =>
            {
                Assert.Equal("ips[modal_inspect][RO]> ", prompt);

                // Force a Modbus exception on PLC_B to verify Bad quality shows up in tags.
                serverB.ResponseSelector = _ => ScriptedServerResponse.ModbusException(0x04);
                return Task.FromResult(ReplReadResult.FromLine("target PLC_A"));
            })
            .EnqueueAsync(async (prompt, ct) =>
            {
                Assert.Equal("ips[modal_inspect]> ", prompt);
                await WaitUntilAsync(() => time.GetOneShotTimerCount(TimeSpan.FromSeconds(1)) >= 4);
                var beforeB = serverB.RecordedRequests.Count;
                time.Advance(TimeSpan.FromSeconds(1));
                await WaitUntilAsync(() =>
                    serverB.RecordedRequests.Count >= beforeB + 1
                    && time.GetOneShotTimerCount(TimeSpan.FromSeconds(1)) >= 6);
                // Allow poller callback to update latest sample cache.
                await Task.Delay(50, ct);

                // Trigger DB Degraded transition for [DB:Degraded] prompt indicator.
                repo.FailOnInsertSamples = new NpgsqlException("db offline", new IOException("conn reset"));
                time.Advance(TimeSpan.FromSeconds(1));
                await WaitUntilAsync(() =>
                {
                    time.Advance(TimeSpan.FromSeconds(1));
                    return ReadSharedText(logFile).Contains("Degraded", StringComparison.OrdinalIgnoreCase);
                });
                return ReplReadResult.FromLine("tags");
            })
            .EnqueueAsync((prompt, _) =>
            {
                Assert.Equal("ips[modal_inspect][DB:Degraded]> ", prompt);
                return Task.FromResult(ReplReadResult.FromLine("status"));
            })
            .EnqueueLine("exit");

        var runtime = new CliRuntimeContext(
            router,
            time,
            IsOutputRedirected: true,
            NoColorEnv: null,
            IsErrorRedirected: true,
            BaseDirectory: _tempDir,
            IsInputRedirected: false,
            InputReader: TextReader.Null,
            CreateReplLineReader: provider =>
            {
                cmdCompletions = provider.GetCompletions(string.Empty, 0).Select(c => c.ReplacementText).ToList();
                watchFlagCompletions = provider.GetCompletions("watch --", 8).Select(c => c.ReplacementText).ToList();
                writeFlagCompletions = provider.GetCompletions("write --", 8).Select(c => c.ReplacementText).ToList();
                return reader;
            },
            CreateSchemaMigrator: (_, _, _) => new FakeSchemaMigrator(),
            CreateTagHistoryRepository: (_, _, _) => repo,
            CreateSampleSpool: _ => spool);

        var exitCode = await CliApplication.RunAsync(
            [
                "run",
                "--manifest", manifestPath,
                "-i",
                "--db-host", "db.local",
                "--db-name", "ips",
                "--db-spool-dir", Path.Combine(_tempDir, "spool"),
                "--log-file", logFile,
                "--format", "ndjson",
            ],
            stdout,
            stderr,
            runtime);

        Assert.True(exitCode == ExitCodes.Success, $"exit={exitCode}, stderr={ReadWriter(stderr, rawStderr)}");

        // repl-only commands omitted from completions and rejected at runtime.
        Assert.DoesNotContain("connect", cmdCompletions);
        Assert.DoesNotContain("disconnect", cmdCompletions);
        Assert.DoesNotContain("load-tags", cmdCompletions);
        Assert.DoesNotContain("--interval-ms", watchFlagCompletions);
        Assert.DoesNotContain("--fc", writeFlagCompletions);
        Assert.DoesNotContain("--and-mask", writeFlagCompletions);

        var allStderr = ReadWriter(stderr, rawStderr);
        Assert.Contains("'connect' is not available", allStderr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("'disconnect' is not available", allStderr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("'load-tags' is not available", allStderr, StringComparison.OrdinalIgnoreCase);

        var allStdout = ReadWriter(stdout, rawStdout);
        Assert.DoesNotContain("connect     Connect", allStdout, StringComparison.Ordinal);
        Assert.Contains("Write a mapped Tag (requires [y/N] or --yes)", allStdout, StringComparison.Ordinal);
        Assert.Contains("session_id:", allStdout, StringComparison.Ordinal);
        Assert.Contains("db_state: Healthy", allStdout, StringComparison.Ordinal);
        Assert.Contains("db_state: Degraded", allStdout, StringComparison.Ordinal);
        Assert.Contains("db_buffered_samples:", allStdout, StringComparison.Ordinal);
        Assert.Contains("db_buffered_writes:", allStdout, StringComparison.Ordinal);
        Assert.Contains("db_spool_bytes:", allStdout, StringComparison.Ordinal);

        // tags included live cached values & Sample Quality (Good + BadModbusException).
        Assert.Contains("\"value\":\"240\"", allStdout, StringComparison.Ordinal);
        Assert.Contains("\"quality\":\"Good\"", allStdout, StringComparison.Ordinal);
        Assert.Contains("\"quality\":\"BadModbusException\"", allStdout, StringComparison.Ordinal);

        // High-priority read succeeded.
        Assert.Contains("A_Voltage", allStdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunInteractiveReadFailsFastWhenTargetIsOffline()
    {
        var manifestPath = CreateSingleServerManifest("offline_read", pollPeriodMs: 1000);
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.EnqueueConnectFailure(new IOException("connection refused"));

        var repo = new FakeTagHistoryRepository();
        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueLine("read Voltage")
            .EnqueueLine("exit");

        using var rawStdout = new StringWriter();
        using var rawStderr = new StringWriter();
        var stdout = TextWriter.Synchronized(rawStdout);
        var stderr = TextWriter.Synchronized(rawStderr);
        var runtime = CreateInteractiveRuntime(server, time, reader, repo);

        var exitCode = await CliApplication.RunAsync(
            ["run", "--manifest", manifestPath, "-i", "--db-host", "db.local", "--db-name", "ips"],
            stdout,
            stderr,
            runtime);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Contains("Offline", ReadWriter(stderr, rawStderr), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunInteractiveWatchTapsBackgroundPollerWithZeroExtraWireTrafficRejectsIntervalMsAndReturnsCleanly()
    {
        var manifestPath = CreateSingleServerManifest("modal_watch", pollPeriodMs: 1000);
        var time = new TrackingFakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 230;

        var repo = new FakeTagHistoryRepository();
        Func<bool>? cancelHandler = null;
        var outFile = Path.Combine(_tempDir, "watch.ndjson");

        using var rawStdout = new StringWriter();
        using var rawStderr = new StringWriter();
        var stdout = TextWriter.Synchronized(rawStdout);
        var stderr = TextWriter.Synchronized(rawStderr);

        var requestsBeforeWatch1 = 0;
        var requestsAfterWatch1 = 0;
        var requestsBeforeWatch2 = 0;
        var requestsAfterWatch2 = 0;
        var expectedPollTimers = 1;

        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueAsync(async (_, _) =>
            {
                await WaitUntilAsync(() =>
                    CountLinesSafe(ReadSharedText(outFile)) >= 1
                    && time.GetOneShotTimerCount(TimeSpan.FromSeconds(1)) >= expectedPollTimers);
                return ReplReadResult.FromLine("watch --interval-ms 500");
            })
            .EnqueueLine("watch HR:99")
            .EnqueueAsync((_, _) =>
            {
                requestsBeforeWatch1 = server.RecordedRequests.Count;
                return Task.FromResult(ReplReadResult.FromLine("watch Voltage"));
            })
            .EnqueueModalWatchStop(async _ =>
            {
                // 3 scheduled poll ticks while watching via Enter stop.
                for (var i = 1; i <= 3; i++)
                {
                    var expectedOut = CountLinesSafe(ReadSharedText(outFile)) + 1;
                    await WaitUntilAsync(() => time.GetOneShotTimerCount(TimeSpan.FromSeconds(1)) >= expectedPollTimers);
                    time.Advance(TimeSpan.FromSeconds(1));
                    expectedPollTimers++;
                    await WaitUntilAsync(() =>
                        CountLinesSafe(ReadSharedText(outFile)) >= expectedOut
                        && time.GetOneShotTimerCount(TimeSpan.FromSeconds(1)) >= expectedPollTimers);
                }

                requestsAfterWatch1 = server.RecordedRequests.Count;
            })
            .EnqueueAsync((_, _) =>
            {
                // Verify watch --on-change and Ctrl+C return without pausing polling/DB ingestion.
                requestsBeforeWatch2 = server.RecordedRequests.Count;
                return Task.FromResult(ReplReadResult.FromLine("watch Voltage --on-change"));
            })
            .EnqueueModalWatchStop(async ct =>
            {
                // Same value -> suppressed; changed value -> emitted.
                var expectedOut = CountLinesSafe(ReadSharedText(outFile)) + 1;
                await WaitUntilAsync(() => time.GetOneShotTimerCount(TimeSpan.FromSeconds(1)) >= expectedPollTimers);
                time.Advance(TimeSpan.FromSeconds(1));
                expectedPollTimers++;
                await WaitUntilAsync(() =>
                    CountLinesSafe(ReadSharedText(outFile)) >= expectedOut
                    && time.GetOneShotTimerCount(TimeSpan.FromSeconds(1)) >= expectedPollTimers);

                server.HoldingRegisters[0] = 245;
                expectedOut = CountLinesSafe(ReadSharedText(outFile)) + 1;
                time.Advance(TimeSpan.FromSeconds(1));
                expectedPollTimers++;
                await WaitUntilAsync(() =>
                    CountLinesSafe(ReadSharedText(outFile)) >= expectedOut
                    && time.GetOneShotTimerCount(TimeSpan.FromSeconds(1)) >= expectedPollTimers);

                requestsAfterWatch2 = server.RecordedRequests.Count;
                Assert.NotNull(cancelHandler);
                Assert.True(cancelHandler!());
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            })
            .EnqueueAsync(async (_, _) =>
            {
                // Polling and DB ingestion continue uninterrupted after returning from watch.
                var outBefore = CountLinesSafe(ReadSharedText(outFile));
                await WaitUntilAsync(() => time.GetOneShotTimerCount(TimeSpan.FromSeconds(1)) >= expectedPollTimers);
                time.Advance(TimeSpan.FromSeconds(1));
                expectedPollTimers++;
                await WaitUntilAsync(() =>
                    CountLinesSafe(ReadSharedText(outFile)) >= outBefore + 1
                    && time.GetOneShotTimerCount(TimeSpan.FromSeconds(1)) >= expectedPollTimers);
                time.Advance(TimeSpan.FromSeconds(1));
                await WaitUntilAsync(() => repo.Samples.Count >= 4);
                return ReplReadResult.FromLine("exit");
            });

        var runtime = new CliRuntimeContext(
            server,
            time,
            IsOutputRedirected: true,
            NoColorEnv: null,
            IsErrorRedirected: true,
            BaseDirectory: _tempDir,
            IsInputRedirected: false,
            InputReader: TextReader.Null,
            CreateReplLineReader: _ => reader,
            SetInteractiveCancelHandler: handler => cancelHandler = handler,
            CreateSchemaMigrator: (_, _, _) => new FakeSchemaMigrator(),
            CreateTagHistoryRepository: (_, _, _) => repo);

        var exitCode = await CliApplication.RunAsync(
            [
                "run",
                "--manifest", manifestPath,
                "-i",
                "--db-host", "db.local",
                "--db-name", "ips",
                "--out", outFile,
                "--format", "ndjson",
            ],
            stdout,
            stderr,
            runtime);

        Assert.True(exitCode == ExitCodes.Success, $"exit={exitCode}, stderr={ReadWriter(stderr, rawStderr)}");
        Assert.Contains("--interval-ms", ReadWriter(stderr, rawStderr), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("HR:99", ReadWriter(stderr, rawStderr), StringComparison.OrdinalIgnoreCase);

        // Zero extra wire transactions during both watch invocations.
        Assert.Equal(3, requestsAfterWatch1 - requestsBeforeWatch1);
        Assert.Equal(2, requestsAfterWatch2 - requestsBeforeWatch2);

        var stdoutText = ReadWriter(stdout, rawStdout);
        Assert.Contains("230", stdoutText, StringComparison.Ordinal);
        Assert.Contains("245", stdoutText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunInteractiveWriteRejectsRawAddressesAndNeverAuditsPreFlightAbortsOrDeclinedConfirmations()
    {
        var manifestPath = CreateMultiServerManifest(
            "preflight_no_audit",
            pollPeriodMs: 1000,
            serverBReadOnly: true,
            serverBEnableHistory: false);

        var time = new FakeTimeProvider(FixedNow);
        await using var serverA = new InMemoryModbusTcpServer(time);
        await using var serverB = new InMemoryModbusTcpServer(time);
        serverA.HoldingRegisters[0] = 240;
        serverA.HoldingRegisters[1] = 100;
        serverB.HoldingRegisters[0] = 10;

        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.10", 502, serverA);
        router.Register("10.0.1.20", 502, serverB);

        var repo = new FakeTagHistoryRepository();
        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueAsync(async (_, _) =>
            {
                await WaitUntilAsync(() => serverA.RecordedRequests.Count >= 1 && serverB.RecordedRequests.Count >= 1);
                return ReplReadResult.FromLine("write HR:0 10 --yes");
            })
            .EnqueueLine("write --fc 6 --addr 0 10 --yes")
            .EnqueueLine("write B_Control 10 --yes")
            .EnqueueLine("write A_Voltage 10 --yes")
            .EnqueueLine("write B_ResetCmd 1 --verify --yes")
            .EnqueueLine("write A_Setpoint 99999 --yes")
            .EnqueueLine("write A_Setpoint 12.3")
            .EnqueueConfirmation("n")
            .EnqueueLine("exit");

        using var rawStdout = new StringWriter();
        using var rawStderr = new StringWriter();
        var stdout = TextWriter.Synchronized(rawStdout);
        var stderr = TextWriter.Synchronized(rawStderr);
        var runtime = CreateInteractiveRuntime(router, time, reader, repo);

        var exitCode = await CliApplication.RunAsync(
            ["run", "--manifest", manifestPath, "-i", "--db-host", "db.local", "--db-name", "ips", "--format", "ndjson"],
            stdout,
            stderr,
            runtime);

        Assert.True(exitCode == ExitCodes.Success, $"exit={exitCode}, stderr={ReadWriter(stderr, rawStderr)}");
        Assert.Equal(1, reader.ConfirmationReadCount);
        Assert.Empty(repo.Writes);
        Assert.DoesNotContain(serverA.RecordedRequests, r => r.FunctionCode is 0x05 or 0x06 or 0x0F or 0x10 or 0x16);
        Assert.DoesNotContain(serverB.RecordedRequests, r => r.FunctionCode is 0x05 or 0x06 or 0x0F or 0x10 or 0x16);

        var errText = ReadWriter(stderr, rawStderr);
        Assert.Contains("Only mapped Tag writes are allowed", errText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("read_only", errText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Access=RO", errText, StringComparison.Ordinal);
        Assert.Contains("Write cancelled", errText, StringComparison.Ordinal);

        // WO + --verify on a writable Target Server aborts at pre-flight step 4 (never audited).
        var woManifest = CreateMultiServerManifest("preflight_wo_verify", pollPeriodMs: 1000, serverBReadOnly: false, serverBEnableHistory: false);
        var woRepo = new FakeTagHistoryRepository();
        var woReader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueAsync(async (_, _) =>
            {
                await WaitUntilAsync(() => serverB.RecordedRequests.Count >= 1);
                return ReplReadResult.FromLine("write B_ResetCmd 1 --verify --yes");
            })
            .EnqueueLine("exit");
        using var woOut = new StringWriter();
        using var woErr = new StringWriter();
        var woRuntime = CreateInteractiveRuntime(router, time, woReader, woRepo);
        var woExit = await CliApplication.RunAsync(
            ["run", "--manifest", woManifest, "-i", "--db-host", "db.local", "--db-name", "ips"],
            TextWriter.Synchronized(woOut),
            TextWriter.Synchronized(woErr),
            woRuntime);
        Assert.Equal(ExitCodes.Success, woExit);
        Assert.Empty(woRepo.Writes);
        Assert.Contains("--verify", woErr.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(serverB.RecordedRequests, r => r.FunctionCode is 0x05 or 0x06 or 0x0F or 0x10 or 0x16);

        // Pre-confirmation Offline write also never audits.
        var offlineManifest = CreateSingleServerManifest("preflight_offline", pollPeriodMs: 1000);
        await using var offlineServer = new InMemoryModbusTcpServer(time);
        offlineServer.EnqueueConnectFailure(new IOException("refused"));
        var offlineRepo = new FakeTagHistoryRepository();
        var offlineReader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueLine("write Voltage 55 --yes")
            .EnqueueLine("exit");
        using var offOut = new StringWriter();
        using var offErr = new StringWriter();
        var offRuntime = CreateInteractiveRuntime(offlineServer, time, offlineReader, offlineRepo);
        var offExit = await CliApplication.RunAsync(
            ["run", "--manifest", offlineManifest, "-i", "--db-host", "db.local", "--db-name", "ips"],
            TextWriter.Synchronized(offOut),
            TextWriter.Synchronized(offErr),
            offRuntime);
        Assert.Equal(ExitCodes.Success, offExit);
        Assert.Empty(offlineRepo.Writes);
        Assert.Contains("Offline", offErr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunInteractiveWriteAuditsAllDispatchedOutcomesIncludingDisabledTagHistoryAndWoTagsAndEmitsMetric()
    {
        var manifestPath = CreateMultiServerManifest(
            "audit_all",
            pollPeriodMs: 1000,
            serverBReadOnly: false,
            serverBEnableHistory: false);

        var time = new TrackingFakeTimeProvider(FixedNow);
        await using var serverA = new InMemoryModbusTcpServer(time);
        await using var serverB = new InMemoryModbusTcpServer(time);
        serverA.HoldingRegisters[0] = 240;
        serverA.HoldingRegisters[1] = 100;
        serverB.HoldingRegisters[0] = 10;
        serverB.HoldingRegisters[1] = 0;

        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.10", 502, serverA);
        router.Register("10.0.1.20", 502, serverB);

        var repo = new FakeTagHistoryRepository();
        using var metrics = new TestMetricCollector();

        var failWriteWithException = false;
        var corruptVerifyReadBack = false;
        serverA.ResponseSelector = req =>
        {
            if (failWriteWithException && req.FunctionCode == 0x06)
            {
                failWriteWithException = false;
                return ScriptedServerResponse.ModbusException(0x04);
            }

            if (corruptVerifyReadBack && req.FunctionCode == 0x03)
            {
                var startOffset = (req.Frame[8] << 8) | req.Frame[9];
                var quantity = (req.Frame[10] << 8) | req.Frame[11];
                if (startOffset == 1 && quantity == 1)
                {
                    corruptVerifyReadBack = false;
                    return ScriptedServerResponse.ReadHoldingRegisters(999);
                }
            }

            return null;
        };

        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueAsync(async (_, _) =>
            {
                await WaitUntilAsync(() => serverA.RecordedRequests.Count >= 1 && serverB.RecordedRequests.Count >= 1);
                // 1) Scaled RW write with --verify (delay 0, atomic).
                return ReplReadResult.FromLine("write A_Setpoint 12.5 --verify --yes");
            })
            // 2) Write on PLC_B (enable_tag_history: false).
            .EnqueueLine("write B_Control 77 --yes")
            // 3) Write on Access=WO Tag on PLC_B.
            .EnqueueLine("write B_ResetCmd 1 --yes")
            // 4) Dispatched write returning Modbus exception 0x04.
            .EnqueueAsync((_, _) =>
            {
                failWriteWithException = true;
                return Task.FromResult(ReplReadResult.FromLine("write A_Setpoint 14.0 --yes"));
            })
            // 5) Dispatched write with --verify mismatch.
            .EnqueueAsync((_, _) =>
            {
                corruptVerifyReadBack = true;
                return Task.FromResult(ReplReadResult.FromLine("write A_Setpoint 15.0 --verify --yes"));
            })
            // 6) Connection goes Offline between [y/N] prompt display and confirmation "y".
            .EnqueueLine("write A_Setpoint 16.0")
            .EnqueueConfirmationAsync(async ct =>
            {
                serverA.ResponseSelector = _ => ScriptedServerResponse.Hang();
                var beforeTimeoutTimers = time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(500));
                var beforeFc03 = serverA.RecordedRequests.Count(r => r.FunctionCode == 0x03);
                await WaitUntilAsync(() => time.GetOneShotTimerCount(TimeSpan.FromSeconds(1)) >= 2);
                // Trigger background poll failure to mark PLC_A Offline while awaiting [y/N].
                time.Advance(TimeSpan.FromSeconds(1));
                await WaitUntilAsync(() =>
                    serverA.RecordedRequests.Count(r => r.FunctionCode == 0x03) >= beforeFc03 + 1
                    && time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(500)) >= beforeTimeoutTimers + 1);
                time.Advance(TimeSpan.FromMilliseconds(600));
                await WaitUntilAsync(() => serverA.FaultedConnectionCount >= 1);
                await Task.Delay(50, ct);
                return "y";
            })
            .EnqueueLine("exit");

        using var rawStdout = new StringWriter();
        using var rawStderr = new StringWriter();
        var stdout = TextWriter.Synchronized(rawStdout);
        var stderr = TextWriter.Synchronized(rawStderr);
        var runtime = CreateInteractiveRuntime(router, time, reader, repo);

        var exitCode = await CliApplication.RunAsync(
            ["run", "--manifest", manifestPath, "-i", "--db-host", "db.local", "--db-name", "ips", "--format", "ndjson"],
            stdout,
            stderr,
            runtime);

        Assert.True(exitCode == ExitCodes.Success, $"exit={exitCode}, stderr={ReadWriter(stderr, rawStderr)}");

        // All 6 dispatched writes recorded in tag_writes with valid RFC 9562 UUIDv7 IDs and valid session_tags FKs.
        Assert.Equal(6, repo.Writes.Count);
        var tagsById = repo.SessionTags.ToDictionary(t => t.TagId);
        foreach (var audit in repo.Writes)
        {
            var beBytes = audit.WriteId.ToByteArray(bigEndian: true);
            Assert.Equal(7, beBytes[6] >> 4);
            Assert.True(tagsById.ContainsKey(audit.TagId));
            Assert.Equal(repo.Sessions[0].SessionId, audit.SessionId);
        }

        // Verify exact outcomes.
        var w1 = repo.Writes[0];
        Assert.Equal("A_Setpoint", tagsById[w1.TagId].TagName);
        Assert.True(w1.Succeeded);
        Assert.True(w1.Verified);
        Assert.Equal("12.5", w1.RequestedValue);

        // Atomic --verify (delay 0): very next request on serverA after write FC06 (125) is verify read FC03 @ HR:1.
        var reqListA = serverA.RecordedRequests.ToList();
        var writeIdx = reqListA.FindIndex(r => r.FunctionCode == 0x06 && ((r.Frame[10] << 8) | r.Frame[11]) == 125);
        Assert.True(writeIdx >= 0 && writeIdx + 1 < reqListA.Count);
        Assert.Equal(0x03, reqListA[writeIdx + 1].FunctionCode);
        Assert.Equal(1, (reqListA[writeIdx + 1].Frame[8] << 8) | reqListA[writeIdx + 1].Frame[9]);

        // Server B (enable_tag_history: false): audited in tag_writes, ZERO rows in tag_samples.
        var w2 = repo.Writes[1];
        Assert.Equal("B_Control", tagsById[w2.TagId].TagName);
        Assert.True(w2.Succeeded);
        Assert.DoesNotContain(repo.Samples, s => tagsById[s.TagId].TargetServerName == "PLC_B");

        // Access=WO Tag audited with valid session_tags FK.
        var w3 = repo.Writes[2];
        Assert.Equal("B_ResetCmd", tagsById[w3.TagId].TagName);
        Assert.True(w3.Succeeded);
        Assert.Null(w3.Verified);

        // Modbus exception 0x04 audited.
        var w4 = repo.Writes[3];
        Assert.False(w4.Succeeded);
        Assert.NotNull(w4.ErrorDetail);
        Assert.Contains("0x04", w4.ErrorDetail, StringComparison.OrdinalIgnoreCase);

        // Verify mismatch audited.
        var w5 = repo.Writes[4];
        Assert.False(w5.Succeeded);
        Assert.False(w5.Verified);
        Assert.NotNull(w5.ErrorDetail);

        // Went Offline between [y/N] prompt and confirmation "y" audited.
        var w6 = repo.Writes[5];
        Assert.False(w6.Succeeded);
        Assert.NotNull(w6.ErrorDetail);
        Assert.Contains("Offline", w6.ErrorDetail, StringComparison.OrdinalIgnoreCase);

        // ips.db.writes.audited metric incremented for all 6 writes.
        var auditedTotal = metrics.Measurements
            .Where(m => m.InstrumentName == IpsMetricNames.DbWritesAudited)
            .Sum(m => m.Value);
        Assert.Equal(6, auditedTotal);
    }

    [Fact]
    public async Task RunInteractiveWriteWithNonZeroVerifyDelayReleasesGateForPolling()
    {
        var manifestPath = CreateSingleServerManifest("verify_delay_gate", pollPeriodMs: 100);
        var time = new TrackingFakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 10;

        var repo = new FakeTagHistoryRepository();
        var writeExecutedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnRequestReceived = req =>
        {
            if (req.FunctionCode == 0x06)
            {
                writeExecutedTcs.TrySetResult();
            }
        };

        var driverTask = Task.CompletedTask;
        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueAsync(async (_, ct) =>
            {
                await WaitUntilAsync(() =>
                    server.RecordedRequests.Count >= 1
                    && time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(100)) >= 1);
                driverTask = Task.Run(async () =>
                {
                    await writeExecutedTcs.Task.WaitAsync(ct);
                    var afterWriteCount = server.RecordedRequests.Count;
                    // Poll period is 100ms while verify-delay-ms is 200ms: poll must acquire the released gate first.
                    await WaitUntilAsync(() =>
                        time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(200)) >= 1
                        && time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(100)) >= 1);
                    time.Advance(TimeSpan.FromMilliseconds(100));
                    await WaitUntilAsync(() =>
                        server.RecordedRequests.Count >= afterWriteCount + 1
                        && time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(100)) >= 2);
                    time.Advance(TimeSpan.FromMilliseconds(100));
                }, ct);
                return ReplReadResult.FromLine("write Voltage 50 --verify --verify-delay-ms 200 --yes");
            })
            .EnqueueAsync(async (_, _) =>
            {
                await driverTask;
                return ReplReadResult.FromLine("exit");
            });

        using var rawStdout = new StringWriter();
        using var rawStderr = new StringWriter();
        var stdout = TextWriter.Synchronized(rawStdout);
        var stderr = TextWriter.Synchronized(rawStderr);
        var runtime = CreateInteractiveRuntime(server, time, reader, repo);

        var exitCode = await CliApplication.RunAsync(
            ["run", "--manifest", manifestPath, "-i", "--db-host", "db.local", "--db-name", "ips", "--format", "ndjson"],
            stdout,
            stderr,
            runtime);

        Assert.True(exitCode == ExitCodes.Success, $"exit={exitCode}, stderr={ReadWriter(stderr, rawStderr)}");
        Assert.Single(repo.Writes);
        Assert.True(repo.Writes[0].Succeeded);
        Assert.True(repo.Writes[0].Verified);

        // Expect [..., FC06(write), FC03(poll during 200ms delay), FC03(verify read-back)].
        var reqs = server.RecordedRequests.ToList();
        var writeIndex = reqs.FindIndex(r => r.FunctionCode == 0x06);
        Assert.True(writeIndex >= 0 && writeIndex + 2 < reqs.Count);
        Assert.Equal(0x03, reqs[writeIndex + 1].FunctionCode);
        Assert.Equal(0x03, reqs[writeIndex + 2].FunctionCode);
    }

    [Fact]
    public async Task RunInteractiveWriteBuffersAuditInOutageSpoolWhenDbDegradedAndGracefulExitUpdatesSession()
    {
        var manifestPath = CreateSingleServerManifest("degraded_write_spool", pollPeriodMs: 1000);
        var logFile = Path.Combine(_tempDir, "degraded_write.log");
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 100;

        var repo = new FakeTagHistoryRepository();
        var spool = new InMemorySampleSpool();

        using var rawStdout = new StringWriter();
        using var rawStderr = new StringWriter();
        var stdout = TextWriter.Synchronized(rawStdout);
        var stderr = TextWriter.Synchronized(rawStderr);

        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueAsync(async (_, _) =>
            {
                await WaitUntilAsync(() => server.RecordedRequests.Count >= 1);
                repo.FailOnInsertSamples = new NpgsqlException("db down", new IOException("reset"));
                repo.FailOnInsertWrites = new NpgsqlException("db down", new IOException("reset"));
                time.Advance(TimeSpan.FromSeconds(1));
                await WaitUntilAsync(() =>
                {
                    time.Advance(TimeSpan.FromSeconds(1));
                    return ReadSharedText(logFile).Contains("Degraded", StringComparison.OrdinalIgnoreCase);
                });
                return ReplReadResult.FromLine("write Voltage 222 --yes");
            })
            .EnqueueAsync((prompt, _) =>
            {
                Assert.Equal("ips[degraded_write_spool][DB:Degraded]> ", prompt);
                return Task.FromResult(ReplReadResult.FromLine("status"));
            })
            .EnqueueLine("exit");

        var runtime = CreateInteractiveRuntime(
            server,
            time,
            reader,
            repo,
            spool: spool,
            getEnvironmentVariable: static key => key == "IPS_DB_RECONNECT_MIN_DELAY_MS" ? "30000" : null);

        var exitCode = await CliApplication.RunAsync(
            [
                "run",
                "--manifest", manifestPath,
                "-i",
                "--db-host", "db.local",
                "--db-name", "ips",
                "--db-spool-dir", Path.Combine(_tempDir, "spool"),
                "--log-file", logFile,
                "--format", "ndjson",
            ],
            stdout,
            stderr,
            runtime);

        Assert.True(exitCode == ExitCodes.Success, $"exit={exitCode}, stderr={ReadWriter(stderr, rawStderr)}");
        var outText = ReadWriter(stdout, rawStdout);
        Assert.Contains("db_state: Degraded", outText, StringComparison.Ordinal);
        Assert.Contains("db_buffered_writes: 1", outText, StringComparison.Ordinal);

        // Graceful shutdown preserved the Write Audit Record + completed session.json in the Outage Spool.
        var pendingSessions = await spool.ListPendingSessionsAsync();
        Assert.Single(pendingSessions);
        var sessionId = pendingSessions[0];
        var metadata = await spool.ReadSessionMetadataAsync(sessionId);
        Assert.NotNull(metadata);
        Assert.Equal(SessionStatus.Completed, metadata!.Session.Status);
        Assert.NotNull(metadata.Session.EndedAt);

        var segments = await spool.ListSegmentsAsync(sessionId);
        var writeSegment = Assert.Single(segments, s => s.Kind == SpoolSegmentKind.Writes);
        var spooledWrites = await spool.ReadWriteSegmentAsync(sessionId, writeSegment);
        var spooledWrite = Assert.Single(spooledWrites);
        Assert.Equal("222", spooledWrite.RequestedValue);
        Assert.True(spooledWrite.Succeeded);
    }

    [Theory]
    [InlineData("exit")]
    [InlineData("quit")]
    [InlineData("eof")]
    public async Task RunInteractiveExitQuitAndEofPerformGracefulSessionCompletion(string exitCommand)
    {
        var manifestPath = CreateSingleServerManifest($"graceful_{exitCommand}", pollPeriodMs: 1000);
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 215;

        var repo = new FakeTagHistoryRepository();
        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueAsync(async (_, _) =>
            {
                await WaitUntilAsync(() => server.RecordedRequests.Count >= 1);
                return exitCommand == "eof"
                    ? ReplReadResult.Eof()
                    : ReplReadResult.FromLine(exitCommand);
            });

        using var rawStdout = new StringWriter();
        using var rawStderr = new StringWriter();
        var stdout = TextWriter.Synchronized(rawStdout);
        var stderr = TextWriter.Synchronized(rawStderr);
        var runtime = CreateInteractiveRuntime(server, time, reader, repo);

        var exitCode = await CliApplication.RunAsync(
            ["run", "--manifest", manifestPath, "-i", "--db-host", "db.local", "--db-name", "ips"],
            stdout,
            stderr,
            runtime);

        Assert.True(exitCode == ExitCodes.Success, $"exit={exitCode}, stderr={ReadWriter(stderr, rawStderr)}");
        var session = Assert.Single(repo.Sessions);
        Assert.Equal(SessionStatus.Completed, session.Status);
        Assert.NotNull(session.EndedAt);
        Assert.True(repo.Samples.Count >= 1);
    }

    private string CreateSingleServerManifest(string sessionName, int pollPeriodMs = 500)
    {
        var csvPath = Path.Combine(_tempDir, $"{sessionName}_tags.csv");
        File.WriteAllText(
            csvPath,
            """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Voltage,RW,UINT16,ABCD,1.0,0.0,V,1,EveryPoll,,,,Line voltage
            """);

        var manifestPath = Path.Combine(_tempDir, $"{sessionName}_manifest.jsonc");
        var escapedCsv = csvPath.Replace("\\", "\\\\", StringComparison.Ordinal);
        File.WriteAllText(
            manifestPath,
            $$"""
            {
              "schema_version": "1.0",
              "session_name": "{{sessionName}}",
              "target_servers": [
                {
                  "enabled": true,
                  "name": "PLC_1",
                  "protocol": "ModbusTCP",
                  "server_ip": "127.0.0.1",
                  "server_port": 502,
                  "server_protocol_address_id": 1,
                  "poll_period_ms": {{pollPeriodMs}},
                  "poll_timeout_ms": 500,
                  "poll_retries": 1,
                  "reconnect_delay_ms": 500,
                  "enable_tag_history": true,
                  "tag_mapping_csv": "{{escapedCsv}}"
                }
              ]
            }
            """);
        return manifestPath;
    }

    private string CreateMultiServerManifest(
        string sessionName,
        int pollPeriodMs = 1000,
        bool serverBReadOnly = false,
        bool serverBEnableHistory = false)
    {
        var csvA = Path.Combine(_tempDir, $"{sessionName}_a.csv");
        File.WriteAllText(
            csvA,
            """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Voltage,RO,UINT16,ABCD,1.0,0.0,V,1,EveryPoll,,,,Voltage A
            ModbusTCP,HR:1,Setpoint,RW,UINT16,ABCD,0.1,0.0,V,1,EveryPoll,,,,Setpoint A
            """);

        var csvB = Path.Combine(_tempDir, $"{sessionName}_b.csv");
        File.WriteAllText(
            csvB,
            """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Control,RW,UINT16,ABCD,1.0,0.0,,1,EveryPoll,,,,Control B
            ModbusTCP,HR:1,ResetCmd,WO,UINT16,ABCD,1.0,0.0,,1,None,,,,Reset command B
            """);

        var manifestPath = Path.Combine(_tempDir, $"{sessionName}_manifest.jsonc");
        var escapedCsvA = csvA.Replace("\\", "\\\\", StringComparison.Ordinal);
        var escapedCsvB = csvB.Replace("\\", "\\\\", StringComparison.Ordinal);
        File.WriteAllText(
            manifestPath,
            $$"""
            {
              "schema_version": "1.0",
              "session_name": "{{sessionName}}",
              "target_servers": [
                {
                  "enabled": true,
                  "name": "PLC_A",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.10",
                  "server_port": 502,
                  "server_protocol_address_id": 1,
                  "poll_period_ms": {{pollPeriodMs}},
                  "poll_timeout_ms": 500,
                  "poll_retries": 0,
                  "reconnect_delay_ms": 500,
                  "read_only": false,
                  "enable_tag_history": true,
                  "tag_prefix": "A_",
                  "tag_mapping_csv": "{{escapedCsvA}}"
                },
                {
                  "enabled": true,
                  "name": "PLC_B",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.20",
                  "server_port": 502,
                  "server_protocol_address_id": 2,
                  "poll_period_ms": {{pollPeriodMs}},
                  "poll_timeout_ms": 500,
                  "poll_retries": 0,
                  "reconnect_delay_ms": 500,
                  "read_only": {{(serverBReadOnly ? "true" : "false")}},
                  "enable_tag_history": {{(serverBEnableHistory ? "true" : "false")}},
                  "tag_prefix": "B_",
                  "tag_mapping_csv": "{{escapedCsvB}}"
                }
              ]
            }
            """);
        return manifestPath;
    }

    private CliRuntimeContext CreateInteractiveRuntime(
        ITcpStreamConnector connector,
        TimeProvider time,
        ScriptedReplLineReader reader,
        FakeTagHistoryRepository repo,
        FakeSchemaMigrator? migrator = null,
        ISampleSpool? spool = null,
        Func<string, string?>? getEnvironmentVariable = null) =>
        new(
            connector,
            time,
            IsOutputRedirected: true,
            NoColorEnv: null,
            IsErrorRedirected: true,
            GetEnvironmentVariable: getEnvironmentVariable,
            BaseDirectory: _tempDir,
            IsInputRedirected: false,
            InputReader: TextReader.Null,
            CreateReplLineReader: _ => reader,
            CreateSchemaMigrator: (_, _, _) => migrator ?? new FakeSchemaMigrator(),
            CreateTagHistoryRepository: (_, _, _) => repo,
            CreateSampleSpool: spool is not null ? _ => spool : null);

    private static string ReadWriter(TextWriter syncWriter, StringWriter inner)
    {
        lock (syncWriter)
        {
            return inner.ToString();
        }
    }

    private static string ReadSharedText(string path)
    {
        if (!File.Exists(path))
        {
            return string.Empty;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static int CountLinesSafe(string text) =>
        string.IsNullOrEmpty(text)
            ? 0
            : text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException("Condition was not met within the timeout window.");
            }

            await Task.Delay(10);
        }
    }
}
