using System.Net;
using System.Text.Json;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Configuration;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class SessionManifestLoaderTests : IDisposable
{
    private const string CsvHeader =
        "Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description";

    private readonly string _tempDir;

    public SessionManifestLoaderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ips-manifest-tests-{Guid.NewGuid():N}");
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
    public void LoadSupportsJsoncCommentsTrailingCommasExtensionAgnosticAndThreeTierInheritance()
    {
        var csvPath = WriteCsv("sub/tags.csv", "ModbusTCP,HR:100,Volts,RO,UINT16,ABCD,0.1,0,V,1,OnChange,0,0,1000,Voltage");
        Assert.True(File.Exists(csvPath));

        var manifestPath = Path.Combine(_tempDir, "session.txt"); // extension-agnostic
        var jsonc = """
            // Line comment at top
            {
              "schema_version": "1.0",
              "session_name": "  FAT_Feeder_1  ",
              /* Block comment
                 spanning lines */
              "file_logging": true,
              "file_logging_max_file_size_mb": 20,
              "file_logging_max_files": 5,
              "defaults": {
                "client_ip": "10.0.1.5",
                "client_port": 21001,
                "server_port": 802,
                "poll_period_ms": 500,
                "poll_timeout_ms": 1500, // poll_timeout_ms > poll_period_ms is explicitly allowed
                "poll_retries": 2,
                "connect_timeout_ms": 4000,
                "reconnect_delay_ms": 2000,
                "inter_frame_delay_ms": 15,
                "coalesce_max_gap": 4,
                "max_registers_per_read": 100,
                "max_coils_per_read": 500,
                "read_only": true,
                "force_multiple_writes": true,
                "enable_tag_history": false,
                "share_connection": false,
              },
              "target_servers": [
                {
                  "enabled": true,
                  "name": "Server_A",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.20",
                  "server_protocol_address_id": 7,
                  "client_ip": null, // explicit null overrides defaults
                  "client_port": null, // explicit null overrides defaults
                  "read_only": false,
                  "tag_prefix": "F1_",
                  "tag_mapping_csv": "sub\\tags.csv",
                },
                {
                  "enabled": false,
                  "name": "Disabled_RTU",
                  "protocol": "ModbusRTU",
                  "server_ip": "10.0.1.99",
                  "server_protocol_address_id": 2,
                  "tag_mapping_csv": "does_not_exist.csv",
                },
              ],
            }
            """;
        File.WriteAllText(manifestPath, jsonc);

        var result = SessionManifestLoader.LoadFromFile(manifestPath);

        Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Errors.Select(static e => $"{e.Line}:{e.Column} {e.Message}")));
        Assert.Equal(1, result.EnabledTargetServerCount);
        Assert.Equal(1, result.TagsLoadedCount);

        var manifest = result.Manifest!;
        Assert.Equal("FAT_Feeder_1", manifest.SessionName);
        Assert.True(manifest.FileLogging);
        Assert.Equal(20, manifest.FileLoggingMaxFileSizeMb);
        Assert.Equal(5, manifest.FileLoggingMaxFiles);
        Assert.Equal(2, manifest.TargetServers.Count);
        Assert.Single(manifest.EnabledTargetServers);

        var serverA = manifest.EnabledTargetServers[0];
        Assert.Null(serverA.ClientIp);
        Assert.Null(serverA.ClientPort);
        Assert.Equal(802, serverA.ServerPort);
        Assert.Equal(500, serverA.PollPeriodMs);
        Assert.Equal(1500, serverA.PollTimeoutMs);
        Assert.Equal(2, serverA.PollRetries);
        Assert.Equal(4000, serverA.ConnectTimeoutMs);
        Assert.Equal(2000, serverA.ReconnectDelayMs);
        Assert.Equal(15, serverA.InterFrameDelayMs);
        Assert.Equal(4, serverA.CoalesceMaxGap);
        Assert.Equal(100, serverA.MaxRegistersPerRead);
        Assert.Equal(500, serverA.MaxCoilsPerRead);
        Assert.False(serverA.ReadOnly);
        Assert.True(serverA.ForceMultipleWrites);
        Assert.False(serverA.EnableTagHistory);
        Assert.Equal(Path.GetFullPath(csvPath), serverA.ResolvedTagMappingCsvPath);

        var disabled = manifest.TargetServers[1];
        Assert.False(disabled.Enabled);
        Assert.Equal(IPAddress.Parse("10.0.1.5"), disabled.ClientIp);
        Assert.Equal(21001, disabled.ClientPort);

        Assert.True(manifest.TryFindTag("f1_volts", out var tag));
        Assert.Equal("F1_Volts", tag!.TagName);
        Assert.Equal("Volts", tag.Definition.BaseTagName);
    }

    [Fact]
    public void CanonicalJsonAndSha256StayStableAcrossCommentsWhitespaceTrailingCommasAndLineEndings()
    {
        WriteCsv("tags.csv", "ModbusTCP,HR:1,A,RO,UINT16,ABCD,1,0,/,1,OnChange,NA,NA,NA,desc");
        var manifestPath = Path.Combine(_tempDir, "m.jsonc");

        var compact = "{\"schema_version\":\"1.0\",\"session_name\":\"S1\",\"target_servers\":[{\"enabled\":true,\"name\":\"T1\",\"protocol\":\"ModbusTCP\",\"server_ip\":\"10.0.1.20\",\"server_protocol_address_id\":1,\"tag_mapping_csv\":\"tags.csv\"}]}";
        var formattedWithComments = """
            // top comment
            {
              "schema_version": "1.0",
              /* inline comment */
              "session_name": "S1",
              "target_servers": [
                {
                  "enabled": true,
                  "name": "T1",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.20",
                  "server_protocol_address_id": 1,
                  "tag_mapping_csv": "tags.csv", // trailing comma
                },
              ],
            }
            """.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);

        var changed = compact.Replace("\"S1\"", "\"S2\"", StringComparison.Ordinal);

        var r1 = SessionManifestLoader.LoadFromJsonc(compact, manifestPath);
        var r2 = SessionManifestLoader.LoadFromJsonc(formattedWithComments, manifestPath);
        var r3 = SessionManifestLoader.LoadFromJsonc(changed, manifestPath);

        Assert.True(r1.IsValid);
        Assert.True(r2.IsValid);
        Assert.True(r3.IsValid);

        Assert.Equal(compact, r1.Manifest!.CanonicalJson);
        Assert.Equal(r1.Manifest.CanonicalJson, r2.Manifest!.CanonicalJson);
        Assert.Equal(r1.Manifest.ManifestSha256, r2.Manifest.ManifestSha256);
        Assert.Equal(64, r1.Manifest.ManifestSha256.Length);
        Assert.NotEqual(r1.Manifest.ManifestSha256, r3.Manifest!.ManifestSha256);
    }

    [Fact]
    public void DisabledServerStillValidatesTypesBoundsUnknownPropsAndUniqueName()
    {
        WriteCsv("tags.csv", "ModbusTCP,HR:1,A,RO,UINT16,ABCD,1,0,/,1,OnChange,NA,NA,NA,desc");
        var manifestPath = Path.Combine(_tempDir, "disabled.jsonc");
        var jsonc = """
            {
              "schema_version": "1.0",
              "session_name": "S1",
              "target_servers": [
                {
                  "enabled": true,
                  "name": "Relay",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.20",
                  "server_protocol_address_id": 1,
                  "tag_mapping_csv": "tags.csv"
                },
                {
                  "enabled": false,
                  "name": "relay",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.21",
                  "server_port": 70000,
                  "server_protocol_address_id": 2,
                  "unknown_flag": true,
                  "tag_mapping_csv": "missing.csv"
                }
              ]
            }
            """;

        var result = SessionManifestLoader.LoadFromJsonc(jsonc, manifestPath);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, static e => e.Column == "name" && e.Value == "relay");
        Assert.Contains(result.Errors, static e => e.Column == "server_port" && e.Value == "70000");
        Assert.Contains(result.Errors, static e => e.Column == "unknown_flag");
        Assert.DoesNotContain(result.Errors, static e => e.Message.Contains("missing.csv", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CollectsRootDefaultsAndServerValidationErrors()
    {
        var manifestPath = Path.Combine(_tempDir, "bad.jsonc");
        var jsonc = """
            {
              "schema_version": "2.0",
              "session_name": "   ",
              "file_logging_max_file_size_mb": 0,
              "file_logging_max_files": -1,
              "bogus_root": 123,
              "defaults": {
                "file_logging": true,
                "client_ip": "12345",
                "client_port": 0,
                "max_registers_per_read": 126,
                "max_coils_per_read": 2001,
                "unknown_default": "x"
              },
              "target_servers": [
                {
                  "enabled": false,
                  "name": "Off",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.20",
                  "server_protocol_address_id": 300,
                  "client_ip": "not-an-ip.local",
                  "tag_prefix": "Bad Prefix",
                  "poll_period_ms": 0,
                  "poll_timeout_ms": 0,
                  "poll_retries": -1,
                  "connect_timeout_ms": 0,
                  "reconnect_delay_ms": -1,
                  "inter_frame_delay_ms": -1,
                  "coalesce_max_gap": -1,
                  "file_logging_max_files": 2,
                  "tag_mapping_csv": "tags.csv"
                }
              ]
            }
            """;

        var result = SessionManifestLoader.LoadFromJsonc(jsonc, manifestPath);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, static e => e.Column == "schema_version");
        Assert.Contains(result.Errors, static e => e.Column == "session_name");
        Assert.Contains(result.Errors, static e => e.Column == "file_logging_max_file_size_mb");
        Assert.Contains(result.Errors, static e => e.Column == "file_logging_max_files");
        Assert.Contains(result.Errors, static e => e.Column == "bogus_root");
        Assert.Contains(result.Errors, static e => e.Column == "file_logging" && e.Message.Contains("session", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, static e => e.Column == "client_ip" && e.Value == "12345");
        Assert.Contains(result.Errors, static e => e.Column == "client_port");
        Assert.Contains(result.Errors, static e => e.Column == "max_registers_per_read");
        Assert.Contains(result.Errors, static e => e.Column == "max_coils_per_read");
        Assert.Contains(result.Errors, static e => e.Column == "unknown_default");
        Assert.Contains(result.Errors, static e => e.Column == "server_protocol_address_id");
        Assert.Contains(result.Errors, static e => e.Column == "client_ip" && e.Value == "not-an-ip.local");
        Assert.Contains(result.Errors, static e => e.Column == "tag_prefix");
        Assert.Contains(result.Errors, static e => e.Column == "poll_period_ms");
        Assert.Contains(result.Errors, static e => e.Column == "poll_timeout_ms");
        Assert.Contains(result.Errors, static e => e.Column == "poll_retries");
        Assert.Contains(result.Errors, static e => e.Column == "connect_timeout_ms");
        Assert.Contains(result.Errors, static e => e.Column == "reconnect_delay_ms");
        Assert.Contains(result.Errors, static e => e.Column == "inter_frame_delay_ms");
        Assert.Contains(result.Errors, static e => e.Column == "coalesce_max_gap");
        Assert.Contains(result.Errors, static e => e.Column == "file_logging_max_files" && e.Message.Contains("session", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, static e => e.Column == "target_servers" && e.Message.Contains("enabled", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CrossServerValidationEnforcesTagUniquenessPinnedPortShareConnectionAndSupportedProtocol()
    {
        WriteCsv("a.csv", "ModbusTCP,HR:1,Shared_Tag,RO,UINT16,ABCD,1,0,/,1,OnChange,NA,NA,NA,a");
        WriteCsv("b.csv", "ModbusTCP,HR:2,shared_tag,RO,UINT16,ABCD,1,0,/,1,OnChange,NA,NA,NA,b");
        WriteCsv("rtu.csv", "ModbusRTU,HR:1,Rtu_Tag,RO,UINT16,ABCD,1,0,/,1,OnChange,NA,NA,NA,rtu");

        var manifestPath = Path.Combine(_tempDir, "cross.jsonc");
        var jsonc = """
            {
              "schema_version": "1.0",
              "session_name": "Cross",
              "target_servers": [
                {
                  "enabled": true,
                  "name": "Unshared1",
                  "protocol": "ModbusTCP",
                  "client_ip": "10.0.1.5",
                  "client_port": 21000,
                  "server_ip": "10.0.1.20",
                  "server_protocol_address_id": 1,
                  "tag_mapping_csv": "a.csv"
                },
                {
                  "enabled": true,
                  "name": "Unshared2",
                  "protocol": "ModbusTCP",
                  "client_ip": "10.0.1.5",
                  "client_port": 21000,
                  "server_ip": "10.0.1.20",
                  "server_protocol_address_id": 2,
                  "tag_mapping_csv": "b.csv"
                },
                {
                  "enabled": true,
                  "name": "RtuEnabled",
                  "protocol": "ModbusRTU",
                  "server_ip": "10.0.1.30",
                  "server_protocol_address_id": 3,
                  "tag_mapping_csv": "rtu.csv"
                }
              ]
            }
            """;

        var result = SessionManifestLoader.LoadFromJsonc(jsonc, manifestPath);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, static e => e.Message.Contains("shared_tag", StringComparison.OrdinalIgnoreCase) && e.Message.Contains("unique", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, static e => e.Column == "client_port" && e.Message.Contains("share_connection", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, static e => e.Column == "protocol" && e.Message.Contains("not yet supported", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ShareConnectionGroupAllowsValidDistinctUnitIdsAndRejectsMismatchedSettingsOrDuplicateUnitId()
    {
        WriteCsv("g1.csv", "ModbusTCP,HR:1,T1,RO,UINT16,ABCD,1,0,/,1,OnChange,NA,NA,NA,1");
        WriteCsv("g2.csv", "ModbusTCP,HR:1,T2,RO,UINT16,ABCD,1,0,/,1,OnChange,NA,NA,NA,2");
        var manifestPath = Path.Combine(_tempDir, "share.jsonc");

        var validJsonc = """
            {
              "schema_version": "1.0",
              "session_name": "ShareOk",
              "target_servers": [
                {
                  "enabled": true,
                  "name": "Gw1",
                  "protocol": "ModbusTCP",
                  "share_connection": true,
                  "client_port": 22000,
                  "server_ip": "10.0.1.50",
                  "server_protocol_address_id": 1,
                  "connect_timeout_ms": 2000,
                  "reconnect_delay_ms": 1000,
                  "inter_frame_delay_ms": 25,
                  "tag_mapping_csv": "g1.csv"
                },
                {
                  "enabled": true,
                  "name": "Gw2",
                  "protocol": "ModbusTCP",
                  "share_connection": true,
                  "client_port": 22000,
                  "server_ip": "10.0.1.50",
                  "server_protocol_address_id": 2,
                  "connect_timeout_ms": 2000,
                  "reconnect_delay_ms": 1000,
                  "inter_frame_delay_ms": 25,
                  "tag_mapping_csv": "g2.csv"
                }
              ]
            }
            """;

        var ok = SessionManifestLoader.LoadFromJsonc(validJsonc, manifestPath);
        Assert.True(ok.IsValid, string.Join("; ", ok.Errors.Select(static e => e.Message)));

        var badJsonc = validJsonc
            .Replace("\"server_protocol_address_id\": 2", "\"server_protocol_address_id\": 1", StringComparison.Ordinal)
            .Replace("\"connect_timeout_ms\": 2000,\n      \"reconnect_delay_ms\": 1000,\n      \"inter_frame_delay_ms\": 25,\n      \"tag_mapping_csv\": \"g2.csv\"", "\"connect_timeout_ms\": 3000,\n      \"reconnect_delay_ms\": 4000,\n      \"inter_frame_delay_ms\": 50,\n      \"tag_mapping_csv\": \"g2.csv\"", StringComparison.Ordinal);

        var bad = SessionManifestLoader.LoadFromJsonc(badJsonc, manifestPath);
        Assert.False(bad.IsValid);
        Assert.Contains(bad.Errors, static e => e.Column == "server_protocol_address_id");
        Assert.Contains(bad.Errors, static e => e.Column == "connect_timeout_ms");
        Assert.Contains(bad.Errors, static e => e.Column == "reconnect_delay_ms");
        Assert.Contains(bad.Errors, static e => e.Column == "inter_frame_delay_ms");
    }

    [Fact]
    public void SharedJsoncSerializerOptionsSkipCommentsAllowTrailingCommasAndDisallowUnmappedMembers()
    {
        var options = IpsJsoncOptions.CreateSerializerOptions();
        var validJsonc = """
            // line comment
            {
              /* block comment */
              "schema_version": "1.0",
            }
            """;

        var parsed = JsonSerializer.Deserialize<SampleJsoncDto>(validJsonc, options);
        Assert.NotNull(parsed);
        Assert.Equal("1.0", parsed.SchemaVersion);

        var unknownJsonc = """{"schema_version":"1.0","extra":true}""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SampleJsoncDto>(unknownJsonc, options));
    }

    [Fact]
    public void DuplicateServerNamePreservesFirstEntryLineForCrossServerErrors()
    {
        WriteCsv("rtu.csv", "ModbusRTU,HR:1,T1,RO,UINT16,ABCD,1,0,/,1,OnChange,NA,NA,NA,1");
        WriteCsv("tcp.csv", "ModbusTCP,HR:1,T2,RO,UINT16,ABCD,1,0,/,1,OnChange,NA,NA,NA,2");
        var manifestPath = Path.Combine(_tempDir, "dup_lines.jsonc");
        var jsonc = """
            {
              "schema_version": "1.0",
              "session_name": "DupLines",
              "target_servers": [
                {
                  "enabled": true,
                  "name": "SameName",
                  "protocol": "ModbusRTU",
                  "server_ip": "10.0.1.20",
                  "server_protocol_address_id": 1,
                  "tag_mapping_csv": "rtu.csv"
                },
                {
                  "enabled": true,
                  "name": "samename",
                  "protocol": "ModbusTCP",
                  "server_ip": "10.0.1.21",
                  "server_protocol_address_id": 2,
                  "tag_mapping_csv": "tcp.csv"
                }
              ]
            }
            """;

        var result = SessionManifestLoader.LoadFromJsonc(jsonc, manifestPath);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, static e => e.Column == "protocol" && e.Line == 7);
        Assert.Contains(result.Errors, static e => e.Column == "name" && e.Line == 15);
    }

    private sealed record SampleJsoncDto(string SchemaVersion);

    private string WriteCsv(string relativePath, params string[] rows)
    {
        var fullPath = Path.Combine(_tempDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, string.Join('\n', [CsvHeader, .. rows]));
        return fullPath;
    }
}
