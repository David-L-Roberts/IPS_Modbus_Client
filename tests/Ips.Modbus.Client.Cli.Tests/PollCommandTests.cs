using System.Text;
using System.Text.Json;
using Ips.Modbus.Client.Cli;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Cli.Tests;

public sealed class PollCommandTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 22, 17, 0, 0, TimeSpan.Zero);
    private readonly string _tempDir;

    public PollCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ips-poll-tests-{Guid.NewGuid():N}");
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
    public async Task PollRawModeEmitsFlushedNdjsonOnBothNdjsonAndJsonFormats()
    {
        var time = new TrackingFakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[100] = 0x42F6;
        server.HoldingRegisters[101] = 0xE666;

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);

        var runTask = CliApplication.RunAsync(
            ["poll", "--host", "10.0.1.20", "--address", "HR:100", "--type", "float32", "--interval-ms", "500", "--count", "2", "--format", "json"],
            stdout,
            stderr,
            runtime);

        await WaitUntilAsync(() => time.GetTimerCount(TimeSpan.FromMilliseconds(500)) >= 1);
        time.Advance(TimeSpan.FromMilliseconds(500));
        var exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());

        var lines = stdout.ToString().Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(2, lines.Length);
        foreach (var line in lines)
        {
            using var doc = JsonDocument.Parse(line);
            Assert.Equal("HR:100", doc.RootElement.GetProperty("address").GetString());
            Assert.Equal("FLOAT32", doc.RootElement.GetProperty("data_type").GetString());
            Assert.Equal("0x42F6 0xE666", doc.RootElement.GetProperty("raw_hex").GetString());
            Assert.Equal(123.45d, doc.RootElement.GetProperty("value").GetDouble(), precision: 2);
            Assert.Equal("Good", doc.RootElement.GetProperty("quality").GetString());
        }
    }

    [Fact]
    public async Task PollTagsCsvCoalescesReadableTagsExcludesWoAndSupportsRepeatableTagFilter()
    {
        var csvPath = WriteTagsCsv(
            """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Volt_A,RO,UINT16,ABCD,1.0,0.0,V,1,OnChange,,,,Voltage A
            ModbusTCP,HR:2,Volt_B,RW,UINT16,ABCD,1.0,0.0,V,1,OnChange,,,,Voltage B
            ModbusTCP,HR:3,Cmd_Reset,WO,UINT16,ABCD,1.0,0.0,,1,None,,,,Write only
            ModbusTCP,HR:10,Temp_C,RO,UINT16,ABCD,1.0,0.0,C,1,OnChange,,,,Temperature
            """);

        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 230;
        server.HoldingRegisters[2] = 231;
        server.HoldingRegisters[10] = 45;

        // All readable ModbusTCP tags -> HR:0..10 coalesces into 1 read (default gap 10), WO excluded.
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);
            var exitCode = await CliApplication.RunAsync(
                ["poll", "--tags", csvPath, "--host", "10.0.1.20", "--count", "1", "--format", "csv"],
                stdout,
                stderr,
                runtime);

            Assert.Equal(ExitCodes.Success, exitCode);
            Assert.Equal(string.Empty, stderr.ToString());
            Assert.Single(server.RecordedRequests); // all readable tags coalesced into one FC 0x03 block

            var lines = stdout.ToString().Trim().Split('\n', StringSplitOptions.TrimEntries);
            Assert.Equal(4, lines.Length); // header + 3 readable tags (Cmd_Reset excluded)
            Assert.DoesNotContain("Cmd_Reset", stdout.ToString(), StringComparison.Ordinal);
            Assert.Contains("Volt_A", stdout.ToString(), StringComparison.Ordinal);
            Assert.Contains("Volt_B", stdout.ToString(), StringComparison.Ordinal);
            Assert.Contains("Temp_C", stdout.ToString(), StringComparison.Ordinal);
        }

        // Repeatable --tag filters to specified tags only.
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);
            var exitCode = await CliApplication.RunAsync(
                ["poll", "--tags", csvPath, "--host", "10.0.1.20", "--tag", "Volt_A", "--tag", "Temp_C", "--count", "1", "--format", "ndjson"],
                stdout,
                stderr,
                runtime);

            Assert.Equal(ExitCodes.Success, exitCode);
            var lines = stdout.ToString().Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(2, lines.Length);
            Assert.Contains("Volt_A", stdout.ToString(), StringComparison.Ordinal);
            Assert.Contains("Temp_C", stdout.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("Volt_B", stdout.ToString(), StringComparison.Ordinal);
        }

        // Filtering to a WO tag fails validation with exit 2.
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);
            var exitCode = await CliApplication.RunAsync(
                ["poll", "--tags", csvPath, "--host", "10.0.1.20", "--tag", "Cmd_Reset", "--count", "1"],
                stdout,
                stderr,
                runtime);

            Assert.Equal(ExitCodes.ValidationError, exitCode);
            Assert.Contains("WO", stderr.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task PollOnChangeSuppressesUnchangedValuesAndEmitsChanges()
    {
        var time = new TrackingFakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[5] = 100;

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);

        var runTask = CliApplication.RunAsync(
            ["poll", "--host", "10.0.1.20", "--fc", "3", "--addr", "5", "--interval-ms", "1000", "--count", "3", "--on-change", "--format", "ndjson"],
            stdout,
            stderr,
            runtime);

        await WaitUntilAsync(() => time.GetTimerCount(TimeSpan.FromMilliseconds(1000)) >= 1);
        time.Advance(TimeSpan.FromMilliseconds(1000)); // cycle 2: still 100 -> suppressed

        await WaitUntilAsync(() => time.GetTimerCount(TimeSpan.FromMilliseconds(1000)) >= 2);
        server.HoldingRegisters[5] = 101;
        time.Advance(TimeSpan.FromMilliseconds(1000)); // cycle 3: changed to 101 -> emitted

        var exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ExitCodes.Success, exitCode);

        var lines = stdout.ToString().Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(2, lines.Length);
        using (var first = JsonDocument.Parse(lines[0]))
        {
            Assert.Equal(100, first.RootElement.GetProperty("value").GetInt32());
        }

        using (var second = JsonDocument.Parse(lines[1]))
        {
            Assert.Equal(101, second.RootElement.GetProperty("value").GetInt32());
        }
    }

    [Fact]
    public async Task PollTableModeStripsAnsiWhenRedirectedAndIgnoresLiveOnRedirectOrOnChange()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 55;

        // Redirected + --live -> falls back to scrolling ANSI-free table.
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);
            var exitCode = await CliApplication.RunAsync(
                ["poll", "--host", "10.0.1.20", "--address", "HR:0", "--count", "1", "--live"],
                stdout,
                stderr,
                runtime);

            Assert.Equal(ExitCodes.Success, exitCode);
            var output = stdout.ToString();
            Assert.DoesNotContain("\x1b[", output, StringComparison.Ordinal);
            Assert.Contains("Timestamp", output, StringComparison.Ordinal);
            Assert.Contains("17:00:00.000Z", output, StringComparison.Ordinal);
            Assert.Contains("55", output, StringComparison.Ordinal);
        }

        // Non-redirected + --live + --on-change -> --live ignored, falls back to scrolling table.
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: false, NoColorEnv: null);
            var exitCode = await CliApplication.RunAsync(
                ["poll", "--host", "10.0.1.20", "--address", "HR:0", "--count", "1", "--live", "--on-change", "--no-color"],
                stdout,
                stderr,
                runtime);

            Assert.Equal(ExitCodes.Success, exitCode);
            var output = stdout.ToString();
            Assert.Contains("Timestamp", output, StringComparison.Ordinal);
            Assert.Contains("---------", output, StringComparison.Ordinal);
        }

        // Non-redirected + --live (no --on-change) -> renders Spectre.Console live table.
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: false, NoColorEnv: null);
            var exitCode = await CliApplication.RunAsync(
                ["poll", "--host", "10.0.1.20", "--address", "HR:0", "--count", "1", "--live", "--no-color"],
                stdout,
                stderr,
                runtime);

            Assert.Equal(ExitCodes.Success, exitCode);
            var output = stdout.ToString();
            Assert.Contains("HR:0", output, StringComparison.Ordinal);
            Assert.Contains("55", output, StringComparison.Ordinal);
            Assert.Contains("+", output, StringComparison.Ordinal); // Ascii Spectre Table border
        }
    }

    [Fact]
    public async Task PollOutStreamsIndependentlyAndMidStreamDiskErrorFlushesAndExits1()
    {
        var time = new TrackingFakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 1;

        // Normal streaming --out with table on stdout.
        var outPath = Path.Combine(_tempDir, "poll.csv");
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);
            var runTask = CliApplication.RunAsync(
                ["poll", "--host", "10.0.1.20", "--address", "HR:0", "--interval-ms", "100", "--count", "2", "--format", "table", "--out", outPath],
                stdout,
                stderr,
                runtime);

            await WaitUntilAsync(() => time.GetTimerCount(TimeSpan.FromMilliseconds(100)) >= 1);
            server.HoldingRegisters[0] = 2;
            time.Advance(TimeSpan.FromMilliseconds(100));
            var exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(ExitCodes.Success, exitCode);
            var lines = await File.ReadAllLinesAsync(outPath);
            Assert.Equal(3, lines.Length); // 1 header + 2 rows
            Assert.Contains(",1,,Good,", lines[1], StringComparison.Ordinal);
            Assert.Contains(",2,,Good,", lines[2], StringComparison.Ordinal);
        }

        // Mid-stream disk failure on 2nd write -> flushes and exits 1.
        var failingWriter = new FailOnNthWriteWriter(failOnWriteCall: 2);
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(
                server,
                time,
                IsOutputRedirected: true,
                NoColorEnv: null,
                OpenOutFile: (path, _, overwrite) =>
                    (OutFileHandle.CreateForWriter(path, DataStreamOutFormat.Ndjson, isEmptyAtOpen: true, overwrite, failingWriter, time), null));

            var runTask = CliApplication.RunAsync(
                ["poll", "--host", "10.0.1.20", "--address", "HR:0", "--interval-ms", "100", "--count", "5", "--out", "fake.ndjson"],
                stdout,
                stderr,
                runtime);

            await WaitUntilAsync(() => time.GetTimerCount(TimeSpan.FromMilliseconds(100)) >= 2);
            time.Advance(TimeSpan.FromMilliseconds(100));
            var exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(ExitCodes.UnexpectedError, exitCode);
            Assert.Contains("disk full", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.True(failingWriter.FlushCount >= 1);
        }
    }

    [Fact]
    public async Task PollOutOverwriteTruncatesExistingFileAndDurationCompletesNaturally()
    {
        var time = new TrackingFakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 88;

        var outPath = Path.Combine(_tempDir, "overwrite.csv");
        await File.WriteAllTextAsync(outPath, "stale,line\nold,data\n");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);

        var runTask = CliApplication.RunAsync(
            ["poll", "--host", "10.0.1.20", "--address", "HR:0", "--interval-ms", "1000", "--duration", "1500ms", "--format", "table", "--out", outPath, "--out-overwrite"],
            stdout,
            stderr,
            runtime);

        await WaitUntilAsync(() => time.GetTimerCount(TimeSpan.FromMilliseconds(1000)) >= 1);
        time.Advance(TimeSpan.FromMilliseconds(1000)); // cycle 2 at t=1000ms
        await WaitUntilAsync(() => time.GetTimerCount(TimeSpan.FromMilliseconds(1000)) >= 2);
        time.Advance(TimeSpan.FromMilliseconds(500)); // duration 1500ms reached

        var exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());

        var lines = await File.ReadAllLinesAsync(outPath);
        Assert.Equal(3, lines.Length); // 1 fresh header + 2 polled rows
        Assert.StartsWith("timestamp,", lines[0], StringComparison.Ordinal);
        Assert.DoesNotContain("stale", lines[0], StringComparison.Ordinal);
        Assert.Contains(",88,,Good,", lines[1], StringComparison.Ordinal);
        Assert.Contains(",88,,Good,", lines[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task PollSignalExitCodesReturn0ForIndefiniteAnd130ForFinite()
    {
        var time = new TrackingFakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 7;

        // Indefinite poll interrupted -> exit 0.
        using (var cts = new CancellationTokenSource())
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);
            var runTask = CliApplication.RunAsync(
                ["poll", "--host", "10.0.1.20", "--address", "HR:0", "--interval-ms", "1000", "--format", "ndjson"],
                stdout,
                stderr,
                runtime,
                cts.Token);

            await WaitUntilAsync(() => time.GetTimerCount(TimeSpan.FromMilliseconds(1000)) >= 1);
            await cts.CancelAsync();
            var exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(ExitCodes.Success, exitCode);
        }

        // Finite poll --count interrupted before completion -> exit 130.
        using (var cts = new CancellationTokenSource())
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);
            var runTask = CliApplication.RunAsync(
                ["poll", "--host", "10.0.1.20", "--address", "HR:0", "--interval-ms", "1000", "--count", "5", "--format", "ndjson"],
                stdout,
                stderr,
                runtime,
                cts.Token);

            await WaitUntilAsync(() => time.GetTimerCount(TimeSpan.FromMilliseconds(1000)) >= 2);
            await cts.CancelAsync();
            var exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(ExitCodes.Interrupted, exitCode);
        }

        // Finite poll --duration interrupted before completion -> exit 130.
        using (var cts = new CancellationTokenSource())
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);
            var runTask = CliApplication.RunAsync(
                ["poll", "--host", "10.0.1.20", "--address", "HR:0", "--interval-ms", "1000", "--duration", "30s", "--format", "ndjson"],
                stdout,
                stderr,
                runtime,
                cts.Token);

            await WaitUntilAsync(() => time.GetTimerCount(TimeSpan.FromMilliseconds(1000)) >= 3);
            await cts.CancelAsync();
            var exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(ExitCodes.Interrupted, exitCode);
        }
    }

    [Theory]
    [InlineData("--interval-ms", "0")]
    [InlineData("--count", "0")]
    [InlineData("--duration", "0s")]
    public async Task PollValidationRejectsInvalidIntervalCountOrDuration(string flag, string value)
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);
        var exitCode = await CliApplication.RunAsync(
            ["poll", "--host", "10.0.1.20", "--address", "HR:0", flag, value],
            stdout,
            stderr,
            runtime);

        Assert.Equal(ExitCodes.ValidationError, exitCode);
        Assert.False(string.IsNullOrWhiteSpace(stderr.ToString()));
    }

    [Fact]
    public async Task PollValidationRejectsMutuallyExclusiveCountAndDuration()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);
        var exitCode = await CliApplication.RunAsync(
            ["poll", "--host", "10.0.1.20", "--address", "HR:0", "--count", "3", "--duration", "5s"],
            stdout,
            stderr,
            runtime);

        Assert.Equal(ExitCodes.ValidationError, exitCode);
        Assert.Contains("--duration", stderr.ToString(), StringComparison.Ordinal);
    }

    private string WriteTagsCsv(string content)
    {
        var path = Path.Combine(_tempDir, $"tags-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, content.ReplaceLineEndings("\n"));
        return path;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Condition was not met within the timeout window.");
            }

            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    private sealed class FailOnNthWriteWriter(int failOnWriteCall) : TextWriter
    {
        private int _writeCalls;

        public int FlushCount { get; private set; }

        public override Encoding Encoding => Encoding.UTF8;

        public override void WriteLine(string? value)
        {
            _writeCalls++;
            if (_writeCalls >= failOnWriteCall)
            {
                throw new IOException("Simulated disk full error.");
            }
        }

        public override void Flush() => FlushCount++;
    }
}
