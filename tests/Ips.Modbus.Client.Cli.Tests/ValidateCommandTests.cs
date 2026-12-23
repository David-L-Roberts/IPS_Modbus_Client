using System.Text.Json;
using Ips.Modbus.Client.Cli;
using Ips.Modbus.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Cli.Tests;

public sealed class ValidateCommandTests : IDisposable
{
    private const string CsvHeader =
        "Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description";

    private readonly string _tempDir;

    public ValidateCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ips-validate-cli-tests-{Guid.NewGuid():N}");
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
    public async Task ValidateValidManifestJsonReturnsExitZeroAndNeverConnects()
    {
        WriteFile("tags.csv", string.Join('\n', CsvHeader, "ModbusTCP,HR:10,Temp,RO,UINT16,ABCD,0.1,0,C,1,OnChange,0,0,1000,Temperature"));
        var manifestPath = WriteFile("session.jsonc", """
            // comment
            {
              "schema_version": "1.0",
              "session_name": "Validate_OK",
              "target_servers": [
                {
                  "enabled": true,
                  "name": "PLC1",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.20",
                  "server_protocol_address_id": 1,
                  "tag_mapping_csv": "tags.csv",
                }
              ]
            }
            """);

        var connector = new ThrowingConnector();
        var (exitCode, stdout, stderr) = await InvokeAsync(["validate", "--manifest", manifestPath, "--format", "json"], connector);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(0, connector.CallCount);
        Assert.Equal(string.Empty, stderr);

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("valid").GetBoolean());
        Assert.Equal(Path.GetFullPath(manifestPath), root.GetProperty("manifest").GetString());
        Assert.Equal(1, root.GetProperty("target_servers_enabled").GetInt32());
        Assert.Equal(1, root.GetProperty("tags_loaded").GetInt32());
        Assert.Equal(0, root.GetProperty("errors").GetArrayLength());
    }

    [Fact]
    public async Task ValidateInvalidManifestAndCsvCollectsAllErrorsInJsonWithExitTwo()
    {
        var csvPath = WriteFile("bad.csv", string.Join(
            '\n',
            CsvHeader,
            "ModbusTCP,IR:1,BadAccess,RW,UINT16,ABCD,0,0,/,1,OnChange,NA,NA,NA,bad1",
            "ModbusTCP,HR:2,BadPoll,RO,UINT16,ABCD,1,0,/,0,OnChange,NA,NA,NA,bad2"));
        var manifestPath = WriteFile("bad.jsonc", """
            {
              "schema_version": "1.0",
              "session_name": "Validate_Bad",
              "unknown_key": true,
              "target_servers": [
                {
                  "enabled": true,
                  "name": "PLC1",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.20",
                  "server_protocol_address_id": 1,
                  "tag_mapping_csv": "bad.csv"
                }
              ]
            }
            """);

        var connector = new ThrowingConnector();
        var (exitCode, stdout, stderr) = await InvokeAsync(["validate", "--manifest", manifestPath, "--format", "json"], connector);

        Assert.Equal(ExitCodes.ValidationError, exitCode);
        Assert.Equal(0, connector.CallCount);
        Assert.Equal(string.Empty, stderr);

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("valid").GetBoolean());
        Assert.Equal(Path.GetFullPath(manifestPath), root.GetProperty("manifest").GetString());

        var errors = root.GetProperty("errors").EnumerateArray().ToList();
        Assert.True(errors.Count >= 4);
        Assert.Contains(errors, e => e.GetProperty("file").GetString() == Path.GetFullPath(manifestPath)
            && e.GetProperty("column").GetString() == "unknown_key");
        Assert.Contains(errors, e => e.GetProperty("file").GetString() == Path.GetFullPath(csvPath)
            && e.GetProperty("line").GetInt32() == 2
            && e.GetProperty("column").GetString() == "Access"
            && e.GetProperty("value").GetString() == "RW");
        Assert.Contains(errors, e => e.GetProperty("file").GetString() == Path.GetFullPath(csvPath)
            && e.GetProperty("line").GetInt32() == 2
            && e.GetProperty("column").GetString() == "ScaleMultiplier"
            && e.GetProperty("value").GetString() == "0");
        Assert.Contains(errors, e => e.GetProperty("file").GetString() == Path.GetFullPath(csvPath)
            && e.GetProperty("line").GetInt32() == 3
            && e.GetProperty("column").GetString() == "PollMultiplier"
            && e.GetProperty("value").GetString() == "0");
    }

    [Fact]
    public async Task ValidateTableOutputStripsAnsiForValidAndInvalidManifests()
    {
        WriteFile("tags.csv", string.Join('\n', CsvHeader, "ModbusTCP,HR:1,A,RO,UINT16,ABCD,1,0,/,1,OnChange,NA,NA,NA,a"));
        var validPath = WriteFile("ok.jsonc", """
            {
              "schema_version": "1.0",
              "session_name": "TblOk",
              "target_servers": [
                {
                  "enabled": true,
                  "name": "PLC1",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.20",
                  "server_protocol_address_id": 1,
                  "tag_mapping_csv": "tags.csv"
                }
              ]
            }
            """);

        var (okCode, okOut, _) = await InvokeAsync(["validate", "--manifest", validPath, "--format", "table", "--no-color"], new ThrowingConnector());
        Assert.Equal(ExitCodes.Success, okCode);
        Assert.DoesNotContain("\x1b[", okOut, StringComparison.Ordinal);
        Assert.Contains("VALID", okOut, StringComparison.Ordinal);

        var badPath = WriteFile("bad_tbl.jsonc", """{"schema_version":"9.9","session_name":"X","target_servers":[]}""");
        var (badCode, badOut, _) = await InvokeAsync(["validate", "--manifest", badPath, "--format", "table", "--no-color"], new ThrowingConnector());
        Assert.Equal(ExitCodes.ValidationError, badCode);
        Assert.DoesNotContain("\x1b[", badOut, StringComparison.Ordinal);
        Assert.Contains("schema_version", badOut, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidateMissingManifestFileAndMissingOptionExitTwo()
    {
        var missingPath = Path.Combine(_tempDir, "nope.jsonc");
        var (fileCode, fileOut, _) = await InvokeAsync(["validate", "--manifest", missingPath, "--format", "json"], new ThrowingConnector());
        Assert.Equal(ExitCodes.ValidationError, fileCode);
        using var doc = JsonDocument.Parse(fileOut);
        Assert.False(doc.RootElement.GetProperty("valid").GetBoolean());
        Assert.Single(doc.RootElement.GetProperty("errors").EnumerateArray());

        var (optCode, _, optErr) = await InvokeAsync(["validate"], new ThrowingConnector());
        Assert.Equal(ExitCodes.ValidationError, optCode);
        Assert.Contains("--manifest", optErr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidateBatchJsonPopulatesBatchAndStepsValidatedWithoutConnecting()
    {
        WriteFile("tags.csv", string.Join('\n', CsvHeader, "ModbusTCP,HR:10,Temp,RO,UINT16,ABCD,0.1,0,C,1,OnChange,0,0,1000,Temperature"));
        var manifestPath = WriteFile("session.jsonc", """
            {
              "schema_version": "1.0",
              "session_name": "ValidateBatch",
              "target_servers": [
                {
                  "enabled": true,
                  "name": "PLC1",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.20",
                  "server_protocol_address_id": 1,
                  "tag_mapping_csv": "tags.csv"
                }
              ]
            }
            """);
        var batchPath = WriteFile("plan.jsonc", """
            {
              "schema_version": "1.0",
              "manifest": "session.jsonc",
              "steps": [
                { "op": "read", "tag": "Temp" },
                { "op": "assert", "tag": "Temp", "condition": "gt", "expected": 0 }
              ]
            }
            """);

        var connector = new ThrowingConnector();
        var (exitCode, stdout, stderr) = await InvokeAsync(["validate", "--batch", batchPath, "--format", "json"], connector);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(0, connector.CallCount);
        Assert.Equal(string.Empty, stderr);

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("valid").GetBoolean());
        Assert.Equal(Path.GetFullPath(manifestPath), root.GetProperty("manifest").GetString());
        Assert.Equal(Path.GetFullPath(batchPath), root.GetProperty("batch").GetString());
        Assert.Equal(2, root.GetProperty("steps_validated").GetInt32());
        Assert.Equal(1, root.GetProperty("target_servers_enabled").GetInt32());
        Assert.Equal(1, root.GetProperty("tags_loaded").GetInt32());
        Assert.Equal(0, root.GetProperty("errors").GetArrayLength());
    }

    [Fact]
    public async Task ValidateBatchWithManifestOverrideAndErrorsExitsTwoAndPopulatesJson()
    {
        WriteFile("tags.csv", string.Join('\n', CsvHeader, "ModbusTCP,HR:10,Temp,RO,UINT16,ABCD,0.1,0,C,1,OnChange,0,0,1000,Temperature"));
        var manifestPath = WriteFile("override.jsonc", """
            {
              "schema_version": "1.0",
              "session_name": "ValidateBatchOverride",
              "target_servers": [
                {
                  "enabled": true,
                  "name": "PLC1",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.20",
                  "server_protocol_address_id": 1,
                  "tag_mapping_csv": "tags.csv"
                }
              ]
            }
            """);
        var batchPath = WriteFile("invalid_batch.jsonc", """
            {
              "schema_version": "1.0",
              "manifest": "missing.jsonc",
              "steps": [
                { "op": "write", "tag": "Temp", "value": 5 },
                { "op": "assert", "tag": "NoSuchTag", "condition": "eq", "expected": 1 }
              ]
            }
            """);

        var connector = new ThrowingConnector();
        var (exitCode, stdout, stderr) = await InvokeAsync(
            ["validate", "--batch", batchPath, "--manifest", manifestPath, "--format", "json"],
            connector);

        Assert.Equal(ExitCodes.ValidationError, exitCode);
        Assert.Equal(0, connector.CallCount);
        Assert.Equal(string.Empty, stderr);

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("valid").GetBoolean());
        Assert.Equal(Path.GetFullPath(manifestPath), root.GetProperty("manifest").GetString());
        Assert.Equal(Path.GetFullPath(batchPath), root.GetProperty("batch").GetString());
        Assert.Equal(2, root.GetProperty("steps_validated").GetInt32());
        Assert.True(root.GetProperty("errors").GetArrayLength() >= 2);
    }

    private string WriteFile(string relativePath, string content)
    {
        var fullPath = Path.Combine(_tempDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
        return fullPath;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> InvokeAsync(string[] args, ITcpStreamConnector connector)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(connector, new FakeTimeProvider(), IsOutputRedirected: true, NoColorEnv: null);
        var exitCode = await CliApplication.RunAsync(args, stdout, stderr, runtime);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    private sealed class ThrowingConnector : ITcpStreamConnector
    {
        public int CallCount { get; private set; }

        public Task<ITcpConnection> ConnectAsync(TcpConnectionOptions options, CancellationToken cancellationToken)
        {
            CallCount++;
            throw new InvalidOperationException("validate must never initiate network connections.");
        }
    }
}
