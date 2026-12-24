using System.Text.Json;
using Ips.Modbus.Client.Cli;
using Ips.Modbus.Client.Cli.Interactive;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Client.Core.Interactive;
using Ips.Modbus.Client.Core.Polling;
using Ips.Modbus.Protocol;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Cli.Tests;

public sealed class ReplCommandTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 23, 0, 10, 0, TimeSpan.Zero);
    private readonly string _tempDir;

    public ReplCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ips-repl-tests-{Guid.NewGuid():N}");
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
    public async Task ReplHelpExposesNoDatabaseOrOutFlags()
    {
        var time = new FakeTimeProvider(FixedNow);
        var router = new RoutingTcpStreamConnector();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(router, time, IsOutputRedirected: true, NoColorEnv: null);

        var exitCode = await CliApplication.RunAsync(["repl", "--help"], stdout, stderr, runtime);

        Assert.Equal(ExitCodes.Success, exitCode);
        var help = stdout.ToString();
        Assert.DoesNotContain("--db-", help, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("--no-auto-migrate", help, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("--out", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--manifest", help, StringComparison.Ordinal);
        Assert.Contains("--host", help, StringComparison.Ordinal);
        Assert.Contains("--tags", help, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BareStartupModeShowsPromptHandlesCtrlCHelpStatusAndExit()
    {
        var time = new FakeTimeProvider(FixedNow);
        var router = new RoutingTcpStreamConnector();
        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueCtrlC()
            .EnqueueLine("help")
            .EnqueueLine("help read")
            .EnqueueLine("status")
            .EnqueueLine("unknown-cmd")
            .EnqueueLine("quit");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = CreateInteractiveRuntime(router, time, reader);

        var exitCode = await CliApplication.RunAsync(["repl"], stdout, stderr, runtime);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.All(reader.RecordedPrompts, p => Assert.Equal("ips> ", p));
        Assert.Contains("read", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("connect", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("No active connections", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("unknown-cmd", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BareStartupModeWithGlobalReadOnlyAppendsRoIndicatorToPrompt()
    {
        var time = new FakeTimeProvider(FixedNow);
        var router = new RoutingTcpStreamConnector();
        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueLine("exit");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = CreateInteractiveRuntime(router, time, reader);

        var exitCode = await CliApplication.RunAsync(["repl", "--read-only"], stdout, stderr, runtime);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(["ips[RO]> "], reader.RecordedPrompts);
    }

    [Fact]
    public async Task PreConnectedStartupModeProbesConnectionAndFormatsEndpointPrompt()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.20", 1502, server);

        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueLine("status")
            .EnqueueEof();

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = CreateInteractiveRuntime(router, time, reader);

        var exitCode = await CliApplication.RunAsync(
            ["repl", "--host", "10.0.1.20", "--port", "1502", "--unit-id", "7"],
            stdout,
            stderr,
            runtime);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(
            [
                "ips[10.0.1.20:1502 uid=7]> ",
                "ips[10.0.1.20:1502 uid=7]> ",
            ],
            reader.RecordedPrompts);
        Assert.Contains("Connected", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("10.0.1.20:1502", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManifestStartupModeAllowsActiveTagHistoryWithoutDbAndSwitchesTargets()
    {
        var csvPath = WriteFile("tags.csv", """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Volt_A,RO,UINT16,ABCD,1.0,0.0,V,1,OnChange,,,,Voltage A
            """);

        var manifestPath = WriteFile("manifest.jsonc", $$"""
            {
              "schema_version": "1.0",
              "session_name": "Repl_Manifest_Test",
              "target_servers": [
                {
                  "name": "PLC_Main",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.10",
                  "server_port": 502,
                  "server_protocol_address_id": 1,
                  "tag_prefix": "Main.",
                  "tag_mapping_csv": "{{EscapeJson(csvPath)}}",
                  "enable_tag_history": true,
                  "read_only": false
                },
                {
                  "name": "PLC_Safe",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.11",
                  "server_port": 502,
                  "server_protocol_address_id": 2,
                  "tag_prefix": "Safe.",
                  "tag_mapping_csv": "{{EscapeJson(csvPath)}}",
                  "enable_tag_history": true,
                  "read_only": true
                }
              ]
            }
            """);

        var time = new FakeTimeProvider(FixedNow);
        await using var serverMain = new InMemoryModbusTcpServer(time);
        await using var serverSafe = new InMemoryModbusTcpServer(time);
        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.10", 502, serverMain);
        router.Register("10.0.1.11", 502, serverSafe);

        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueLine("target")
            .EnqueueLine("target PLC_Safe")
            .EnqueueLine("status")
            .EnqueueLine("exit");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = CreateInteractiveRuntime(router, time, reader);

        var exitCode = await CliApplication.RunAsync(
            ["repl", "--manifest", manifestPath],
            stdout,
            stderr,
            runtime);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(
            [
                "ips[PLC_Main]> ",
                "ips[PLC_Main]> ",
                "ips[PLC_Safe][RO]> ",
                "ips[PLC_Safe][RO]> ",
            ],
            reader.RecordedPrompts);
        Assert.Contains("PLC_Main", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("PLC_Safe", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PipedStdinIgnoresBlankLinesAndCommentsAndReturnsLastNonZeroExitCode()
    {
        var time = new FakeTimeProvider(FixedNow);
        var router = new RoutingTcpStreamConnector();
        using var input = new StringReader("""
            # Comment line should be ignored

            status # inline comment
               # indented comment
            unknown-command
            status
            """);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(
            router,
            time,
            IsOutputRedirected: true,
            NoColorEnv: null,
            IsInputRedirected: true,
            InputReader: input);

        var exitCode = await CliApplication.RunAsync(["repl"], stdout, stderr, runtime);

        Assert.Equal(ExitCodes.ValidationError, exitCode);
        Assert.DoesNotContain("ips>", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("unknown-command", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnreachablePreConnectedTargetStartsOfflineAndReturnsExitCodeThreeWhenPiped()
    {
        var time = new FakeTimeProvider(FixedNow);
        var router = new RoutingTcpStreamConnector();
        using var input = new StringReader("status\n");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(
            router,
            time,
            IsOutputRedirected: true,
            NoColorEnv: null,
            IsInputRedirected: true,
            InputReader: input);

        var exitCode = await CliApplication.RunAsync(["repl", "--host", "10.9.9.9", "--port", "502"], stdout, stderr, runtime);

        Assert.Equal(ExitCodes.TransportError, exitCode);
        Assert.Contains("Offline", stdout.ToString(), StringComparison.Ordinal);
        Assert.NotEmpty(stderr.ToString());
    }

    [Fact]
    public void TokenizerHandlesQuotesCommentsAndRejectsUnclosedQuote()
    {
        Assert.True(ReplCommandTokenizer.TryTokenize("load-tags \"my dir/tags file.csv\" # comment", out var tokens, out var error));
        Assert.Null(error);
        Assert.Equal(["load-tags", "my dir/tags file.csv"], tokens);

        Assert.True(ReplCommandTokenizer.TryTokenize("   # whole line comment", out var emptyTokens, out error));
        Assert.Null(error);
        Assert.Empty(emptyTokens);

        Assert.True(ReplCommandTokenizer.TryTokenize("write 'A.Tag_1' \"#not-a-comment\"", out var quotedHash, out error));
        Assert.Null(error);
        Assert.Equal(["write", "A.Tag_1", "#not-a-comment"], quotedHash);

        Assert.False(ReplCommandTokenizer.TryTokenize("load-tags \"unclosed", out _, out var quoteError));
        Assert.Contains("quote", quoteError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConnectLoadTagsTagsReadAndDisconnectWorkOnLiveConnection()
    {
        var csvPath = WriteFile("bench_tags.csv", """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Volt_A,RO,UINT16,ABCD,0.1,0.0,V,1,None,,,,Voltage A
            ModbusTCP,HR:1,Cmd_Out,WO,UINT16,ABCD,1.0,0.0,,1,None,,,,Write-only command
            """);

        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 2305;
        server.HoldingRegisters[10] = 42;
        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.50", 1502, server);

        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueLine("connect 10.0.1.50 1502 --unit-id 3 --read-only")
            .EnqueueLine($"load-tags \"{csvPath}\"")
            .EnqueueLine("tags volt")
            .EnqueueLine("read Volt_A")
            .EnqueueLine("read Cmd_Out")
            .EnqueueLine("read HR:10 --type uint16")
            .EnqueueLine("disconnect")
            .EnqueueLine("exit");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = CreateInteractiveRuntime(router, time, reader);

        var exitCode = await CliApplication.RunAsync(["repl", "--format", "json"], stdout, stderr, runtime);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(
            [
                "ips> ",
                "ips[10.0.1.50:1502 uid=3][RO]> ",
                "ips[10.0.1.50:1502 uid=3][RO]> ",
                "ips[10.0.1.50:1502 uid=3][RO]> ",
                "ips[10.0.1.50:1502 uid=3][RO]> ",
                "ips[10.0.1.50:1502 uid=3][RO]> ",
                "ips[10.0.1.50:1502 uid=3][RO]> ",
                "ips> ",
            ],
            reader.RecordedPrompts);

        var outText = stdout.ToString();
        Assert.Contains("Volt_A", outText, StringComparison.Ordinal);
        Assert.Contains("230.5", outText, StringComparison.Ordinal);
        Assert.Contains("42", outText, StringComparison.Ordinal);
        Assert.Contains("write-only", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadTagAutoRoutesAcrossTargetsRegardlessOfActiveTarget()
    {
        var csvPath = WriteFile("tags.csv", """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Volt_A,RO,UINT16,ABCD,1.0,0.0,V,1,None,,,,Voltage A
            """);
        var manifestPath = WriteFile("manifest.jsonc", $$"""
            {
              "schema_version": "1.0",
              "session_name": "AutoRoute_Test",
              "target_servers": [
                {
                  "name": "PLC_A",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.10",
                  "server_port": 502,
                  "server_protocol_address_id": 1,
                  "tag_prefix": "A.",
                  "tag_mapping_csv": "{{EscapeJson(csvPath)}}",
                  "enable_tag_history": false
                },
                {
                  "name": "PLC_B",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.11",
                  "server_port": 502,
                  "server_protocol_address_id": 2,
                  "tag_prefix": "B.",
                  "tag_mapping_csv": "{{EscapeJson(csvPath)}}",
                  "enable_tag_history": false
                }
              ]
            }
            """);

        var time = new FakeTimeProvider(FixedNow);
        await using var serverA = new InMemoryModbusTcpServer(time);
        await using var serverB = new InMemoryModbusTcpServer(time);
        serverA.HoldingRegisters[0] = 111;
        serverB.HoldingRegisters[0] = 222;
        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.10", 502, serverA);
        router.Register("10.0.1.11", 502, serverB);

        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueLine("read B.Volt_A")
            .EnqueueLine("read HR:0 --target PLC_B")
            .EnqueueLine("exit");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = CreateInteractiveRuntime(router, time, reader);

        var exitCode = await CliApplication.RunAsync(["repl", "--manifest", manifestPath, "--format", "json"], stdout, stderr, runtime);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Contains("B.Volt_A", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("222", stdout.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("111", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HexAndVerboseTogglesDynamicallyChangeStderrDiagnostics()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 99;
        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.20", 502, server);

        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueLine("read HR:0")
            .EnqueueLine("hex on")
            .EnqueueLine("verbose on")
            .EnqueueLine("read HR:0")
            .EnqueueLine("hex")
            .EnqueueLine("verbose")
            .EnqueueLine("read HR:0")
            .EnqueueLine("exit");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = CreateInteractiveRuntime(router, time, reader);

        var exitCode = await CliApplication.RunAsync(["repl", "--host", "10.0.1.20"], stdout, stderr, runtime);

        Assert.Equal(ExitCodes.Success, exitCode);
        var err = stderr.ToString();
        Assert.Contains("Hex dump: on", err, StringComparison.Ordinal);
        Assert.Contains("Hex dump: off", err, StringComparison.Ordinal);
        Assert.Contains("Verbose: on", err, StringComparison.Ordinal);
        Assert.Contains("Verbose: off", err, StringComparison.Ordinal);
        // Only the middle read should emit TX/RX wire hex and DBG log lines.
        Assert.Equal(1, CountOccurrences(err, " TX target="));
        Assert.Equal(1, CountOccurrences(err, " RX target="));
        Assert.Contains("[DBG]", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerboseOffFallsBackToCommandDefaultWhenStartedWithVerboseFlag()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 10;
        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.20", 502, server);

        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueLine("read HR:0")
            .EnqueueLine("verbose off")
            .EnqueueLine("read HR:0")
            .EnqueueLine("exit");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = CreateInteractiveRuntime(router, time, reader);

        var exitCode = await CliApplication.RunAsync(["repl", "--verbose", "--host", "10.0.1.20"], stdout, stderr, runtime);

        Assert.Equal(ExitCodes.Success, exitCode);
        var err = stderr.ToString();
        Assert.Contains("Verbose: off", err, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(err, "Modbus transaction Success"));
    }

    [Fact]
    public async Task WritePreFlightGuardrailsBlockBeforePromptingConfirmation()
    {
        var csvPath = WriteFile("rw_tags.csv", """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Ro_Tag,RO,UINT16,ABCD,1.0,0.0,,1,None,,,,Read-only tag
            ModbusTCP,HR:1,Wo_Tag,WO,UINT16,ABCD,1.0,0.0,,1,None,,,,Write-only tag
            ModbusTCP,HR:2,Rw_Tag,RW,UINT16,ABCD,0.1,0.0,V,1,None,,,,Read-write scaled tag
            """);

        var manifestPath = WriteFile("guardrails.jsonc", $$"""
            {
              "schema_version": "1.0",
              "session_name": "Write_Guardrails",
              "target_servers": [
                {
                  "name": "PLC_RO",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.10",
                  "server_port": 502,
                  "server_protocol_address_id": 1,
                  "tag_prefix": "Ro.",
                  "tag_mapping_csv": "{{EscapeJson(csvPath)}}",
                  "enable_tag_history": false,
                  "read_only": true
                },
                {
                  "name": "PLC_RW",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.11",
                  "server_port": 502,
                  "server_protocol_address_id": 2,
                  "tag_prefix": "Rw.",
                  "tag_mapping_csv": "{{EscapeJson(csvPath)}}",
                  "enable_tag_history": false,
                  "read_only": false
                },
                {
                  "name": "PLC_OFF",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.9.99",
                  "server_port": 502,
                  "server_protocol_address_id": 3,
                  "tag_prefix": "Off.",
                  "tag_mapping_csv": "{{EscapeJson(csvPath)}}",
                  "enable_tag_history": false,
                  "read_only": false
                }
              ]
            }
            """);

        var time = new FakeTimeProvider(FixedNow);
        await using var serverRo = new InMemoryModbusTcpServer(time);
        await using var serverRw = new InMemoryModbusTcpServer(time);
        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.10", 502, serverRo);
        router.Register("10.0.1.11", 502, serverRw);

        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueLine("write Ro.Rw_Tag 10")
            .EnqueueLine("write Rw.Ro_Tag 10")
            .EnqueueLine("write IR:0 10")
            .EnqueueLine("write DI:0 true")
            .EnqueueLine("write Rw.Wo_Tag 10 --verify")
            .EnqueueLine("write Rw.Rw_Tag 99999")
            .EnqueueLine("write Off.Rw_Tag 10")
            .EnqueueLine("exit");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = CreateInteractiveRuntime(router, time, reader);

        var exitCode = await CliApplication.RunAsync(["repl", "--manifest", manifestPath], stdout, stderr, runtime);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(0, reader.ConfirmationReadCount);
        Assert.DoesNotContain("[y/N]", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("read_only", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("RO", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("IR", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("DI", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("WO", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("Offline", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteRequiresPerWriteConfirmationEnforcesVerifyAndSupportsMasksAndForceMultiple()
    {
        var csvPath = WriteFile("rw.csv", """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Set_V,RW,UINT16,ABCD,0.1,0.0,V,1,None,,,,Setpoint
            """);

        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[5] = 0b0000_0000_0000_0100;
        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.20", 502, server);

        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueLine("write Set_V 12.5")
            .EnqueueConfirmation("n")
            .EnqueueLine("write Set_V 12.5 --verify")
            .EnqueueConfirmation("y")
            .EnqueueLine("write HR:2 77 --force-multiple-writes --yes")
            .EnqueueLine("write HR:5.0 true --verify -y")
            .EnqueueLine("write --fc 22 --addr 5 --and-mask 0xFFF9 --or-mask 0x0002 --verify --force")
            .EnqueueLine("confirm off")
            .EnqueueLine("exit");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = CreateInteractiveRuntime(router, time, reader);

        var exitCode = await CliApplication.RunAsync(
            ["repl", "--host", "10.0.1.20", "--tags", csvPath, "--format", "json"],
            stdout,
            stderr,
            runtime);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(2, reader.ConfirmationReadCount);
        Assert.Equal(125, server.HoldingRegisters[0]);
        Assert.Equal(77, server.HoldingRegisters[2]);
        // Started at 0b0100 (4), set bit 0 -> 0b0101 (5), then mask clear bit 2 & set bit 1 -> 0b0011 (3).
        Assert.Equal(0b0000_0000_0000_0011, server.HoldingRegisters[5]);
        Assert.Contains("Write cancelled.", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("Unknown command 'confirm'", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("0x10", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("0x16", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PipedWriteRequiresYesFlagAndExitsTwoWithoutIt()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.20", 502, server);

        using var deniedInput = new StringReader("write HR:0 55\n");
        using var deniedOut = new StringWriter();
        using var deniedErr = new StringWriter();
        var deniedRuntime = new CliRuntimeContext(router, time, true, null, IsInputRedirected: true, InputReader: deniedInput);

        var deniedExit = await CliApplication.RunAsync(["repl", "--host", "10.0.1.20"], deniedOut, deniedErr, deniedRuntime);
        Assert.Equal(ExitCodes.ValidationError, deniedExit);
        Assert.False(server.HoldingRegisters.ContainsKey(0));
        Assert.Contains("--yes", deniedErr.ToString(), StringComparison.Ordinal);

        using var okInput = new StringReader("write HR:0 55 --yes\n");
        using var okOut = new StringWriter();
        using var okErr = new StringWriter();
        var okRuntime = new CliRuntimeContext(router, time, true, null, IsInputRedirected: true, InputReader: okInput);

        var okExit = await CliApplication.RunAsync(["repl", "--host", "10.0.1.20"], okOut, okErr, okRuntime);
        Assert.Equal(ExitCodes.Success, okExit);
        Assert.Equal(55, server.HoldingRegisters[0]);
    }

    [Fact]
    public async Task GlobalReadOnlyFlagBlocksWriteBeforeConfirmationPrompt()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.20", 502, server);

        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueLine("write HR:0 123")
            .EnqueueLine("exit");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = CreateInteractiveRuntime(router, time, reader);

        var exitCode = await CliApplication.RunAsync(["repl", "--read-only", "--host", "10.0.1.20"], stdout, stderr, runtime);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(0, reader.ConfirmationReadCount);
        Assert.False(server.HoldingRegisters.ContainsKey(0));
        Assert.DoesNotContain("[y/N]", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("--read-only", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WriteVerifyMismatchReturnsToPromptInteractivelyAndExitsFiveWhenPiped()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        // Simulate a server that returns a different register value on read-back so --verify detects a mismatch.
        server.ResponseSelector = req => req.FunctionCode == 0x03
            ? ScriptedServerResponse.ReadHoldingRegisters(999)
            : null;
        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.20", 502, server);

        // Interactive: prints error and returns to prompt (follow-up read succeeds, overall exit 0).
        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueLine("write HR:0 42 --verify --yes")
            .EnqueueLine("read HR:0")
            .EnqueueLine("exit");
        using var iOut = new StringWriter();
        using var iErr = new StringWriter();
        var iRuntime = CreateInteractiveRuntime(router, time, reader);

        var iExit = await CliApplication.RunAsync(["repl", "--host", "10.0.1.20", "--format", "json"], iOut, iErr, iRuntime);
        Assert.Equal(ExitCodes.Success, iExit);
        Assert.Contains("Verify mismatch", iErr.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("999", iOut.ToString(), StringComparison.Ordinal);

        // Piped: returns exit code 5.
        using var pIn = new StringReader("write HR:0 42 --verify --yes\n");
        using var pOut = new StringWriter();
        using var pErr = new StringWriter();
        var pRuntime = new CliRuntimeContext(router, time, true, null, IsInputRedirected: true, InputReader: pIn);

        var pExit = await CliApplication.RunAsync(["repl", "--host", "10.0.1.20", "--format", "json"], pOut, pErr, pRuntime);
        Assert.Equal(ExitCodes.VerifyMismatch, pExit);
    }

    [Fact]
    public async Task ModalWatchOnMappedTagsSupportsOnChangeIntervalAndReturnsCleanlyToPrompt()
    {
        var csvPath = WriteFile("watch_tags.csv", """
            Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
            ModbusTCP,HR:0,Volt_A,RO,UINT16,ABCD,1.0,0.0,V,1,None,,,,Voltage A
            """);

        var time = new TrackingFakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 230;
        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.20", 502, server);

        using var rawStdout = new StringWriter();
        using var rawStderr = new StringWriter();
        var stdout = TextWriter.Synchronized(rawStdout);
        var stderr = TextWriter.Synchronized(rawStderr);
        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueLine("watch Volt_A --on-change --interval-ms 500")
            .EnqueueModalWatchStop(async ct =>
            {
                await WaitUntilAsync(() =>
                    CountLines(ReadWriter(stdout, rawStdout)) >= 1
                    && time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(500)) >= 1);
                // Cycle 2 with unchanged value should be suppressed by --on-change.
                time.Advance(TimeSpan.FromMilliseconds(500));
                await WaitUntilAsync(() => time.GetOneShotTimerCount(TimeSpan.FromMilliseconds(500)) >= 2);
                Assert.Equal(1, CountLines(ReadWriter(stdout, rawStdout)));

                // Cycle 3 with changed value emits a second record.
                server.HoldingRegisters[0] = 235;
                time.Advance(TimeSpan.FromMilliseconds(500));
                await WaitUntilAsync(() => CountLines(ReadWriter(stdout, rawStdout)) >= 2);
            })
            .EnqueueLine("read Volt_A")
            .EnqueueLine("exit");

        var runtime = CreateInteractiveRuntime(router, time, reader);
        var exitCode = await CliApplication.RunAsync(
            ["repl", "--host", "10.0.1.20", "--tags", csvPath, "--format", "ndjson"],
            stdout,
            stderr,
            runtime);

        Assert.Equal(ExitCodes.Success, exitCode);
        var lines = ReadWriter(stdout, rawStdout).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(3, lines.Length);
        Assert.Contains("230", lines[0], StringComparison.Ordinal);
        Assert.Contains("235", lines[1], StringComparison.Ordinal);
        // Follow-up read succeeded on the still-open Connection after modal watch stopped.
        Assert.Contains("235", lines[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ModalWatchSupportsRawAddressWithoutCsv()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 512;
        var router = new RoutingTcpStreamConnector();
        router.Register("10.0.1.20", 502, server);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var reader = new ScriptedReplLineReader(isInteractive: true)
            .EnqueueLine("watch HR:0 --interval-ms 250")
            .EnqueueModalWatchStop(async _ =>
            {
                await WaitUntilAsync(() => stdout.ToString().Contains("512", StringComparison.Ordinal));
            })
            .EnqueueLine("exit");

        var runtime = CreateInteractiveRuntime(router, time, reader);
        var exitCode = await CliApplication.RunAsync(["repl", "--host", "10.0.1.20", "--format", "table"], stdout, stderr, runtime);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Contains("HR:0", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("512", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void CompletionProviderCompletesCommandsTagsTargetsAndTogglesRespectingHostCapabilities()
    {
        var mutableHost = new StubInteractiveHost(allowConnectionMutation: true, allowRawWrites: true, allowWatchIntervalOverride: true);
        var mutableProvider = new ReplCompletionProvider(mutableHost);

        var rootCompletions = mutableProvider.GetCompletions("", 0).Select(static c => c.ReplacementText).ToList();
        Assert.Contains("connect", rootCompletions);
        Assert.Contains("disconnect", rootCompletions);
        Assert.Contains("load-tags", rootCompletions);
        Assert.Contains("read", rootCompletions);
        Assert.Contains("watch", rootCompletions);

        var tagCompletions = mutableProvider.GetCompletions("read A.", 7).Select(static c => c.ReplacementText).ToList();
        Assert.Equal(["A.Current_A", "A.Volt_A"], tagCompletions);

        var watchTagCompletions = mutableProvider.GetCompletions("watch B.", 8).Select(static c => c.ReplacementText).ToList();
        Assert.Equal(["B.Temp_C"], watchTagCompletions);

        var targetCompletions = mutableProvider.GetCompletions("target P", 8).Select(static c => c.ReplacementText).ToList();
        Assert.Equal(["PLC_A", "PLC_B"], targetCompletions);

        var toggleCompletions = mutableProvider.GetCompletions("hex ", 4).Select(static c => c.ReplacementText).ToList();
        Assert.Equal(["off", "on"], toggleCompletions);

        var immutableHost = new StubInteractiveHost(allowConnectionMutation: false, allowRawWrites: false, allowWatchIntervalOverride: false);
        var immutableProvider = new ReplCompletionProvider(immutableHost);
        var immutableRoot = immutableProvider.GetCompletions("", 0).Select(static c => c.ReplacementText).ToList();
        Assert.DoesNotContain("connect", immutableRoot);
        Assert.DoesNotContain("disconnect", immutableRoot);
        Assert.DoesNotContain("load-tags", immutableRoot);
        Assert.Contains("read", immutableRoot);
    }

    [Fact]
    public async Task EngineRejectsReplOnlyCommandsRawWritesAndWatchIntervalOnImmutableHost()
    {
        var time = new FakeTimeProvider(FixedNow);
        var router = new RoutingTcpStreamConnector();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(router, time, IsOutputRedirected: true, NoColorEnv: null);

        var obsValues = new GlobalObservabilityValues(false, null, false, true, false, true, null, null, "text", 10, 10, []);
        Assert.True(ObservabilityHost.TryCreate("run", obsValues, runtime, stderr, out var obs, out var obsErr));
        Assert.Null(obsErr);
        await using var obsScope = obs!;

        await using var host = new StubInteractiveHost(allowConnectionMutation: false, allowRawWrites: false, allowWatchIntervalOverride: false);
        var engine = new InteractiveCommandEngine(host, obsScope, OutputFormat.Table, stripAnsi: true, stdout, stderr, runtime, commandName: "run");

        string[] rejectedCommands =
        [
            "connect 10.0.1.20",
            "disconnect",
            "load-tags some.csv",
            "write HR:0 10 --yes",
            "watch A.Volt_A --interval-ms 500",
        ];

        foreach (var cmd in rejectedCommands)
        {
            var reader = new ScriptedReplLineReader(isInteractive: false)
                .EnqueueLine(cmd)
                .EnqueueEof();
            var exit = await engine.RunAsync(reader, CancellationToken.None);
            Assert.Equal(ExitCodes.ValidationError, exit);
        }
    }

    private static int CountLines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;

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

    private sealed class StubInteractiveHost(
        bool allowConnectionMutation,
        bool allowRawWrites,
        bool allowWatchIntervalOverride) : IInteractiveHost
    {
        private static readonly TcpConnectionOptions DummyConn = new("10.0.1.10", 502, null, null, TimeSpan.FromSeconds(3), TimeSpan.Zero);
        private static readonly InteractiveTargetInfo TargetA = new("PLC_A", "10.0.1.10:502", 1, false, false, TimeSpan.FromSeconds(1), DummyConn, true, null, null);
        private static readonly InteractiveTargetInfo TargetB = new("PLC_B", "10.0.1.11:502", 2, true, false, TimeSpan.FromSeconds(1), DummyConn, true, null, null);

        private static readonly TagDefinition DefVolt = new(ProtocolKind.ModbusTcp, new ModbusAddress(ModbusArea.HoldingRegister, 0), "Volt_A", TagAccess.Ro, TagDataType.UInt16, RegisterEndianness.Abcd, LinearScale.Identity, "V", 1, HistoryMode.None, null, null, null, null, "test.csv", 2);
        private static readonly TagDefinition DefCurr = new(ProtocolKind.ModbusTcp, new ModbusAddress(ModbusArea.HoldingRegister, 1), "Current_A", TagAccess.Ro, TagDataType.UInt16, RegisterEndianness.Abcd, LinearScale.Identity, "A", 1, HistoryMode.None, null, null, null, null, "test.csv", 3);
        private static readonly TagDefinition DefTemp = new(ProtocolKind.ModbusTcp, new ModbusAddress(ModbusArea.HoldingRegister, 2), "Temp_C", TagAccess.Ro, TagDataType.UInt16, RegisterEndianness.Abcd, LinearScale.Identity, "C", 1, HistoryMode.None, null, null, null, null, "test.csv", 4);

        private static readonly InteractiveTagEntry[] Tags =
        [
            new("A.Volt_A", "PLC_A", DefVolt, false, false, 1, TimeSpan.FromSeconds(1), DummyConn),
            new("A.Current_A", "PLC_A", DefCurr, false, false, 1, TimeSpan.FromSeconds(1), DummyConn),
            new("B.Temp_C", "PLC_B", DefTemp, true, false, 2, TimeSpan.FromSeconds(1), DummyConn),
        ];

        public bool AllowConnectionMutation => allowConnectionMutation;
        public bool AllowRawWrites => allowRawWrites;
        public bool AllowWatchIntervalOverride => allowWatchIntervalOverride;
        public bool IsGlobalReadOnly => false;
        public InteractiveTargetInfo? ActiveTarget => TargetA;
        public string BuildPrompt() => "ips[Test]> ";
        public IReadOnlyList<InteractiveTargetInfo> GetTargets() => [TargetA, TargetB];
        public bool TrySelectTarget(string name, out InteractiveTargetInfo? selected, out string? errorMessage) { selected = null; errorMessage = "not supported"; return false; }
        public bool TryFindTarget(string name, out InteractiveTargetInfo? target) { target = GetTargets().FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)); return target is not null; }
        public bool TryFindTag(string tagName, out InteractiveTagEntry? tag) { tag = Tags.FirstOrDefault(t => string.Equals(t.TagName, tagName, StringComparison.OrdinalIgnoreCase)); return tag is not null; }
        public IReadOnlyList<InteractiveTagEntry> GetAllTags() => Tags;
        public IReadOnlyList<string> GetCompletionTagNames() => Tags.Select(static t => t.TagName).ToList();
        public IReadOnlyList<string> GetCompletionTargetNames() => ["PLC_A", "PLC_B"];
        public IReadOnlyList<(string Key, string Value)> GetExtraStatus() => [];
        public void FlushPendingNotices(TextWriter errorWriter) { }
        public Task<(bool Succeeded, string? Error)> ConnectAsync(InteractiveConnectRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DisconnectAsync() => throw new NotSupportedException();
        public (bool Succeeded, int TagCount, string? Error) LoadTags(IReadOnlyList<TagDefinition> tags) => throw new NotSupportedException();
        public Task<RawReadResult> ExecuteReadAsync(RawReadRequest request, string targetName, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RawWriteResult> ExecuteWriteAsync(RawWriteRequest request, string targetName, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task RunWatchAsync(IReadOnlyList<(InteractiveTargetInfo Target, IReadOnlyList<PollTagSpec> Tags)> targets, TimeSpan? intervalOverride, bool onChangeOnly, Func<PollCycleEvent, Task> onCycle, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static string ReadWriter(TextWriter syncWriter, StringWriter inner)
    {
        lock (syncWriter)
        {
            return inner.ToString();
        }
    }

    private static CliRuntimeContext CreateInteractiveRuntime(
        RoutingTcpStreamConnector router,
        TimeProvider time,
        ScriptedReplLineReader reader) =>
        new(
            router,
            time,
            IsOutputRedirected: true,
            NoColorEnv: null,
            IsInputRedirected: false,
            InputReader: TextReader.Null,
            CreateReplLineReader: _ => reader);

    private string WriteFile(string name, string contents)
    {
        var path = Path.Combine(_tempDir, name);
        File.WriteAllText(path, contents);
        return path;
    }

    private static string EscapeJson(string value) =>
        JsonEncodedText.Encode(value).ToString();
}
