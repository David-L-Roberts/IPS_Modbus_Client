using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Ips.Modbus.Client.Cli;
using Ips.Modbus.Client.IntegrationTests.Infrastructure;
using Ips.Modbus.Protocol;
using Xunit;

namespace Ips.Modbus.Client.IntegrationTests;

/// <summary>
/// Suite 3: Live loopback TCP end-to-end tests using an in-process <see cref="TcpListener"/>
/// on <c>127.0.0.1:0</c> with zero external Modbus simulator binaries (spec §11.2).
/// </summary>
public sealed class LoopbackTcpEndToEndTests
{
    [IntegrationFact(Suite = "Loopback")]
    public async Task PinnedClientPortSupportsReuseAddressAndRstOnFaultImmediateReconnect()
    {
        await using var server = new LoopbackModbusTcpServer();
        server.SetHoldingRegister(0, 0x1234);

        var pinnedPort = GetAvailableLoopbackPort();
        var connector = new TcpSocketStreamConnector();
        var tcpOptions = new TcpConnectionOptions(
            Host: "127.0.0.1",
            Port: server.Port,
            ClientIp: IPAddress.Loopback,
            ClientPort: pinnedPort,
            ConnectTimeout: TimeSpan.FromSeconds(3));

        // 1. Force a timeout on the first transaction so TcpSocketConnection.Fault() sends TCP RST.
        // Block the custom handler on stream.ReadAsync so the server observes ConnectionReset immediately.
        var hangEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.CustomHandler = async (_, stream, ct) =>
        {
            hangEntered.TrySetResult();
            var buffer = new byte[1];
            await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            return true;
        };

        await using (var firstTransport = new ModbusTcpTransport(connector, tcpOptions, TimeProvider.System))
        {
            var firstClient = new ModbusClient(firstTransport);
            var timeoutOutcome = await firstClient.ReadHoldingRegistersAsync(1, 0, 1, TimeSpan.FromMilliseconds(150));
            Assert.True(hangEntered.Task.IsCompleted);
            Assert.Equal(ModbusOutcomeKind.Timeout, timeoutOutcome.Kind);
        }

        await WaitUntilAsync(() => server.RstObservedCount >= 1, TimeSpan.FromSeconds(2));
        Assert.True(server.RstObservedCount >= 1);
        Assert.NotEmpty(server.ObservedClientEndPoints);
        Assert.Equal(pinnedPort, server.ObservedClientEndPoints[0].Port);

        // 2. Immediately reconnect from the exact same pinned client_port (no TIME_WAIT lockout).
        server.CustomHandler = null;
        await using var secondTransport = new ModbusTcpTransport(connector, tcpOptions, TimeProvider.System);
        var secondClient = new ModbusClient(secondTransport);
        var successOutcome = await secondClient.ReadHoldingRegistersAsync(1, 0, 1, TimeSpan.FromSeconds(2));

        Assert.Equal(ModbusOutcomeKind.Success, successOutcome.Kind);
        Assert.Equal(new ushort[] { 0x1234 }, successOutcome.Value);
        Assert.True(server.ObservedClientEndPoints.Count >= 2);
        Assert.Equal(pinnedPort, server.ObservedClientEndPoints[1].Port);
    }

    [IntegrationFact(Suite = "Loopback")]
    public async Task RunEndToEndOverLoopbackTcpPollsStreamsNdjsonAndWritesOutCsv()
    {
        await using var server = new LoopbackModbusTcpServer();
        server.SetHoldingRegister(0, 255); // scaled by 0.1 => 25.5
        server.SetCoil(0, true);

        using var temp = new TempDirectory();
        var csvPath = Path.Combine(temp.Path, "tags.csv");
        var manifestPath = Path.Combine(temp.Path, "manifest.jsonc");
        var outCsvPath = Path.Combine(temp.Path, "samples.csv");

        File.WriteAllText(
            csvPath,
            """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,TempC,RO,UINT16,ABCD,0.1,0,C,1,EveryPoll,NA,NA,NA,Temperature
            ModbusTCP,COIL:0,PumpOn,RO,BOOL,ABCD,1,0,NA,1,EveryPoll,NA,NA,NA,Pump state
            """);

        File.WriteAllText(
            manifestPath,
            $$"""
            {
              // Zero-DB loopback run test
              "schema_version": "1.0",
              "session_name": "Loopback_Run_Test",
              "defaults": {
                "enable_tag_history": false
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
                  "tag_prefix": "Loop_",
                  "tag_mapping_csv": "tags.csv"
                }
              ]
            }
            """);

        using var cts = new CancellationTokenSource();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runtime = IntegrationTestHelpers.CreateCliRuntime();

        var runTask = CliApplication.RunAsync(
            ["run", "--manifest", manifestPath, "--format", "ndjson", "--out", outCsvPath],
            stdout,
            stderr,
            runtime,
            cts.Token);

        await WaitUntilAsync(() => server.RequestCount >= 4, TimeSpan.FromSeconds(5));
        await cts.CancelAsync();

        var exitCode = await runTask.ConfigureAwait(false);
        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.True(server.AcceptedConnectionCount >= 1);

        var lines = stdout.ToString()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.True(lines.Length >= 2, $"Expected >= 2 NDJSON lines, got {lines.Length}. stderr:\n{stderr}");

        var sawTemp = false;
        var sawPump = false;
        foreach (var line in lines)
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            Assert.Equal("Good", root.GetProperty("quality").GetString());

            var tag = root.GetProperty("tag").GetString();
            if (tag == "Loop_TempC")
            {
                Assert.Equal(25.5, root.GetProperty("value").GetDouble(), precision: 6);
                sawTemp = true;
            }
            else if (tag == "Loop_PumpOn")
            {
                Assert.True(root.GetProperty("value").GetBoolean());
                sawPump = true;
            }
        }

        Assert.True(sawTemp);
        Assert.True(sawPump);

        Assert.True(File.Exists(outCsvPath));
        var csvLines = File.ReadAllLines(outCsvPath);
        Assert.True(csvLines.Length >= 3);
        Assert.Contains("Loop_TempC", File.ReadAllText(outCsvPath), StringComparison.Ordinal);
    }

    [IntegrationFact(Suite = "Loopback")]
    public async Task BatchEndToEndOverLoopbackTcpExecutesAllCoreStepsWithPollingAndIsolatedOutputs()
    {
        await using var server = new LoopbackModbusTcpServer();
        server.SetHoldingRegister(0, 100); // Setpoint scaled 0.1 => 10.0
        server.SetHoldingRegister(1, 0);   // Ready flag mutated asynchronously

        using var temp = new TempDirectory();
        var csvPath = Path.Combine(temp.Path, "tags.csv");
        var manifestPath = Path.Combine(temp.Path, "manifest.jsonc");
        var batchPath = Path.Combine(temp.Path, "batch.jsonc");
        var outPath = Path.Combine(temp.Path, "batch-report.ndjson");
        var pollOutPath = Path.Combine(temp.Path, "poll-samples.csv");

        File.WriteAllText(
            csvPath,
            """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Setpoint,RW,UINT16,ABCD,0.1,0,%,1,EveryPoll,NA,NA,NA,Setpoint
            ModbusTCP,HR:1,ReadyFlag,RO,UINT16,ABCD,1,0,NA,1,EveryPoll,NA,NA,NA,Ready flag
            """);

        File.WriteAllText(
            manifestPath,
            $$"""
            {
              "schema_version": "1.0",
              "session_name": "Loopback_Batch_Test",
              "defaults": {
                "enable_tag_history": false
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
              "name": "Loopback Commissioning Batch",
              "manifest": "manifest.jsonc",
              "on_error": "stop",
              "verify_writes": true,
              "steps": [
                { "name": "start_bg", "op": "start_polling" },
                { "name": "initial_read", "op": "read", "tag": "Setpoint" },
                { "name": "write_sp", "op": "write", "tag": "Setpoint", "value": 42.5, "verify": true },
                { "name": "assert_sp", "op": "assert", "tag": "Setpoint", "condition": "eq", "expected": 42.5 },
                { "name": "wait_ready", "op": "wait_until", "tag": "ReadyFlag", "condition": "eq", "expected": 1, "timeout_ms": 3000, "interval_ms": 50 },
                { "name": "brief_delay", "op": "delay", "duration_ms": 60 },
                { "name": "stop_bg", "op": "stop_polling" }
              ]
            }
            """);

        // Flip ReadyFlag asynchronously after a short delay so wait_until observes a live change over TCP.
        var mutatorTask = Task.Run(async () =>
        {
            await Task.Delay(150).ConfigureAwait(false);
            server.SetHoldingRegister(1, 1);
        });

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exitCode = await CliApplication.RunAsync(
            [
                "batch", batchPath,
                "--yes", "--no-db",
                "--format", "json",
                "--out", outPath,
                "--poll-out", pollOutPath,
            ],
            stdout,
            stderr,
            IntegrationTestHelpers.CreateCliRuntime());

        await mutatorTask.ConfigureAwait(false);

        Assert.True(exitCode == ExitCodes.Success, $"Expected exit 0, got {exitCode}. stderr:\n{stderr}");
        Assert.Equal((ushort)425, server.GetHoldingRegister(0));

        using var doc = JsonDocument.Parse(stdout.ToString());
        var root = doc.RootElement;
        Assert.True(root.GetProperty("succeeded").GetBoolean());
        var counts = root.GetProperty("counts");
        Assert.Equal(7, counts.GetProperty("total").GetInt32());
        Assert.Equal(7, counts.GetProperty("passed").GetInt32());
        Assert.Equal(0, counts.GetProperty("failed").GetInt32());

        Assert.True(File.Exists(outPath));
        Assert.True(File.Exists(pollOutPath));
        Assert.Contains("Setpoint", File.ReadAllText(pollOutPath), StringComparison.Ordinal);
    }

    [IntegrationTheory(Suite = "Loopback")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task BenchEndToEndOverLoopbackTcpMeasuresAllReadFunctionCodes(int functionCode)
    {
        await using var server = new LoopbackModbusTcpServer();
        for (ushort i = 0; i < 10; i++)
        {
            server.SetHoldingRegister(i, (ushort)(i + 1));
            server.SetInputRegister(i, (ushort)(i + 100));
            server.SetCoil(i, i % 2 == 0);
            server.SetDiscreteInput(i, i % 2 == 1);
        }

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exitCode = await CliApplication.RunAsync(
            [
                "bench",
                "--host", "127.0.0.1",
                "--port", server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--unit-id", "1",
                "--fc", functionCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--addr", "0",
                "--block-size", "10",
                "--concurrency", "2",
                "--warmup", "4",
                "--count", "20",
                "--format", "json",
            ],
            stdout,
            stderr,
            IntegrationTestHelpers.CreateCliRuntime());

        Assert.True(exitCode == ExitCodes.Success, $"Expected exit 0, got {exitCode}. stderr:\n{stderr}");

        using var doc = JsonDocument.Parse(stdout.ToString());
        var root = doc.RootElement;
        Assert.Equal(20, root.GetProperty("attempted").GetInt64());
        Assert.Equal(20, root.GetProperty("succeeded").GetInt64());
        Assert.Equal(0, root.GetProperty("failed").GetInt64());
        Assert.True(root.GetProperty("tps").GetDouble() > 0);

        var latency = root.GetProperty("latency_ms");
        var minMs = latency.GetProperty("min").GetDouble();
        var p50Ms = latency.GetProperty("p50").GetDouble();
        var p95Ms = latency.GetProperty("p95").GetDouble();
        var p99Ms = latency.GetProperty("p99").GetDouble();
        var maxMs = latency.GetProperty("max").GetDouble();

        Assert.True(minMs >= 0);
        Assert.True(minMs <= p50Ms);
        Assert.True(p50Ms <= p95Ms);
        Assert.True(p95Ms <= p99Ms);
        Assert.True(p99Ms <= maxMs);
    }

    private static int GetAvailableLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!predicate())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException($"Condition was not met within {timeout}.");
            }

            await Task.Delay(20).ConfigureAwait(false);
        }
    }
}
