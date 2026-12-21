using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using Ips.Modbus.Client.Cli;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Protocol;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Cli.Tests;

public sealed class BenchCommandTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 21, 14, 0, 0, TimeSpan.Zero);
    private readonly string _tempDir;

    public BenchCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ips-bench-tests-{Guid.NewGuid():N}");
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
    public async Task BenchDefaultsUseFc03Addr0BlockSize10Concurrency1Reconnect100msAndWarmup0()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        var (exitCode, stdout, stderr) = await InvokeAsync(
            ["bench", "--host", "10.0.1.20", "--count", "3", "--format", "json"],
            server,
            time);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(string.Empty, stderr);
        Assert.Equal(3, server.RecordedRequests.Count);
        Assert.All(server.RecordedRequests, req => Assert.Equal((byte)ModbusFunctionCode.ReadHoldingRegisters, req.FunctionCode));

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.Equal("2026-12-21T14:00:00.000Z", root.GetProperty("timestamp").GetString());
        Assert.Equal("10.0.1.20:502", root.GetProperty("target").GetString());
        Assert.Equal(1, root.GetProperty("unit_id").GetInt32());

        var workload = root.GetProperty("workload");
        Assert.Equal("0x03", workload.GetProperty("function_code").GetString());
        Assert.Equal("HR:0", workload.GetProperty("address").GetString());
        Assert.Equal(10, workload.GetProperty("block_size").GetInt32());
        Assert.Equal(1, workload.GetProperty("concurrency").GetInt32());
        Assert.Equal("count", workload.GetProperty("mode").GetString());
        Assert.Equal(3, workload.GetProperty("count").GetInt64());
        Assert.Equal(JsonValueKind.Null, workload.GetProperty("duration").ValueKind);
        Assert.Equal("0", workload.GetProperty("warmup").GetString());
        Assert.Equal(2000, workload.GetProperty("timeout_ms").GetInt32());
        Assert.Equal(100, workload.GetProperty("reconnect_delay_ms").GetInt32());

        Assert.Equal(3, root.GetProperty("attempted").GetInt64());
        Assert.Equal(3, root.GetProperty("succeeded").GetInt64());
        Assert.Equal(0, root.GetProperty("failed").GetInt64());
        Assert.Equal("exact", root.GetProperty("latency_mode").GetString());

        var latency = root.GetProperty("latency_ms");
        Assert.True(latency.TryGetProperty("min", out _));
        Assert.True(latency.TryGetProperty("avg", out _));
        Assert.True(latency.TryGetProperty("p50", out _));
        Assert.True(latency.TryGetProperty("p95", out _));
        Assert.True(latency.TryGetProperty("p99", out _));
        Assert.True(latency.TryGetProperty("max", out _));

        Assert.Equal(0, root.GetProperty("timeouts").GetProperty("count").GetInt64());
        Assert.Equal(0.0, root.GetProperty("timeouts").GetProperty("rate").GetDouble());
        Assert.Equal(0, root.GetProperty("modbus_exceptions").GetProperty("count").GetInt64());
        Assert.Equal(0.0, root.GetProperty("modbus_exceptions").GetProperty("rate").GetDouble());
        Assert.Empty(root.GetProperty("modbus_exceptions").GetProperty("by_code").EnumerateObject());
        Assert.Equal(0, root.GetProperty("transport_errors").GetInt64());
        Assert.Equal(0, root.GetProperty("protocol_errors").GetInt64());
        Assert.Equal(0, root.GetProperty("tcp_reconnects").GetInt64());
    }

    [Theory]
    [InlineData(1, "COIL:0", 2000)]
    [InlineData(2, "DI:0", 2000)]
    [InlineData(3, "HR:0", 125)]
    [InlineData(4, "IR:0", 125)]
    public async Task BenchSupportsAllFourReadFunctionCodesAtMaxBlockSize(int fc, string expectedAddress, int blockSize)
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        var (exitCode, stdout, stderr) = await InvokeAsync(
            ["bench", "--host", "10.0.1.20", "--fc", fc.ToString(CultureInfo.InvariantCulture), "--block-size", blockSize.ToString(CultureInfo.InvariantCulture), "--count", "1", "--format", "json"],
            server,
            time);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(string.Empty, stderr);

        using var doc = JsonDocument.Parse(stdout);
        var workload = doc.RootElement.GetProperty("workload");
        Assert.Equal($"0x{fc:X2}", workload.GetProperty("function_code").GetString());
        Assert.Equal(expectedAddress, workload.GetProperty("address").GetString());
        Assert.Equal(blockSize, workload.GetProperty("block_size").GetInt32());
    }

    [Theory]
    [InlineData("5")]
    [InlineData("6")]
    [InlineData("15")]
    [InlineData("16")]
    [InlineData("22")]
    public async Task BenchRejectsWriteFunctionCodesWithExit2AndZeroWireTraffic(string fc)
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        var (exitCode, stdout, stderr) = await InvokeAsync(
            ["bench", "--host", "10.0.1.20", "--fc", fc, "--count", "1"],
            server,
            time);

        Assert.Equal(ExitCodes.ValidationError, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.NotEmpty(stderr);
        Assert.Empty(server.RecordedRequests);
    }

    [Theory]
    [InlineData("--fc", "3", "--block-size", "0")]
    [InlineData("--fc", "3", "--block-size", "126")]
    [InlineData("--fc", "1", "--block-size", "2001")]
    [InlineData("--fc", "3", "--addr", "65530", "--block-size", "7")]
    [InlineData("--duration", "5s", "--count", "10")]
    [InlineData("--concurrency", "2", "--client-port", "50000")]
    [InlineData("--duration", "0s")]
    [InlineData("--duration", "10")]
    [InlineData("--warmup", "-5")]
    [InlineData("--concurrency", "0")]
    [InlineData("--reconnect-delay-ms", "-1")]
    public async Task BenchRejectsInvalidArgumentsWithExit2(params string[] extraArgs)
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        string[] args = ["bench", "--host", "10.0.1.20", .. extraArgs];
        var (exitCode, stdout, stderr) = await InvokeAsync(args, server, time);

        Assert.Equal(ExitCodes.ValidationError, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.NotEmpty(stderr);
        Assert.Empty(server.RecordedRequests);
    }

    [Fact]
    public async Task BenchEmitsNdjsonCsvAndPlainAsciiTableFormats()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.EnqueueResponse(ScriptedServerResponse.ModbusException((byte)ModbusExceptionCode.IllegalDataAddress));

        var (ndjsonExit, ndjsonOut, _) = await InvokeAsync(
            ["bench", "--host", "10.0.1.20", "--count", "2", "--format", "ndjson"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, ndjsonExit);
        var ndjsonLines = ndjsonOut.Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(ndjsonLines);
        using (var doc = JsonDocument.Parse(ndjsonLines[0]))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("modbus_exceptions").GetProperty("by_code").GetProperty("0x02").GetInt64());
        }

        var (csvExit, csvOut, _) = await InvokeAsync(
            ["bench", "--host", "10.0.1.20", "--count", "2", "--format", "csv"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, csvExit);
        var csvLines = csvOut.Trim().Split('\n', StringSplitOptions.TrimEntries);
        Assert.Equal(2, csvLines.Length);
        Assert.StartsWith("timestamp,target,unit_id,function_code,address,block_size,concurrency,", csvLines[0], StringComparison.Ordinal);

        var (tableExit, tableOut, _) = await InvokeAsync(
            ["bench", "--host", "10.0.1.20", "--count", "2", "--format", "table", "--no-color"],
            server,
            time,
            isOutputRedirected: true);
        Assert.Equal(ExitCodes.Success, tableExit);
        Assert.DoesNotContain("\u001b[", tableOut, StringComparison.Ordinal);
        Assert.Contains("10.0.1.20:502", tableOut, StringComparison.Ordinal);
        Assert.Contains("TPS", tableOut, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BenchOutWritesOnlyFinalSummaryAndSupportsAppendOverwriteAndFormatInference()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        var ndjsonPath = Path.Combine(_tempDir, "bench-summary.ndjson");
        var jsonlPath = Path.Combine(_tempDir, "bench-summary.jsonl");
        var csvPath = Path.Combine(_tempDir, "bench-summary.csv");

        long sizeDuringRun = -1;
        server.OnRequestReceived = _ =>
        {
            if (File.Exists(ndjsonPath))
            {
                sizeDuringRun = new FileInfo(ndjsonPath).Length;
            }
        };

        // 1. Table on stdout, NDJSON summary on --out; verify file stays 0 bytes during run.
        var (exit1, stdout1, stderr1) = await InvokeAsync(
            ["bench", "--host", "10.0.1.20", "--count", "3", "--format", "table", "--out", ndjsonPath],
            server,
            time);
        Assert.Equal(ExitCodes.Success, exit1);
        Assert.Equal(string.Empty, stderr1);
        Assert.Contains("10.0.1.20:502", stdout1, StringComparison.Ordinal);
        Assert.Equal(0, sizeDuringRun);
        var ndjsonLines = await File.ReadAllLinesAsync(ndjsonPath);
        Assert.Single(ndjsonLines);
        using (var doc = JsonDocument.Parse(ndjsonLines[0]))
        {
            Assert.Equal(3, doc.RootElement.GetProperty("succeeded").GetInt64());
        }

        // 2. .jsonl extension infers NDJSON.
        server.OnRequestReceived = null;
        var (exitJsonl, _, _) = await InvokeAsync(
            ["bench", "--host", "10.0.1.20", "--count", "2", "--out", jsonlPath],
            server,
            time);
        Assert.Equal(ExitCodes.Success, exitJsonl);
        Assert.Single(await File.ReadAllLinesAsync(jsonlPath));

        // 3. .csv creates header + 1 row, second run appends without duplicate header, --out-overwrite resets.
        var (exitCsv1, _, _) = await InvokeAsync(
            ["bench", "--host", "10.0.1.20", "--count", "2", "--out", csvPath],
            server,
            time);
        Assert.Equal(ExitCodes.Success, exitCsv1);
        Assert.Equal(2, (await File.ReadAllLinesAsync(csvPath)).Length);

        var (exitCsv2, _, _) = await InvokeAsync(
            ["bench", "--host", "10.0.1.20", "--count", "2", "--out", csvPath],
            server,
            time);
        Assert.Equal(ExitCodes.Success, exitCsv2);
        Assert.Equal(3, (await File.ReadAllLinesAsync(csvPath)).Length);

        var (exitCsv3, _, _) = await InvokeAsync(
            ["bench", "--host", "10.0.1.20", "--count", "2", "--out", csvPath, "--out-overwrite"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, exitCsv3);
        Assert.Equal(2, (await File.ReadAllLinesAsync(csvPath)).Length);

        // 4. Explicit --out-format overrides unrecognized extension.
        var customPath = Path.Combine(_tempDir, "summary.data");
        var (exitOverride, _, _) = await InvokeAsync(
            ["bench", "--host", "10.0.1.20", "--count", "1", "--out", customPath, "--out-format", "ndjson"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, exitOverride);
        Assert.Single(await File.ReadAllLinesAsync(customPath));
    }

    [Fact]
    public async Task BenchOutRejectsUnrecognizedExtensionAndUnwritablePathWithExit2()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        var unknownExtPath = Path.Combine(_tempDir, "summary.txt");
        var (exit1, _, err1) = await InvokeAsync(
            ["bench", "--host", "10.0.1.20", "--count", "1", "--out", unknownExtPath],
            server,
            time);
        Assert.Equal(ExitCodes.ValidationError, exit1);
        Assert.Contains("--out-format", err1, StringComparison.Ordinal);
        Assert.Empty(server.RecordedRequests);

        var (exit2, _, err2) = await InvokeAsync(
            ["bench", "--host", "10.0.1.20", "--count", "1", "--out", _tempDir, "--out-format", "csv"],
            server,
            time);
        Assert.Equal(ExitCodes.ValidationError, exit2);
        Assert.NotEmpty(err2);
        Assert.Empty(server.RecordedRequests);
    }

    [Fact]
    public async Task BenchExitCodesDistinguishZeroSuccessTransportVsAllModbusExceptionsAndPartialSuccess()
    {
        var time = new FakeTimeProvider(FixedNow);

        // Partial success (1 OK + 1 exception) -> exit 0
        await using (var partialServer = new InMemoryModbusTcpServer(time))
        {
            partialServer.EnqueueResponse(ScriptedServerResponse.ModbusException((byte)ModbusExceptionCode.IllegalDataAddress));
            var (exit, stdout, _) = await InvokeAsync(
                ["bench", "--host", "10.0.1.20", "--count", "2", "--format", "json"],
                partialServer,
                time);
            Assert.Equal(ExitCodes.Success, exit);
            using var doc = JsonDocument.Parse(stdout);
            Assert.Equal(1, doc.RootElement.GetProperty("succeeded").GetInt64());
            Assert.Equal(1, doc.RootElement.GetProperty("modbus_exceptions").GetProperty("count").GetInt64());
        }

        // All connect/transport failures -> exit 3
        await using (var downServer = new InMemoryModbusTcpServer(time))
        {
            downServer.EnqueueConnectFailure(new SocketException((int)SocketError.ConnectionRefused));
            var (exit, stdout, _) = await InvokeAsync(
                ["bench", "--host", "10.0.1.20", "--count", "1", "--format", "json"],
                downServer,
                time);
            Assert.Equal(ExitCodes.TransportError, exit);
            using var doc = JsonDocument.Parse(stdout);
            Assert.Equal(0, doc.RootElement.GetProperty("succeeded").GetInt64());
            Assert.Equal(1, doc.RootElement.GetProperty("transport_errors").GetInt64());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("latency_ms").ValueKind);
        }

        // All Modbus exceptions -> exit 4
        await using (var excServer = new InMemoryModbusTcpServer(time))
        {
            excServer.EnqueueResponse(ScriptedServerResponse.ModbusException((byte)ModbusExceptionCode.IllegalDataAddress));
            excServer.EnqueueResponse(ScriptedServerResponse.ModbusException((byte)ModbusExceptionCode.ServerDeviceBusy));
            var (exit, stdout, _) = await InvokeAsync(
                ["bench", "--host", "10.0.1.20", "--count", "2", "--format", "json"],
                excServer,
                time);
            Assert.Equal(ExitCodes.ProtocolError, exit);
            using var doc = JsonDocument.Parse(stdout);
            Assert.Equal(0, doc.RootElement.GetProperty("succeeded").GetInt64());
            Assert.Equal(2, doc.RootElement.GetProperty("modbus_exceptions").GetProperty("count").GetInt64());
            Assert.Equal(1, doc.RootElement.GetProperty("modbus_exceptions").GetProperty("by_code").GetProperty("0x02").GetInt64());
            Assert.Equal(1, doc.RootElement.GetProperty("modbus_exceptions").GetProperty("by_code").GetProperty("0x06").GetInt64());
        }
    }

    [Fact]
    public async Task BenchReturns130WhenCancelled()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.EnqueueResponse(ScriptedServerResponse.Hang());

        using var cts = new CancellationTokenSource();
        var runTask = InvokeAsync(
            ["bench", "--host", "10.0.1.20", "--duration", "30s", "--timeout-ms", "30000"],
            server,
            time,
            cancellationToken: cts.Token);

        var deadline = Environment.TickCount64 + 5000;
        while (server.RecordedRequests.Count == 0 && Environment.TickCount64 < deadline)
        {
            await Task.Delay(5);
        }

        await cts.CancelAsync();
        var (exitCode, _, _) = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ExitCodes.Interrupted, exitCode);
    }

    [Fact]
    public async Task BenchOutOverwriteDoesNotTruncateExistingFileWhenCancelled()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.EnqueueResponse(ScriptedServerResponse.Hang());

        var existingPath = Path.Combine(_tempDir, "keep.ndjson");
        await File.WriteAllTextAsync(existingPath, "{\"previous\":true}\n");

        using var cts = new CancellationTokenSource();
        var runTask = InvokeAsync(
            ["bench", "--host", "10.0.1.20", "--duration", "30s", "--timeout-ms", "30000", "--out", existingPath, "--out-overwrite"],
            server,
            time,
            cancellationToken: cts.Token);

        var deadline = Environment.TickCount64 + 5000;
        while (server.RecordedRequests.Count == 0 && Environment.TickCount64 < deadline)
        {
            await Task.Delay(5);
        }

        await cts.CancelAsync();
        var (exitCode, _, _) = await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ExitCodes.Interrupted, exitCode);
        Assert.Equal("{\"previous\":true}\n", await File.ReadAllTextAsync(existingPath));
    }

    [Fact]
    public async Task BenchHexDumpWritesToStderrAndRecordsReconnectMetric()
    {
        using var metricCollector = new TestMetricCollector(IpsTelemetry.InstrumentationScopeName);
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.EnqueueResponse(ScriptedServerResponse.PartialThenEof([]));

        var (exitCode, stdout, stderr) = await InvokeAsync(
            ["bench", "--host", "10.0.1.20", "--count", "2", "--reconnect-delay-ms", "0", "--format", "json", "--hex-dump"],
            server,
            time);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Contains("TX target=10.0.1.20:502", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("TX target=", stdout, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(stdout);
        Assert.Equal(1, doc.RootElement.GetProperty("tcp_reconnects").GetInt64());

        Assert.Contains(
            metricCollector.Measurements,
            m => m.InstrumentName == IpsMetricNames.ModbusReconnects && m.Value == 1.0);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> InvokeAsync(
        string[] args,
        ITcpStreamConnector connector,
        TimeProvider timeProvider,
        bool isOutputRedirected = true,
        CancellationToken cancellationToken = default)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(connector, timeProvider, isOutputRedirected, NoColorEnv: null);
        var exitCode = await CliApplication.RunAsync(args, stdout, stderr, runtime, cancellationToken);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }
}
