using System.Text.Json;
using Ips.Modbus.Client.Cli;
using Ips.Modbus.Protocol;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Cli.Tests;

public sealed class TagReadWriteCommandTests : IDisposable
{
    private const string CsvHeader =
        "Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description";

    private static readonly DateTimeOffset FixedNow = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private readonly string _tempDir;

    public TagReadWriteCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ips-tag-rw-tests-{Guid.NewGuid():N}");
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
    public async Task ReadWithManifestResolvesServerTagEndiannessScalingUnitsAndOutputs()
    {
        // FLOAT32 CDAB for 123.45f: ABCD is [42 F6 E6 66], CDAB word-swap is [E6 66 42 F6]
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.InputRegisters[8666] = 0xE666;
        server.InputRegisters[8667] = 0x42F6;

        WriteFile("tags.csv", string.Join(
            '\n',
            CsvHeader,
            "ModbusTCP,IR:8666,Val_P_BESS,RO,FLOAT32,CDAB,1,0,kW,1,OnChange,1,500,10000,Battery active power"));
        var manifestPath = WriteFile("session.jsonc", """
            {
              "schema_version": "1.0",
              "session_name": "TagReadTest",
              "target_servers": [
                {
                  "enabled": true,
                  "name": "EMS1",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.20",
                  "server_port": 802,
                  "server_protocol_address_id": 7,
                  "tag_prefix": "Plant1_",
                  "tag_mapping_csv": "tags.csv"
                }
              ]
            }
            """);

        // Case-insensitive Tag Name lookup + JSON envelope
        var (jsonCode, jsonOut, jsonErr) = await InvokeAsync(
            ["read", "--manifest", manifestPath, "--tag", "plant1_val_p_bess", "--format", "json"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, jsonCode);
        Assert.Equal(string.Empty, jsonErr);

        var req = Assert.Single(server.RecordedRequests);
        Assert.Equal((byte)7, req.UnitId);
        Assert.Equal((byte)0x04, req.FunctionCode);

        using var doc = JsonDocument.Parse(jsonOut);
        var root = doc.RootElement;
        Assert.Equal("10.0.1.20:802", root.GetProperty("target").GetString());
        Assert.Equal(7, root.GetProperty("unit_id").GetInt32());
        var item = root.GetProperty("items")[0];
        Assert.Equal("Plant1_Val_P_BESS", item.GetProperty("tag").GetString());
        Assert.Equal("IR:8666", item.GetProperty("address").GetString());
        Assert.Equal("FLOAT32", item.GetProperty("data_type").GetString());
        Assert.Equal("0xE666 0x42F6", item.GetProperty("raw_hex").GetString());
        Assert.Equal(123.45d, item.GetProperty("value").GetDouble(), precision: 2);
        Assert.Equal("kW", item.GetProperty("units").GetString());
        Assert.Equal("Good", item.GetProperty("quality").GetString());

        // Tag-mode table columns: Tag, Address, Raw Hex, Value, Units, Quality
        var (tblCode, tblOut, _) = await InvokeAsync(
            ["read", "--manifest", manifestPath, "--tag", "Plant1_Val_P_BESS", "--format", "table", "--no-color"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, tblCode);
        Assert.Contains("Tag", tblOut, StringComparison.Ordinal);
        Assert.Contains("Units", tblOut, StringComparison.Ordinal);
        Assert.Contains("Quality", tblOut, StringComparison.Ordinal);
        Assert.Contains("Plant1_Val_P_BESS", tblOut, StringComparison.Ordinal);
        Assert.Contains("kW", tblOut, StringComparison.Ordinal);
        Assert.Contains("Good", tblOut, StringComparison.Ordinal);

        // CSV includes tag & units
        var (csvCode, csvOut, _) = await InvokeAsync(
            ["read", "--manifest", manifestPath, "--tag", "Plant1_Val_P_BESS", "--format", "csv"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, csvCode);
        Assert.Contains("Plant1_Val_P_BESS", csvOut, StringComparison.Ordinal);
        Assert.Contains(",kW,Good,", csvOut, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadWithStandaloneTagsCsvSupportsBitTagAndHostOverride()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[10] = 0x0008; // bit 3 set

        var csvPath = WriteFile("bits.csv", string.Join(
            '\n',
            CsvHeader,
            "ModbusTCP,HR:10.3,Cmd_Bit3,RW,BOOL,ABCD,1,0,NA,1,OnChange,NA,NA,NA,Bit 3"));

        var (exitCode, stdout, stderr) = await InvokeAsync(
            ["read", "--tags", csvPath, "--host", "10.0.1.30", "--port", "1502", "--unit-id", "4", "--tag", "cmd_bit3", "--format", "ndjson"],
            server,
            time);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(string.Empty, stderr);

        using var doc = JsonDocument.Parse(stdout.Trim());
        var root = doc.RootElement;
        Assert.Equal("10.0.1.30:1502", root.GetProperty("target").GetString());
        Assert.Equal(4, root.GetProperty("unit_id").GetInt32());
        Assert.Equal("Cmd_Bit3", root.GetProperty("tag").GetString());
        Assert.Equal("HR:10.3", root.GetProperty("address").GetString());
        Assert.Equal("0x0008", root.GetProperty("raw_hex").GetString());
        Assert.True(root.GetProperty("value").GetBoolean());
    }

    [Fact]
    public async Task ReadPreFlightRejectsWoTagUnknownTagInvalidManifestAndConflictingFlags()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        var csvPath = WriteFile("tags.csv", string.Join(
            '\n',
            CsvHeader,
            "ModbusTCP,HR:50,Pulse_Reset,WO,UINT16,ABCD,1,0,/,1,None,NA,NA,NA,Write only"));
        var manifestPath = WriteFile("session.jsonc", """
            {
              "schema_version": "1.0",
              "session_name": "RejectRead",
              "target_servers": [
                {
                  "enabled": true,
                  "name": "PLC",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.20",
                  "server_protocol_address_id": 1,
                  "tag_mapping_csv": "tags.csv"
                }
              ]
            }
            """);

        string[][] invalidCases =
        [
            ["read", "--manifest", manifestPath, "--tag", "Pulse_Reset"],
            ["read", "--manifest", manifestPath, "--tag", "NoSuchTag"],
            ["read", "--manifest", manifestPath, "--tag", "Pulse_Reset", "--host", "10.0.1.20"],
            ["read", "--manifest", manifestPath, "--tags", csvPath, "--tag", "Pulse_Reset"],
            ["read", "--tags", csvPath, "--tag", "Pulse_Reset"],
            ["read", "--manifest", manifestPath],
        ];

        foreach (var args in invalidCases)
        {
            var (code, _, stderr) = await InvokeAsync(args, server, time);
            Assert.Equal(ExitCodes.ValidationError, code);
            Assert.False(string.IsNullOrWhiteSpace(stderr));
        }

        Assert.Empty(server.RecordedRequests);
    }

    [Fact]
    public async Task WriteWithManifestAppliesInverseScalingForceMultipleWritesRawBypassAndBitFc16()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[8205] = 0;
        server.HoldingRegisters[8207] = 0;
        server.HoldingRegisters[10] = 0;
        server.Coils[3] = false;

        WriteFile("tags.csv", string.Join(
            '\n',
            CsvHeader,
            "ModbusTCP,HR:8205,Sp_PF,RW,INT32,ABCD,0.001,1,/,1,EveryPoll,NA,50,NA,Power factor",
            "ModbusTCP,HR:8207,PCmd_P_Enable,RW,UINT16,ABCD,1,1,/,1,EveryPoll,NA,50,NA,Enable",
            "ModbusTCP,COIL:3,Coil_Start,RW,BOOL,ABCD,1,0,/,1,OnChange,NA,NA,NA,Start",
            "ModbusTCP,HR:10.2,Cmd_Bit2,RW,BOOL,ABCD,1,0,/,1,OnChange,NA,NA,NA,Bit 2",
            "ModbusTCP,HR:50,Pulse_Wo,WO,UINT16,ABCD,1,0,/,1,None,NA,NA,NA,Write only"));
        var manifestPath = WriteFile("session.jsonc", """
            {
              "schema_version": "1.0",
              "session_name": "WriteTest",
              "target_servers": [
                {
                  "enabled": true,
                  "name": "EMS",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.20",
                  "server_protocol_address_id": 2,
                  "force_multiple_writes": true,
                  "tag_mapping_csv": "tags.csv"
                }
              ]
            }
            """);

        // Scaled INT32 write with ScaleMultiplier=0.001, ScaleOffset=1: y = 1.95 => x = (1.95 - 1)/0.001 = 950 (0x0000 0x03B6)
        var (pfCode, pfOut, pfErr) = await InvokeAsync(
            ["write", "--manifest", manifestPath, "--tag", "Sp_PF", "--value", "1.95", "--verify", "--yes", "--format", "json"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, pfCode);
        Assert.Equal(string.Empty, pfErr);
        Assert.Equal((ushort)0x0000, server.HoldingRegisters[8205]);
        Assert.Equal((ushort)0x03B6, server.HoldingRegisters[8206]);
        using (var doc = JsonDocument.Parse(pfOut))
        {
            Assert.Equal("Sp_PF", doc.RootElement.GetProperty("tag").GetString());
            Assert.True(doc.RootElement.GetProperty("verified").GetBoolean());
        }

        // Single register Tag with force_multiple_writes: true uses FC 0x10 and applies inverse ScaleOffset=1 (y=5 => x=4)
        var (enCode, enOut, _) = await InvokeAsync(
            ["write", "--manifest", manifestPath, "--tag", "PCmd_P_Enable", "--value", "5", "--yes", "--format", "json"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, enCode);
        Assert.Equal((ushort)4, server.HoldingRegisters[8207]);
        using (var doc = JsonDocument.Parse(enOut))
        {
            Assert.Equal("0x10", doc.RootElement.GetProperty("function_code").GetString());
        }

        // --raw bypasses scaling (y=5 raw => wire 5)
        var (rawCode, _, _) = await InvokeAsync(
            ["write", "--manifest", manifestPath, "--tag", "PCmd_P_Enable", "--value", "5", "--raw", "--yes"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, rawCode);
        Assert.Equal((ushort)5, server.HoldingRegisters[8207]);

        // Single coil Tag with force_multiple_writes: true uses FC 0x0F
        var (coilCode, coilOut, _) = await InvokeAsync(
            ["write", "--manifest", manifestPath, "--tag", "Coil_Start", "--value", "true", "--yes", "--format", "json"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, coilCode);
        Assert.True(server.Coils[3]);
        using (var doc = JsonDocument.Parse(coilOut))
        {
            Assert.Equal("0x0F", doc.RootElement.GetProperty("function_code").GetString());
        }

        // .bit Tag is NOT overridden by force_multiple_writes: uses atomic FC 0x16
        var (bitCode, bitOut, _) = await InvokeAsync(
            ["write", "--manifest", manifestPath, "--tag", "Cmd_Bit2", "--value", "true", "--verify", "--yes", "--format", "json"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, bitCode);
        Assert.Equal((ushort)0x0004, server.HoldingRegisters[10]);
        using (var doc = JsonDocument.Parse(bitOut))
        {
            Assert.Equal("0x16", doc.RootElement.GetProperty("function_code").GetString());
            Assert.True(doc.RootElement.GetProperty("verified").GetBoolean());
        }

        // Access = WO succeeds WITHOUT --verify
        var (woCode, _, _) = await InvokeAsync(
            ["write", "--manifest", manifestPath, "--tag", "Pulse_Wo", "--value", "99", "--yes"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, woCode);
        Assert.Equal((ushort)99, server.HoldingRegisters[50]);
    }

    [Fact]
    public async Task WritePreFlightEnforcesReadOnlyServerAccessRoAndWoVerifyBeforePrompting()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        WriteFile("rw.csv", string.Join(
            '\n',
            CsvHeader,
            "ModbusTCP,HR:1,Tag_Ro,RO,UINT16,ABCD,1,0,kW,1,OnChange,NA,NA,NA,RO tag",
            "ModbusTCP,HR:2,Tag_Rw,RW,UINT16,ABCD,0.1,0,kW,1,OnChange,NA,NA,NA,RW tag",
            "ModbusTCP,HR:3,Tag_Wo,WO,UINT16,ABCD,1,0,/,1,None,NA,NA,NA,WO tag"));
        WriteFile("ro_server.csv", string.Join(
            '\n',
            CsvHeader,
            "ModbusTCP,HR:4,RoSrv_Rw,RW,UINT16,ABCD,1,0,/,1,OnChange,NA,NA,NA,RW on RO server"));
        var manifestPath = WriteFile("safety.jsonc", """
            {
              "schema_version": "1.0",
              "session_name": "SafetyTest",
              "target_servers": [
                {
                  "enabled": true,
                  "name": "Writable",
                  "protocol": "ModbusTCP",
                  "read_only": false,
                  "server_ip": "10.0.1.20",
                  "server_protocol_address_id": 1,
                  "tag_mapping_csv": "rw.csv"
                },
                {
                  "enabled": true,
                  "name": "ReadOnlyServer",
                  "protocol": "ModbusTCP",
                  "read_only": true,
                  "server_ip": "10.0.1.21",
                  "server_protocol_address_id": 2,
                  "tag_mapping_csv": "ro_server.csv"
                }
              ]
            }
            """);

        // All blocked pre-flight even on interactive TTY (must NOT prompt)
        string[][] blockedCases =
        [
            ["write", "--manifest", manifestPath, "--tag", "Tag_Rw", "--value", "1", "--read-only"],
            ["write", "--manifest", manifestPath, "--tag", "RoSrv_Rw", "--value", "1"],
            ["write", "--manifest", manifestPath, "--tag", "Tag_Ro", "--value", "1"],
            ["write", "--manifest", manifestPath, "--tag", "Tag_Wo", "--value", "1", "--verify"],
        ];

        foreach (var args in blockedCases)
        {
            var (code, _, stderr) = await InvokeAsync(args, server, time, isInputRedirected: false, stdinText: "y\n");
            Assert.Equal(ExitCodes.ValidationError, code);
            Assert.DoesNotContain("[y/N]", stderr, StringComparison.Ordinal);
        }

        Assert.Empty(server.RecordedRequests);

        // Confirmation preview on interactive TTY includes Tag name, engineering value + units, and raw hex
        var (okCode, _, okErr) = await InvokeAsync(
            ["write", "--manifest", manifestPath, "--tag", "Tag_Rw", "--value", "12.5"],
            server,
            time,
            isInputRedirected: false,
            stdinText: "y\n");
        Assert.Equal(ExitCodes.Success, okCode);
        Assert.Contains("Tag_Rw", okErr, StringComparison.Ordinal);
        Assert.Contains("12.5", okErr, StringComparison.Ordinal);
        Assert.Contains("kW", okErr, StringComparison.Ordinal);
        Assert.Contains("0x007D", okErr, StringComparison.Ordinal);
        Assert.Contains("[y/N]", okErr, StringComparison.Ordinal);
        Assert.Equal((ushort)125, server.HoldingRegisters[2]);
    }

    [Fact]
    public async Task WriteWithStandaloneTagsCsvExecutesBitTagFc16AndVerify()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[12] = 0x0000;

        var csvPath = WriteFile("bit_write.csv", string.Join(
            '\n',
            CsvHeader,
            "ModbusTCP,HR:12.4,Cmd_Bit4,RW,BOOL,ABCD,1,0,NA,1,OnChange,NA,NA,NA,Bit 4"));

        var (exitCode, stdout, stderr) = await InvokeAsync(
            ["write", "--tags", csvPath, "--host", "10.0.1.30", "--port", "1502", "--unit-id", "3", "--tag", "cmd_bit4", "--value", "true", "--verify", "--yes", "--format", "json"],
            server,
            time);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(string.Empty, stderr);
        Assert.Equal((ushort)0x0010, server.HoldingRegisters[12]);

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.Equal("10.0.1.30:1502", root.GetProperty("target").GetString());
        Assert.Equal(3, root.GetProperty("unit_id").GetInt32());
        Assert.Equal("Cmd_Bit4", root.GetProperty("tag").GetString());
        Assert.Equal("0x16", root.GetProperty("function_code").GetString());
        Assert.True(root.GetProperty("verified").GetBoolean());
    }

    private string WriteFile(string relativePath, string content)
    {
        var fullPath = Path.Combine(_tempDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
        return fullPath;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> InvokeAsync(
        string[] args,
        ITcpStreamConnector connector,
        TimeProvider timeProvider,
        bool isInputRedirected = true,
        string? stdinText = null)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var stdin = stdinText is null ? null : new StringReader(stdinText);
        var runtime = new CliRuntimeContext(
            connector,
            timeProvider,
            IsOutputRedirected: true,
            NoColorEnv: null,
            IsErrorRedirected: true,
            GetEnvironmentVariable: static _ => null,
            BaseDirectory: null,
            ConfigureObservability: null,
            IsInputRedirected: isInputRedirected,
            InputReader: stdin);

        var exitCode = await CliApplication.RunAsync(args, stdout, stderr, runtime);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }
}
