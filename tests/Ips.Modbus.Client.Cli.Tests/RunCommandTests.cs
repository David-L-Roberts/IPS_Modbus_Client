using System.Net.Sockets;
using System.Text.Json;
using Ips.Modbus.Client.Cli;
using Ips.Modbus.Client.Core;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Cli.Tests;

public sealed class RunCommandTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 22, 22, 0, 0, TimeSpan.Zero);
    private readonly string _tempDir;

    public RunCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ips-run-tests-{Guid.NewGuid():N}");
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
    [InlineData("json")]
    [InlineData("ndjson")]
    public async Task RunZeroDbModeWhenEnableTagHistoryFalseEmitsUuidV7SessionIdAndTargetOnNdjson(string format)
    {
        // Even though CSV has HistoryMode=OnChange and a disabled server has enable_tag_history=true,
        // no enabled Target Server has active history, so run works with zero DB config.
        var csvPath = WriteFile("tags.csv", """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Volt_A,RO,UINT16,ABCD,1.0,0.0,V,1,OnChange,,,,Voltage A
            """);

        var manifestPath = WriteFile("manifest.jsonc", $$"""
            {
              // Comment allowed in JSONC manifest
              "schema_version": "1.0",
              "session_name": "ZeroDb_Test",
              "target_servers": [
                {
                  "name": "PLC_A",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.10",
                  "server_port": 502,
                  "server_protocol_address_id": 1,
                  "tag_prefix": "A.",
                  "tag_mapping_csv": "{{EscapeJson(csvPath)}}",
                  "enable_tag_history": false,
                  "poll_period_ms": 1000
                },
                {
                  "name": "PLC_B",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.11",
                  "server_port": 502,
                  "server_protocol_address_id": 2,
                  "tag_prefix": "B.",
                  "tag_mapping_csv": "{{EscapeJson(csvPath)}}",
                  "enable_tag_history": false,
                  "poll_period_ms": 1000
                },
                {
                  "enabled": false,
                  "name": "Disabled_With_History",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.99",
                  "server_port": 502,
                  "server_protocol_address_id": 3,
                  "tag_mapping_csv": "missing.csv",
                  "enable_tag_history": true
                }
              ]
            }
            """);

        var time = new FakeTimeProvider(FixedNow);
        await using var serverA = new InMemoryModbusTcpServer(time);
        await using var serverB = new InMemoryModbusTcpServer(time);
        serverA.HoldingRegisters[0] = 230;
        serverB.HoldingRegisters[0] = 240;

        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.10", 502, serverA);
        router.Register("10.0.1.11", 502, serverB);

        using var rawStdout = new StringWriter();
        using var rawStderr = new StringWriter();
        var stdout = TextWriter.Synchronized(rawStdout);
        var stderr = TextWriter.Synchronized(rawStderr);
        using var cts = new CancellationTokenSource();
        var runtime = new CliRuntimeContext(router, time, IsOutputRedirected: true, NoColorEnv: null);

        var runTask = CliApplication.RunAsync(
            ["run", "--manifest", manifestPath, "--format", format],
            stdout,
            stderr,
            runtime,
            cts.Token);

        var completed = false;
        int exitCode;
        try
        {
            await WaitUntilAsync(() => CountLines(ReadWriter(stdout, rawStdout)) >= 2);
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
        var lines = ReadWriter(stdout, rawStdout).Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(2, lines.Length);

        var sessionIds = new HashSet<string>(StringComparer.Ordinal);
        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var sid = root.GetProperty("session_id").GetString()!;
            Assert.True(Guid.TryParse(sid, out var guid));
            Assert.Equal(FixedNow.ToUnixTimeMilliseconds(), UuidV7.GetTimestamp(guid).ToUnixTimeMilliseconds());
            sessionIds.Add(sid);
            targets.Add(root.GetProperty("target").GetString()!);
            Assert.Equal("Good", root.GetProperty("quality").GetString());
        }

        Assert.Single(sessionIds);
        Assert.Equal(["PLC_A", "PLC_B"], targets.OrderBy(static t => t).ToArray());
    }

    [Fact]
    public async Task RunZeroDbModeWhenAllEnabledTagsHaveHistoryModeNoneSucceeds()
    {
        var csvPath = WriteFile("none_tags.csv", """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Volt_A,RO,UINT16,ABCD,1.0,0.0,V,1,None,,,,Voltage A
            """);

        var manifestPath = WriteFile("none_manifest.jsonc", $$"""
            {
              "schema_version": "1.0",
              "session_name": "HistoryNone_Test",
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
        server.HoldingRegisters[0] = 120;

        using var rawStdout = new StringWriter();
        using var rawStderr = new StringWriter();
        var stdout = TextWriter.Synchronized(rawStdout);
        var stderr = TextWriter.Synchronized(rawStderr);
        using var cts = new CancellationTokenSource();
        var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);

        var runTask = CliApplication.RunAsync(
            ["run", "--manifest", manifestPath, "--format", "csv"],
            stdout,
            stderr,
            runtime,
            cts.Token);

        var completed = false;
        int exitCode;
        try
        {
            await WaitUntilAsync(() => CountLines(ReadWriter(stdout, rawStdout)) >= 2);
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
        var lines = ReadWriter(stdout, rawStdout).Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal("timestamp,session_id,target,unit_id,tag,address,data_type,raw_hex,value,units,quality,quality_detail", lines[0]);
        Assert.Contains(",PLC_A,1,Volt_A,HR:0,UINT16,0x0078,120,V,Good,", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunTableFormatPrependsTimestampAndTargetWithoutAnsiWhenRedirected()
    {
        var csvPath = WriteFile("tbl_tags.csv", """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Volt_A,RO,UINT16,ABCD,1.0,0.0,V,1,None,,,,Voltage A
            """);

        var manifestPath = WriteFile("tbl_manifest.jsonc", $$"""
            {
              "schema_version": "1.0",
              "session_name": "Table_Test",
              "target_servers": [
                {
                  "name": "PLC_A",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.10",
                  "server_protocol_address_id": 1,
                  "tag_mapping_csv": "{{EscapeJson(csvPath)}}",
                  "enable_tag_history": false
                }
              ]
            }
            """);

        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 230;

        using var rawStdout = new StringWriter();
        using var rawStderr = new StringWriter();
        var stdout = TextWriter.Synchronized(rawStdout);
        var stderr = TextWriter.Synchronized(rawStderr);
        using var cts = new CancellationTokenSource();
        var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);

        var runTask = CliApplication.RunAsync(
            ["run", "--manifest", manifestPath, "--format", "table"],
            stdout,
            stderr,
            runtime,
            cts.Token);

        var completed = false;
        int exitCode;
        try
        {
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
        var output = ReadWriter(stdout, rawStdout);
        Assert.DoesNotContain("\x1b[", output, StringComparison.Ordinal);
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.StartsWith("Timestamp", lines[0], StringComparison.Ordinal);
        Assert.Contains("Target", lines[0], StringComparison.Ordinal);
        Assert.Contains("Tag", lines[0], StringComparison.Ordinal);
        Assert.Contains("22:00:00.000Z", lines[2], StringComparison.Ordinal);
        Assert.Contains("PLC_A", lines[2], StringComparison.Ordinal);
        Assert.Contains("Volt_A", lines[2], StringComparison.Ordinal);
        Assert.Contains("230", lines[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunFailsFastWithExit6WhenActiveTagHistoryLacksDbConfig()
    {
        var csvPath = WriteFile("hist_tags.csv", """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Volt_A,RO,UINT16,ABCD,1.0,0.0,V,1,OnChange,,,,Voltage A
            """);

        var manifestPath = WriteFile("hist_manifest.jsonc", $$"""
            {
              "schema_version": "1.0",
              "session_name": "ActiveHistory_Test",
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

        var outPath = Path.Combine(_tempDir, "should-not-exist.ndjson");
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);

        var exitCode = await CliApplication.RunAsync(
            ["run", "--manifest", manifestPath, "--out", outPath],
            stdout,
            stderr,
            runtime);

        Assert.Equal(ExitCodes.DatabaseError, exitCode);
        Assert.Equal(0, server.ConnectionCount);
        Assert.False(File.Exists(outPath));
        Assert.Contains("database", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunWiresManifestFileLoggingDefaultsAndAllowsCliOverrides()
    {
        var csvPath = WriteFile("log_tags.csv", """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Val,RO,UINT16,ABCD,1.0,0.0,,1,None,,,,Value
            """);

        var manifestPath = WriteFile("log_manifest.jsonc", $$"""
            {
              "schema_version": "1.0",
              "session_name": "Log Test/1",
              "file_logging": true,
              "file_logging_max_file_size_mb": 2,
              "file_logging_max_files": 3,
              "target_servers": [
                {
                  "name": "PLC_A",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.10",
                  "server_protocol_address_id": 1,
                  "tag_mapping_csv": "{{EscapeJson(csvPath)}}",
                  "enable_tag_history": false
                }
              ]
            }
            """);

        var baseDir = Path.Combine(_tempDir, "base-enabled");
        Directory.CreateDirectory(baseDir);

        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 1;

        // 1) Manifest enables file logging by default in <baseDir>/logs.
        using (var rawStdout = new StringWriter())
        using (var rawStderr = new StringWriter())
        using (var cts = new CancellationTokenSource())
        {
            var stdout = TextWriter.Synchronized(rawStdout);
            var stderr = TextWriter.Synchronized(rawStderr);
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null, BaseDirectory: baseDir);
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
        }

        var logsDir = Path.Combine(baseDir, "logs");
        Assert.True(Directory.Exists(logsDir));
        var logFiles = Directory.GetFiles(logsDir, "Log_Test_1_20261222T220000Z_*.log");
        Assert.Single(logFiles);
        var logText = await File.ReadAllTextAsync(logFiles[0]);
        Assert.Contains("Session started", logText, StringComparison.Ordinal);

        // 2) --no-file-logging overrides manifest file_logging: true.
        var baseDisabled1 = Path.Combine(_tempDir, "base-disabled-1");
        Directory.CreateDirectory(baseDisabled1);
        using (var rawStdout = new StringWriter())
        using (var rawStderr = new StringWriter())
        using (var cts = new CancellationTokenSource())
        {
            var stdout = TextWriter.Synchronized(rawStdout);
            var stderr = TextWriter.Synchronized(rawStderr);
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null, BaseDirectory: baseDisabled1);
            var runTask = CliApplication.RunAsync(
                ["run", "--manifest", manifestPath, "--no-file-logging", "--format", "ndjson"],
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
        }

        Assert.False(Directory.Exists(Path.Combine(baseDisabled1, "logs")));

        // 3) --file-logging false overrides manifest file_logging: true.
        var baseDisabled2 = Path.Combine(_tempDir, "base-disabled-2");
        Directory.CreateDirectory(baseDisabled2);
        using (var rawStdout = new StringWriter())
        using (var rawStderr = new StringWriter())
        using (var cts = new CancellationTokenSource())
        {
            var stdout = TextWriter.Synchronized(rawStdout);
            var stderr = TextWriter.Synchronized(rawStderr);
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null, BaseDirectory: baseDisabled2);
            var runTask = CliApplication.RunAsync(
                ["run", "--manifest", manifestPath, "--file-logging", "false", "--format", "ndjson"],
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
        }

        Assert.False(Directory.Exists(Path.Combine(baseDisabled2, "logs")));

        // 4) --file-logging true --no-file-logging still fails with exit 2.
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null, BaseDirectory: baseDisabled2);
            var exitCode = await CliApplication.RunAsync(
                ["run", "--manifest", manifestPath, "--file-logging", "true", "--no-file-logging"],
                stdout,
                stderr,
                runtime);
            Assert.Equal(ExitCodes.ValidationError, exitCode);
        }
    }

    [Fact]
    public async Task RunDisablesOutFileOnMidRunDiskErrorWithStderrWarningWhilePollingContinues()
    {
        var csvPath = WriteFile("out_tags.csv", """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Val,RO,UINT16,ABCD,1.0,0.0,,1,None,,,,Value
            """);

        var manifestPath = WriteFile("out_manifest.jsonc", $$"""
            {
              "schema_version": "1.0",
              "session_name": "OutDiskErr_Test",
              "target_servers": [
                {
                  "name": "PLC_A",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.10",
                  "server_protocol_address_id": 1,
                  "poll_period_ms": 500,
                  "poll_timeout_ms": 2000,
                  "tag_mapping_csv": "{{EscapeJson(csvPath)}}",
                  "enable_tag_history": false
                }
              ]
            }
            """);

        var time = new TrackingFakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 7;

        var failingWriter = new AlwaysFailingWriter();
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
            OpenOutFile: (path, _, overwrite) =>
                (OutFileHandle.CreateForWriter(path, DataStreamOutFormat.Ndjson, isEmptyAtOpen: true, overwrite, failingWriter, time), null));

        var runTask = CliApplication.RunAsync(
            ["run", "--manifest", manifestPath, "--format", "ndjson", "--out", "disk.ndjson"],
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
                && time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(500)) >= 1);
            time.Advance(TimeSpan.FromMilliseconds(500));
            await WaitUntilAsync(() =>
                CountLines(ReadWriter(stdout, rawStdout)) >= 2
                && time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(500)) >= 2);
            time.Advance(TimeSpan.FromMilliseconds(500));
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
        Assert.Equal(3, CountLines(ReadWriter(stdout, rawStdout)));
        var warnLines = ReadWriter(stderr, rawStderr).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.Contains("Disabling --out file", StringComparison.Ordinal))
            .ToList();
        Assert.Single(warnLines);
        Assert.Contains("disk full", warnLines[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunHandlesUnreachableStartupTargetAndClosesHealthySocketsGracefully()
    {
        var csvPath = WriteFile("startup_tags.csv", """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Val,RO,UINT16,ABCD,1.0,0.0,,1,None,,,,Value
            """);

        var manifestPath = WriteFile("startup_manifest.jsonc", $$"""
            {
              "schema_version": "1.0",
              "session_name": "Startup_Test",
              "target_servers": [
                {
                  "name": "Healthy",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.10",
                  "server_port": 502,
                  "server_protocol_address_id": 1,
                  "tag_prefix": "H.",
                  "reconnect_delay_ms": 2000,
                  "tag_mapping_csv": "{{EscapeJson(csvPath)}}",
                  "enable_tag_history": false
                },
                {
                  "name": "Down",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.11",
                  "server_port": 502,
                  "server_protocol_address_id": 1,
                  "tag_prefix": "D.",
                  "reconnect_delay_ms": 2000,
                  "tag_mapping_csv": "{{EscapeJson(csvPath)}}",
                  "enable_tag_history": false
                }
              ]
            }
            """);

        var time = new TrackingFakeTimeProvider(FixedNow);
        await using var healthy = new InMemoryModbusTcpServer(time);
        await using var down = new InMemoryModbusTcpServer(time);
        healthy.HoldingRegisters[0] = 11;
        down.HoldingRegisters[0] = 22;
        down.EnqueueConnectFailure(new SocketException((int)SocketError.ConnectionRefused));

        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.10", 502, healthy);
        router.Register("10.0.1.11", 502, down);

        using var rawStdout = new StringWriter();
        using var rawStderr = new StringWriter();
        var stdout = TextWriter.Synchronized(rawStdout);
        var stderr = TextWriter.Synchronized(rawStderr);
        using var cts = new CancellationTokenSource();
        var runtime = new CliRuntimeContext(router, time, IsOutputRedirected: true, NoColorEnv: null);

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
            await WaitUntilAsync(() => CountLines(ReadWriter(stdout, rawStdout)) >= 2);
            var initialOut = ReadWriter(stdout, rawStdout);
            Assert.Contains("\"target\":\"Healthy\"", initialOut, StringComparison.Ordinal);
            Assert.Contains("\"quality\":\"Good\"", initialOut, StringComparison.Ordinal);
            Assert.Contains("\"target\":\"Down\"", initialOut, StringComparison.Ordinal);
            Assert.Contains("\"quality\":\"BadDisconnected\"", initialOut, StringComparison.Ordinal);

            await WaitUntilAsync(() => time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(2000)) >= 1);
            time.Advance(TimeSpan.FromMilliseconds(2000));
            await WaitUntilAsync(() => ReadWriter(stdout, rawStdout).Contains("\"target\":\"Down\",\"unit_id\":1,\"tag\":\"D.Val\",\"address\":\"HR:0\",\"data_type\":\"UINT16\",\"raw_hex\":\"0x0016\"", StringComparison.Ordinal));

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
        Assert.Equal(0, healthy.FaultedConnectionCount);
        Assert.Equal(1, healthy.GracefulClosedConnectionCount);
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
                throw new TimeoutException("Condition was not met within the timeout window.");
            }

            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    private sealed class AlwaysFailingWriter : StringWriter
    {
        public override void WriteLine(string? value) =>
            throw new IOException("Simulated disk full error.");
    }
}
