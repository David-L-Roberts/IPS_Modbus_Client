using Ips.Modbus.Client.Core.Batch;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.Client.Core.Polling;
using Ips.Modbus.Protocol;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class BatchRunnerTests : IDisposable
{
    private const string CsvHeader =
        "Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description";

    private static readonly DateTimeOffset FixedNow = new(2026, 12, 23, 13, 0, 0, TimeSpan.Zero);
    private readonly string _tempDir;

    public BatchRunnerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ips-batch-runner-tests-{Guid.NewGuid():N}");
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
    public async Task ExecutesAllSevenOperationsReusesConnectionAndEmitsNestedBatchSpans()
    {
        var manifestPath = CreateSingleServerManifest(pollPeriodMs: 1000, enableHistory: true);
        var batchPath = WriteFile("all_ops.jsonc", """
            {
              "schema_version": "1.0",
              "name": "AllOps",
              "steps": [
                { "name": "start", "op": "start_polling" },
                { "name": "start_dup", "op": "start_polling" },
                { "name": "write_sp", "op": "write", "tag": "Setpoint", "value": 42.5, "verify": true },
                { "name": "read_all", "op": "read", "all_tags": true },
                { "name": "assert_sp", "op": "assert", "tag": "Setpoint", "condition": "eq", "expected": 42.5 },
                { "name": "wait_sub", "op": "wait_until", "tag": "Setpoint", "condition": "eq", "expected": 42.5, "timeout_ms": 5000 },
                { "name": "wait_raw", "op": "wait_until", "address": "HR:1", "scale_multiplier": 0.1, "condition": "eq", "expected": 42.5, "timeout_ms": 1000, "interval_ms": 200 },
                { "name": "pause", "op": "delay", "duration_ms": 500 },
                { "name": "stop", "op": "stop_polling" },
                { "name": "stop_noop", "op": "stop_polling" }
              ]
            }
            """);

        var load = BatchScriptLoader.LoadFromFile(batchPath, manifestPath);
        Assert.True(load.IsValid, string.Join("; ", load.Errors.Select(e => e.Message)));

        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 250; // Temp = 25.0
        server.HoldingRegisters[1] = 100; // Setpoint = 10.0

        using var collector = new TestActivityCollector();
        using var telemetry = new IpsTelemetry(IpsResourceInfo.Create(time, "batch-test"));
        var sink = new RecordingDiagnosticsSink();

        await using var runner = new BatchRunner(
            load.Batch!,
            "batch-test",
            UuidV7.NewGuid(time),
            server,
            time,
            sink,
            telemetry: telemetry);

        var runTask = runner.ExecuteAsync();
        await WaitUntilAsync(() => runTask.IsCompleted, time, TimeSpan.FromMilliseconds(250));
        var result = await runTask;

        Assert.True(result.Succeeded, string.Join("; ", result.Steps.Where(s => s.Error != null).Select(s => $"{s.StepName}: {s.Error}")));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(10, result.Counts.Passed);
        Assert.Equal(0, result.Counts.Failed);
        Assert.Equal(0, result.Counts.Skipped);
        Assert.Equal(1, server.ConnectionCount);
        Assert.Equal((ushort)425, server.HoldingRegisters[1]);

        // Verify bulk all_tags skips WO Tag.
        var readAll = result.Steps.Single(s => s.StepName == "read_all");
        Assert.NotNull(readAll.Items);
        Assert.Equal(["Temp", "Setpoint"], readAll.Items.Select(i => i.Tag));

        // Verify Activity spans: batch.run -> batch.step and modbus.poll_cycle parented under batch.run.
        // Scope to batchRun.TraceId because xUnit runs other test classes concurrently in the same process.
        var batchRun = Assert.Single(
            collector.Activities,
            a => a.OperationName == IpsActivityNames.BatchRun
                && string.Equals(a.GetTagItem(IpsTelemetryAttributes.SessionId) as string, "batch-test", StringComparison.Ordinal));
        var scopedActivities = collector.Activities.Where(a => a.TraceId == batchRun.TraceId).ToList();
        var batchSteps = scopedActivities.Where(a => a.OperationName == IpsActivityNames.BatchStep).ToList();
        Assert.Equal(10, batchSteps.Count);
        Assert.All(batchSteps, s => Assert.Equal(batchRun.SpanId, s.ParentSpanId));

        var pollCycles = scopedActivities.Where(a => a.OperationName == IpsActivityNames.ModbusPollCycle).ToList();
        Assert.NotEmpty(pollCycles);
        Assert.All(pollCycles, p => Assert.Equal(batchRun.SpanId, p.ParentSpanId));
    }

    [Fact]
    public async Task StopOnErrorMarksRemainingStepsSkippedWhileContinueReconnectsImmediately()
    {
        var manifestPath = CreateSingleServerManifest(pollPeriodMs: 1000, enableHistory: false, reconnectDelayMs: 60_000, pollRetries: 0);
        var stopBatchPath = WriteFile("stop.jsonc", """
            {
              "schema_version": "1.0",
              "on_error": "stop",
              "steps": [
                { "name": "bad_assert", "op": "assert", "tag": "Temp", "condition": "eq", "expected": 99.0 },
                { "name": "never_runs", "op": "delay", "duration_ms": 10 }
              ]
            }
            """);

        var stopLoad = BatchScriptLoader.LoadFromFile(stopBatchPath, manifestPath);
        Assert.True(stopLoad.IsValid);
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 250;

        await using (var stopRunner = new BatchRunner(stopLoad.Batch!, null, null, server, time, new RecordingDiagnosticsSink()))
        {
            var stopResult = await stopRunner.ExecuteAsync();
            Assert.False(stopResult.Succeeded);
            Assert.Equal(5, stopResult.ExitCode);
            Assert.Equal(BatchStepStatus.Failed, stopResult.Steps[0].Status);
            Assert.Equal(BatchStepStatus.Skipped, stopResult.Steps[1].Status);
        }

        // Under continue, step 1 drops socket and step 2 reconnects immediately WITHOUT sleeping reconnect_delay_ms (60s).
        var continueBatchPath = WriteFile("continue.jsonc", """
            {
              "schema_version": "1.0",
              "on_error": "continue",
              "steps": [
                { "name": "fail_drop", "op": "read", "tag": "Temp" },
                { "name": "reconnect_now", "op": "read", "tag": "Temp" },
                { "name": "assert_fail", "op": "assert", "tag": "Temp", "condition": "eq", "expected": 99.0 }
              ]
            }
            """);
        var continueLoad = BatchScriptLoader.LoadFromFile(continueBatchPath, manifestPath);
        Assert.True(continueLoad.IsValid);

        var dropFirst = true;
        server.ResponseSelector = _ =>
        {
            if (dropFirst)
            {
                dropFirst = false;
                return ScriptedServerResponse.PartialThenEof([]);
            }

            return null;
        };

        await using var continueRunner = new BatchRunner(continueLoad.Batch!, null, null, server, time, new RecordingDiagnosticsSink());
        var continueResult = await continueRunner.ExecuteAsync();

        // First failure's exit code (3 = TransportError) wins even though step 3 failed with exit 5.
        Assert.Equal(3, continueResult.ExitCode);
        Assert.Equal(BatchStepStatus.Failed, continueResult.Steps[0].Status);
        Assert.Equal(BatchStepStatus.Passed, continueResult.Steps[1].Status);
        Assert.Equal(BatchStepStatus.Failed, continueResult.Steps[2].Status);
        Assert.Equal(5, continueResult.Steps[2].ExitCode);
        Assert.True(server.ConnectionCount >= 2);
    }

    [Fact]
    public async Task OnDemandWaitUntilFailsImmediatelyOnNonRetryableModbusException()
    {
        var manifestPath = CreateSingleServerManifest(pollPeriodMs: 1000, enableHistory: false, pollRetries: 1);
        var batchPath = WriteFile("wait_ex.jsonc", """
            {
              "schema_version": "1.0",
              "steps": [
                { "name": "wait_bad_addr", "op": "wait_until", "address": "HR:99", "condition": "eq", "expected": 1, "timeout_ms": 30000 }
              ]
            }
            """);

        var load = BatchScriptLoader.LoadFromFile(batchPath, manifestPath);
        Assert.True(load.IsValid);

        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.ResponseSelector = _ => ScriptedServerResponse.ModbusException((byte)ModbusExceptionCode.IllegalDataAddress);

        await using var runner = new BatchRunner(load.Batch!, null, null, server, time, new RecordingDiagnosticsSink());
        var result = await runner.ExecuteAsync();

        Assert.False(result.Succeeded);
        Assert.Equal(4, result.ExitCode);
        Assert.Equal(BatchStepStatus.Failed, result.Steps[0].Status);
        Assert.Equal("ModbusException", result.Steps[0].ErrorCategory);
    }

    [Fact]
    public async Task SubscriberWaitUntilUsesPollerUpdatesWithZeroExtraReadsAndNoDuplicateSamples()
    {
        var manifestPath = CreateSingleServerManifest(pollPeriodMs: 1000, enableHistory: true);
        var batchPath = WriteFile("sub_wait.jsonc", """
            {
              "schema_version": "1.0",
              "poll_on_start": true,
              "steps": [
                { "name": "wait_temp", "op": "wait_until", "tag": "Temp", "condition": "gte", "expected": 30.0, "timeout_ms": 5000 }
              ]
            }
            """);

        var load = BatchScriptLoader.LoadFromFile(batchPath, manifestPath);
        Assert.True(load.IsValid);

        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 200; // 20.0 C

        var sessionGuid = UuidV7.NewGuid(time);
        var catalog = SessionTagCatalog.BuildFromManifest(sessionGuid, load.Batch!.Manifest);
        var filter = TagHistoryFilter.FromCatalog(sessionGuid, catalog);
        var recordingWriter = new RecordingHistoryWriter();
        var requestCount = 0;
        server.ResponseSelector = _ =>
        {
            var n = Interlocked.Increment(ref requestCount);
            if (n >= 2)
            {
                server.HoldingRegisters[0] = 350; // 35.0 C on second poll cycle
            }

            return null;
        };

        await using var runner = new BatchRunner(
            load.Batch!,
            sessionGuid.ToString("D"),
            sessionGuid,
            server,
            time,
            new RecordingDiagnosticsSink(),
            recordingWriter,
            catalog,
            filter);

        var runTask = runner.ExecuteAsync();
        await WaitUntilAsync(() => runTask.IsCompleted, time, TimeSpan.FromMilliseconds(500));
        var result = await runTask;

        Assert.True(result.Succeeded);
        Assert.Equal(2, requestCount); // Strictly 2 background poll requests, zero extra reads from wait_until.

        var tempTagId = catalog.ByTagName["Temp"].Record.TagId;
        var tempSamples = recordingWriter.Samples.Where(s => s.TagId == tempTagId).ToList();
        var duplicateKeys = tempSamples.GroupBy(s => (s.SessionId, s.TagId, s.Time)).Where(g => g.Count() > 1).ToList();
        Assert.Empty(duplicateKeys);
    }

    [Fact]
    public async Task RawMaskWriteAndVerifyDelayRetriesSucceedAfterTransientMismatch()
    {
        var manifestPath = CreateSingleServerManifest(pollPeriodMs: 1000, enableHistory: false);
        var batchPath = WriteFile("mask_verify.jsonc", """
            {
              "schema_version": "1.0",
              "steps": [
                { "name": "mask_bit", "op": "write", "fc": 22, "addr": 5, "and_mask": "0xFFFE", "or_mask": "0x0001", "verify": true, "verify_delay_ms": 100, "verify_retries": 1 }
              ]
            }
            """);

        var load = BatchScriptLoader.LoadFromFile(batchPath, manifestPath);
        Assert.True(load.IsValid);

        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[5] = 0x0010;

        var readAttempts = 0;
        server.ResponseSelector = req =>
        {
            if (req.FunctionCode == (byte)ModbusFunctionCode.ReadHoldingRegisters)
            {
                readAttempts++;
                if (readAttempts == 1)
                {
                    // First verify read-back returns stale word before device settles.
                    return ScriptedServerResponse.ReadHoldingRegisters(0x0010);
                }
            }

            return null;
        };

        await using var runner = new BatchRunner(load.Batch!, null, null, server, time, new RecordingDiagnosticsSink());
        var runTask = runner.ExecuteAsync();
        await WaitUntilAsync(() => runTask.IsCompleted, time, TimeSpan.FromMilliseconds(100));
        var result = await runTask;

        Assert.True(result.Succeeded, result.Steps[0].Error);
        Assert.Equal(2, readAttempts);
        Assert.Equal(true, result.Steps[0].Verified);
        Assert.Equal((ushort)0x0011, server.HoldingRegisters[5]);
    }

    private string CreateSingleServerManifest(int pollPeriodMs, bool enableHistory, int reconnectDelayMs = 5000, int pollRetries = 1)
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
              "session_name": "RunnerTest",
              "target_servers": [
                {
                  "enabled": true,
                  "name": "PLC1",
                  "protocol": "ModbusTCP",
                  "server_ip": "127.0.0.1",
                  "server_protocol_address_id": 1,
                  "poll_period_ms": {{pollPeriodMs}},
                  "poll_timeout_ms": 500,
                  "poll_retries": {{pollRetries}},
                  "reconnect_delay_ms": {{reconnectDelayMs}},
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

    private static async Task WaitUntilAsync(Func<bool> predicate, FakeTimeProvider time, TimeSpan advanceStep)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!predicate())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Timed out waiting for async batch condition.");
            }

            await Task.Delay(10);
            time.Advance(advanceStep);
        }
    }

    private sealed class RecordingHistoryWriter : ITagHistoryWriter
    {
        private readonly List<TagSampleRecord> _samples = [];
        private readonly List<WriteAuditRecord> _writes = [];
        private readonly object _sync = new();

        public IReadOnlyList<TagSampleRecord> Samples { get { lock (_sync) { return [.. _samples]; } } }
        public IReadOnlyList<WriteAuditRecord> Writes { get { lock (_sync) { return [.. _writes]; } } }

        public DbWriterState State => DbWriterState.Healthy;
        public long SamplesWritten => Samples.Count;
        public long WritesAudited => Writes.Count;
        public long BufferedSampleCount => 0;
        public long BufferedWriteCount => 0;
        public long SpoolBytes => 0;
        public DbShutdownSummary? LastShutdownSummary => null;

        public event Action<Exception>? FatalFailure
        {
            add { }
            remove { }
        }

        public Task StartAsync(SessionRecord session, IReadOnlyList<SessionTagRecord> tags, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public bool TryEnqueueSample(TagSampleRecord sample)
        {
            lock (_sync) { _samples.Add(sample); }
            return true;
        }

        public bool TryEnqueueWriteAudit(WriteAuditRecord writeAudit)
        {
            lock (_sync) { _writes.Add(writeAudit); }
            return true;
        }

        public Task CompleteAsync(string finalStatus, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
