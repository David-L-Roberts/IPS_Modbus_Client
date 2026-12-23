using Ips.Modbus.Client.Core.Batch;
using Ips.Modbus.Protocol;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class BatchScriptLoaderTests : IDisposable
{
    private const string CsvHeader =
        "Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description";

    private readonly string _tempDir;

    public BatchScriptLoaderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ips-batch-loader-tests-{Guid.NewGuid():N}");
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
    public void LoadsValidJsoncWithCommentsTrailingCommasAndAllSevenOps()
    {
        CreateStandardSingleServerManifest();
        var batchPath = WriteFile("commissioning/profile.txt", """
            // line comment
            /* block comment */
            {
              "schema_version": "1.0",
              "manifest": "../session.jsonc",
              "on_error": "stop",
              "verify_writes": true,
              "poll_on_start": false,
              "steps": [
                { "op": "start_polling" },
                { "name": "read_one", "op": "read", "tag": "Temp" },
                { "op": "read", "tags": ["Temp", "Setpoint"] },
                { "op": "read", "all_tags": true },
                { "op": "read", "address": "HR:10", "count": 2, "data_type": "float32" },
                { "op": "write", "tag": "Setpoint", "value": 42.5 },
                { "op": "write", "tag": "CmdOnly", "value": 1, "verify": false },
                { "op": "write", "fc": 22, "addr": 5, "and_mask": "0xFFFE", "or_mask": "0x0001" },
                { "op": "assert", "tag": "Temp", "condition": "eq", "expected": 25.0, "tolerance": 0.5 },
                { "op": "wait_until", "tag": "Setpoint", "condition": "range", "min": 40, "max": 45, "timeout_ms": 1000 },
                { "op": "delay", "duration_ms": 50 },
                { "op": "stop_polling" },
              ],
            }
            """);

        var result = BatchScriptLoader.LoadFromFile(batchPath);

        Assert.True(result.IsValid, string.Join("; ", result.Errors.Select(e => e.Message)));
        Assert.Equal(12, result.StepsValidated);
        Assert.Equal("profile", result.Batch!.Name);
        Assert.Equal(3, result.Batch.WriteSteps.Count);
        Assert.True(result.Batch.WriteSteps[0].WriteRequest.Verify);
        Assert.False(result.Batch.WriteSteps[1].WriteRequest.Verify); // Step overrides batch verify_writes.
        Assert.Equal(ModbusFunctionCode.MaskWriteRegister, result.Batch.WriteSteps[2].WriteRequest.EffectiveFunctionCode);
    }

    [Fact]
    public void RejectsMissingManifestWhenBothJsonAndCliOmitted()
    {
        var batchPath = WriteFile("no_manifest.jsonc", """
            {
              "schema_version": "1.0",
              "steps": [ { "op": "delay", "duration_ms": 10 } ]
            }
            """);

        var result = BatchScriptLoader.LoadFromFile(batchPath);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Column == "manifest" && e.Message.Contains("required", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CliManifestOverridesBatchManifestProperty()
    {
        var manifestPath = CreateStandardSingleServerManifest();
        var batchPath = WriteFile("override.jsonc", """
            {
              "schema_version": "1.0",
              "manifest": "does_not_exist.jsonc",
              "steps": [ { "op": "delay", "duration_ms": 0 } ]
            }
            """);

        var result = BatchScriptLoader.LoadFromFile(batchPath, manifestPath);

        Assert.True(result.IsValid, string.Join("; ", result.Errors.Select(e => e.Message)));
        Assert.Equal(Path.GetFullPath(manifestPath), result.ManifestPath);
    }

    [Fact]
    public void CollectAllPolicyGateCatchesViolationsAcrossAllSteps()
    {
        WriteFile("tags_a.csv", string.Join(
            '\n',
            CsvHeader,
            "ModbusTCP,HR:0,RoTag,RO,UINT16,ABCD,1,0,/,1,OnChange,0,0,1000,ro",
            "ModbusTCP,HR:1,WoTag,WO,UINT16,ABCD,1,0,/,1,None,0,0,0,wo",
            "ModbusTCP,HR:2,Scaled,RW,UINT16,ABCD,0.1,0,C,1,OnChange,0,0,1000,scaled",
            "ModbusTCP,HR:3,Flag,RW,BOOL,ABCD,1,0,/,1,OnChange,0,0,1000,flag"));
        WriteFile("tags_b.csv", string.Join(
            '\n',
            CsvHeader,
            "ModbusTCP,HR:0,B_Val,RW,UINT16,ABCD,1,0,/,1,OnChange,0,0,1000,b"));
        var manifestPath = WriteFile("multi.jsonc", """
            {
              "schema_version": "1.0",
              "session_name": "PolicyTest",
              "target_servers": [
                { "enabled": true, "name": "PLC_A", "protocol": "ModbusTCP", "server_ip": "10.0.0.1", "server_protocol_address_id": 1, "tag_mapping_csv": "tags_a.csv" },
                { "enabled": true, "name": "PLC_B", "protocol": "ModbusTCP", "server_ip": "10.0.0.2", "server_protocol_address_id": 2, "read_only": true, "tag_mapping_csv": "tags_b.csv" },
                { "enabled": false, "name": "PLC_OFF", "protocol": "ModbusTCP", "server_ip": "10.0.0.3", "server_protocol_address_id": 3, "tag_mapping_csv": "tags_b.csv" }
              ]
            }
            """);

        var batchPath = WriteFile("bad_policy.jsonc", """
            {
              "schema_version": "1.0",
              "unknown_root": 1,
              "steps": [
                { "op": "write", "tag": "RoTag", "value": 5 },
                { "op": "write", "tag": "WoTag", "value": 5, "verify": true },
                { "op": "write", "tag": "B_Val", "value": 5 },
                { "op": "write", "tag": "Scaled", "value": 999999 },
                { "op": "read", "tag": "WoTag" },
                { "op": "read", "address": "HR:0" },
                { "op": "read", "address": "HR:0", "target": "PLC_OFF" },
                { "op": "read", "address": "HR:0", "target": "NO_SUCH" },
                { "op": "assert", "tag": "Flag", "condition": "gt", "expected": true },
                { "op": "assert", "tag": "Scaled", "condition": "range", "min": 10, "max": 5 },
                { "op": "assert", "tag": "Scaled", "condition": "gt", "expected": 10, "tolerance": 1 }
              ]
            }
            """);

        var result = BatchScriptLoader.LoadFromFile(
            batchPath,
            manifestPath,
            new BatchPolicyOptions(GlobalReadOnly: true, ForceVerifyWrites: true, ContinueOnErrorOverride: true));

        Assert.False(result.IsValid);
        Assert.Equal(11, result.StepsValidated);
        Assert.Contains(result.Errors, e => e.Column == "unknown_root");
        Assert.Contains(result.Errors, e => e.Message.Contains("read-only", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, e => e.Message.Contains("write-only", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, e => e.Message.Contains("overflows", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, e => e.Message.Contains("PLC_OFF", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Message.Contains("NO_SUCH", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Message.Contains("multiple Target Servers", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Message.Contains("BOOL", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Message.Contains("min", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Message.Contains("tolerance", StringComparison.Ordinal));
    }

    private string CreateStandardSingleServerManifest()
    {
        WriteFile("tags.csv", string.Join(
            '\n',
            CsvHeader,
            "ModbusTCP,HR:0,Temp,RO,UINT16,ABCD,0.1,0,C,1,OnChange,0,0,1000,Temperature",
            "ModbusTCP,HR:1,Setpoint,RW,UINT16,ABCD,0.1,0,C,1,OnChange,0,0,1000,Setpoint",
            "ModbusTCP,HR:2,CmdOnly,WO,UINT16,ABCD,1,0,/,1,None,0,0,0,Command"));
        return WriteFile("session.jsonc", """
            {
              "schema_version": "1.0",
              "session_name": "BatchTest",
              "target_servers": [
                {
                  "enabled": true,
                  "name": "PLC1",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.0.1",
                  "server_protocol_address_id": 1,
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
