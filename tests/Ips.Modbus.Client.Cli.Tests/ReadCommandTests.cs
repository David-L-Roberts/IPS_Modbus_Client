using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Ips.Modbus.Client.Cli;
using Ips.Modbus.Protocol;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Cli.Tests;

public sealed class ReadCommandTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 20, 13, 30, 0, TimeSpan.Zero);

    [Fact]
    public void CliAssemblyNameAndInformationalVersionMatchContract()
    {
        var assembly = typeof(CliApplication).Assembly;
        Assert.Equal("ipsModbusClient", assembly.GetName().Name);

        var infoVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        Assert.NotNull(infoVersion);
        Assert.StartsWith("0.1.0+", infoVersion, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadJsonEnvelopeFormatsMultiElementFloat32WithCanonicalSnakeCaseKeys()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[100] = 0x42F6;
        server.HoldingRegisters[101] = 0xE666;
        server.HoldingRegisters[102] = 0x7FC0; // NaN
        server.HoldingRegisters[103] = 0x0000;

        var (exitCode, stdout, stderr) = await InvokeAsync(
            ["read", "--host", "10.0.1.20", "--fc", "3", "--addr", "100", "--count", "4", "--type", "float32", "--format", "json", "--read-only"],
            server,
            time);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(string.Empty, stderr);

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.Equal("2026-12-20T13:30:00.000Z", root.GetProperty("timestamp").GetString());
        Assert.Equal("10.0.1.20:502", root.GetProperty("target").GetString());
        Assert.Equal(1, root.GetProperty("unit_id").GetInt32());
        Assert.Equal("0x03", root.GetProperty("function_code").GetString());

        var items = root.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());

        var first = items[0];
        Assert.Equal("HR:100", first.GetProperty("address").GetString());
        Assert.Equal("FLOAT32", first.GetProperty("data_type").GetString());
        Assert.Equal("0x42F6 0xE666", first.GetProperty("raw_hex").GetString());
        Assert.Equal(123.45d, first.GetProperty("value").GetDouble(), precision: 2);
        Assert.Equal("Good", first.GetProperty("quality").GetString());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("session_id").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("tag").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("units").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("quality_detail").ValueKind);

        var second = items[1];
        Assert.Equal("HR:102", second.GetProperty("address").GetString());
        Assert.Equal("NaN", second.GetProperty("value").GetString());
    }

    [Fact]
    public async Task ReadNdjsonAndCsvEmitCanonicalSchemasWithScalingAndBitRawHex()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[10] = 0x0002; // bit 1 set
        server.HoldingRegisters[20] = 235;
        server.Coils[5] = true;

        var (bitExit, bitOut, bitErr) = await InvokeAsync(
            ["read", "--host", "10.0.1.20", "--address", "HR:10.1", "--format", "ndjson"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, bitExit);
        Assert.Equal(string.Empty, bitErr);
        using (var doc = JsonDocument.Parse(bitOut.Trim()))
        {
            Assert.Equal("HR:10.1", doc.RootElement.GetProperty("address").GetString());
            Assert.Equal("0x0002", doc.RootElement.GetProperty("raw_hex").GetString());
            Assert.True(doc.RootElement.GetProperty("value").GetBoolean());
        }

        var (csvExit, csvOut, csvErr) = await InvokeAsync(
            ["read", "--host", "10.0.1.20", "--address", "HR:20", "--type", "uint16", "--scale-mult", "0.1", "--scale-offset", "0.5", "--format", "csv"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, csvExit);
        Assert.Equal(string.Empty, csvErr);
        var lines = csvOut.Trim().Split('\n', StringSplitOptions.TrimEntries);
        Assert.Equal(2, lines.Length);
        Assert.Equal("timestamp,session_id,target,unit_id,tag,address,data_type,raw_hex,value,units,quality,quality_detail", lines[0]);
        Assert.Equal("2026-12-20T13:30:00.000Z,,10.0.1.20:502,1,,HR:20,UINT16,0x00EB,24.0,,Good,", lines[1]);

        var (coilExit, coilOut, _) = await InvokeAsync(
            ["read", "--host", "10.0.1.20", "--address", "COIL:5", "--format", "json"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, coilExit);
        using (var doc = JsonDocument.Parse(coilOut))
        {
            var item = doc.RootElement.GetProperty("items")[0];
            Assert.Equal("0x01", item.GetProperty("raw_hex").GetString());
            Assert.True(item.GetProperty("value").GetBoolean());
        }
    }

    [Theory]
    [InlineData(true, false, null)]
    [InlineData(false, true, null)]
    [InlineData(false, false, "1")]
    public async Task TableFormatStripsAnsiWhenRedirectedOrNoColorIsSet(bool isRedirected, bool noColorFlag, string? noColorEnv)
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.InputRegisters[0] = 0x00FF;

        List<string> args = ["read", "--host", "10.0.1.20", "--address", "IR:0", "--type", "hex16", "--format", "table"];
        if (noColorFlag)
        {
            args.Add("--no-color");
        }

        var (exitCode, stdout, stderr) = await InvokeAsync(args.ToArray(), server, time, isRedirected, noColorEnv);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(string.Empty, stderr);
        Assert.DoesNotContain("\u001b[", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("╭", stdout, StringComparison.Ordinal);
        Assert.Contains("IR:0", stdout, StringComparison.Ordinal);
        Assert.Contains("0x00FF", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HexDumpAndVerboseWriteExclusivelyToStderrIncludingNoneAndPartialRx()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[100] = 0x42F6;
        server.HoldingRegisters[101] = 0xE666;

        var (okExit, okOut, okErr) = await InvokeAsync(
            ["read", "--host", "10.0.1.20", "--address", "HR:100", "--count", "2", "--type", "float32", "--format", "csv", "--hex-dump", "-v"],
            server,
            time);

        Assert.Equal(ExitCodes.Success, okExit);
        Assert.DoesNotContain(" TX ", okOut, StringComparison.Ordinal);
        Assert.DoesNotContain("[DBG]", okOut, StringComparison.Ordinal);
        Assert.Contains("TX target=10.0.1.20:502 tid=0x0001 uid=1 fc=0x03 len=12: 00 01 00 00 00 06 01 03 00 64 00 02", okErr, StringComparison.Ordinal);
        Assert.Contains("RX target=10.0.1.20:502 tid=0x0001 uid=1 fc=0x03 len=13 rtt=", okErr, StringComparison.Ordinal);
        Assert.Contains("00 01 00 00 00 07 01 03 04 42 F6 E6 66", okErr, StringComparison.Ordinal);
        Assert.Contains("[DBG]", okErr, StringComparison.Ordinal);

        // Zero bytes received before EOF -> <none>
        server.EnqueueResponse(ScriptedServerResponse.PartialThenEof([]));
        var (eofExit, eofOut, eofErr) = await InvokeAsync(
            ["read", "--host", "10.0.1.20", "--address", "HR:0", "--hex-dump"],
            server,
            time);
        Assert.Equal(ExitCodes.TransportError, eofExit);
        Assert.Equal(string.Empty, eofOut);
        Assert.Contains("len=0 rtt=", eofErr, StringComparison.Ordinal);
        Assert.Contains(": <none>", eofErr, StringComparison.Ordinal);

        // Partial bytes received before EOF -> retained in hex dump
        server.EnqueueResponse(ScriptedServerResponse.PartialThenEof([0x00, 0x01, 0x00]));
        var (partialExit, _, partialErr) = await InvokeAsync(
            ["read", "--host", "10.0.1.20", "--address", "HR:0", "--hex-dump"],
            server,
            time);
        Assert.Equal(ExitCodes.TransportError, partialExit);
        Assert.Contains("len=3 rtt=", partialErr, StringComparison.Ordinal);
        Assert.Contains(": 00 01 00", partialErr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("read", "--host", "10.0.1.20", "--fc", "3", "--addr", "10", "--count", "3", "--type", "float32")] // count not multiple of width
    [InlineData("read", "--host", "10.0.1.20", "--address", "HR:10.1", "--endian", "BADC")] // byte swap disallowed on .bit
    [InlineData("read", "--host", "10.0.1.20", "--address", "HR:10", "--fc", "3", "--addr", "10")] // mutually exclusive
    [InlineData("read", "--host", "10.0.1.20", "--address", "HR:10", "--client-ip", "not-an-ip")] // invalid client-ip
    [InlineData("read", "--host", "10.0.1.20", "--address", "HR:10", "--type", "hex16", "--scale-mult", "2")] // non-identity scale on hex16
    [InlineData("read", "--host", "10.0.1.20", "--unknown-flag")] // System.CommandLine parse error
    public async Task ValidationErrorsReturnExitCode2WithEmptyStdout(params string[] args)
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        var (exitCode, stdout, stderr) = await InvokeAsync(args, server, time);

        Assert.Equal(ExitCodes.ValidationError, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.False(string.IsNullOrWhiteSpace(stderr));
    }

    [Fact]
    public async Task ExitCodes3And4And1And130MapCorrectly()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        // Exit 3: connect failure (and verify --verbose prints tid=<none> and --hex-dump skips pre-TX frames)
        server.EnqueueConnectFailure(new SocketException((int)SocketError.ConnectionRefused));
        var (connExit, connOut, connErr) = await InvokeAsync(["read", "--host", "10.0.1.20", "--address", "HR:0", "-v", "--hex-dump"], server, time);
        Assert.Equal(ExitCodes.TransportError, connExit);
        Assert.Equal(string.Empty, connOut);
        Assert.Contains("tid=<none>", connErr, StringComparison.Ordinal);
        Assert.DoesNotContain("TX target=", connErr, StringComparison.Ordinal);

        // Exit 4: Modbus exception
        server.EnqueueResponse(ScriptedServerResponse.ModbusException((byte)ModbusExceptionCode.IllegalDataAddress));
        var (excExit, _, excErr) = await InvokeAsync(["read", "--host", "10.0.1.20", "--address", "HR:0"], server, time);
        Assert.Equal(ExitCodes.ProtocolError, excExit);
        Assert.Contains("0x02 (IllegalDataAddress)", excErr, StringComparison.Ordinal);

        // Exit 4: MBAP protocol error
        server.EnqueueResponse(ScriptedServerResponse.Raw([0x00, 0x99, 0x00, 0x00, 0x00, 0x05, 0x01, 0x03, 0x02, 0x00, 0x01]));
        var (protoExit, _, _) = await InvokeAsync(["read", "--host", "10.0.1.20", "--address", "HR:0"], server, time);
        Assert.Equal(ExitCodes.ProtocolError, protoExit);

        // Exit 1: unexpected internal error
        server.EnqueueConnectFailure(new InvalidCastException("boom"));
        var (unexpExit, _, unexpErr) = await InvokeAsync(["read", "--host", "10.0.1.20", "--address", "HR:0"], server, time);
        Assert.Equal(ExitCodes.UnexpectedError, unexpExit);
        Assert.Contains("boom", unexpErr, StringComparison.Ordinal);

        // Exit 130: cancelled token
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var (cancelExit, _, _) = await InvokeAsync(["read", "--host", "10.0.1.20", "--address", "HR:0"], server, time, cancellationToken: cts.Token);
        Assert.Equal(ExitCodes.Interrupted, cancelExit);
    }

    [Fact]
    public async Task ReadHelpDocumentsStderrBehaviorForHexDumpAndVerbose()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        var (exitCode, stdout, _) = await InvokeAsync(["read", "--help"], server, time);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Contains("--hex-dump", stdout, StringComparison.Ordinal);
        Assert.Contains("--verbose", stdout, StringComparison.Ordinal);
        Assert.Contains("stderr", stdout, StringComparison.Ordinal);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> InvokeAsync(
        string[] args,
        ITcpStreamConnector connector,
        TimeProvider timeProvider,
        bool isOutputRedirected = true,
        string? noColorEnv = null,
        CancellationToken cancellationToken = default)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(connector, timeProvider, isOutputRedirected, noColorEnv);

        var exitCode = await CliApplication.RunAsync(args, stdout, stderr, runtime, cancellationToken);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }
}
