using System.Diagnostics;
using System.Text.Json;
using Ips.Modbus.Client.Cli;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Protocol;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Cli.Tests;

public sealed class WriteCommandTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 21, 11, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task WriteSupportsAllFiveFunctionCodesAndEmitsCanonicalJsonEnvelope()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[10] = 0x0000;
        server.HoldingRegisters[20] = 0x0012;

        // FC 0x05 single coil
        var (e05, o05, err05) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--fc", "5", "--addr", "5", "--value", "true", "--yes", "--format", "json"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, e05);
        Assert.Equal(string.Empty, err05);
        Assert.True(server.Coils[5]);
        AssertJsonEnvelope(o05, "0x05", "COIL:5", "0xFF00", true, null, true);

        // FC 0x06 single register
        var (e06, o06, _) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--fc", "6", "--addr", "1", "--value", "1234", "--yes", "--format", "json"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, e06);
        Assert.Equal((ushort)1234, server.HoldingRegisters[1]);
        AssertJsonEnvelope(o06, "0x06", "HR:1", "0x04D2", true, null, true);

        // FC 0x0F multiple coils
        var (e0F, o0F, _) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "COIL:8", "--value", "true", "--value", "false", "--value", "true", "--yes", "--format", "json"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, e0F);
        Assert.True(server.Coils[8]);
        Assert.False(server.Coils[9]);
        Assert.True(server.Coils[10]);
        AssertJsonEnvelope(o0F, "0x0F", "COIL:8", "0x05", true, null, true);

        // FC 0x10 multiple registers
        var (e10, o10, _) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "HR:30", "--type", "uint16", "--value", "100", "--value", "200", "--yes", "--format", "json"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, e10);
        Assert.Equal((ushort)100, server.HoldingRegisters[30]);
        Assert.Equal((ushort)200, server.HoldingRegisters[31]);
        AssertJsonEnvelope(o10, "0x10", "HR:30", "0x0064 0x00C8", true, null, true);

        // FC 0x16 bit write via HR:<addr>.<bit>
        var (eBit, oBit, _) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "HR:10.1", "--value", "true", "--yes", "--format", "json"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, eBit);
        Assert.Equal((ushort)0x0002, server.HoldingRegisters[10]);
        AssertJsonEnvelope(oBit, "0x16", "HR:10.1", "AND=0xFFFD OR=0x0002", true, null, true);

        // FC 0x16 raw mask write
        var (eMask, oMask, _) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--fc", "22", "--addr", "20", "--and-mask", "0x00F2", "--or-mask", "0x0025", "--yes", "--format", "json"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, eMask);
        Assert.Equal((ushort)0x0017, server.HoldingRegisters[20]);
        AssertJsonEnvelope(oMask, "0x16", "HR:20", "AND=0x00F2 OR=0x0025", true, null, true);
    }

    [Fact]
    public async Task ForceMultipleWritesOverridesAutoFcButNotExplicitFc5Fc6OrFc16()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        await InvokeAsync(["write", "--host", "10.0.1.20", "--address", "COIL:1", "--value", "true", "--force-multiple-writes", "--yes"], server, time);
        await InvokeAsync(["write", "--host", "10.0.1.20", "--address", "HR:2", "--value", "42", "--force-multiple-writes", "--yes"], server, time);
        await InvokeAsync(["write", "--host", "10.0.1.20", "--fc", "5", "--addr", "3", "--value", "true", "--force-multiple-writes", "--yes"], server, time);
        await InvokeAsync(["write", "--host", "10.0.1.20", "--fc", "6", "--addr", "4", "--value", "43", "--force-multiple-writes", "--yes"], server, time);
        await InvokeAsync(["write", "--host", "10.0.1.20", "--address", "HR:5.0", "--value", "true", "--force-multiple-writes", "--yes"], server, time);
        await InvokeAsync(["write", "--host", "10.0.1.20", "--fc", "22", "--addr", "6", "--and-mask", "0xFFFE", "--or-mask", "0x0001", "--force-multiple-writes", "--yes"], server, time);

        Assert.Equal(
            [0x0F, 0x10, 0x05, 0x06, 0x16, 0x16],
            server.RecordedRequests.Select(static r => r.FunctionCode).ToArray());
    }

    [Fact]
    public async Task InverseScalingRawBypassAndNegativeValuesWorkEndToEnd()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        // Scaled write: (24.0 - 0.5) / 0.1 = 235
        var (e1, _, _) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "HR:10", "--type", "uint16", "--scale-mult", "0.1", "--scale-offset", "0.5", "--value", "24.0", "--yes"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, e1);
        Assert.Equal((ushort)235, server.HoldingRegisters[10]);

        // --raw bypasses scaling
        var (e2, _, _) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "HR:11", "--type", "uint16", "--scale-mult", "0.1", "--scale-offset", "0.5", "--raw", "--value", "235", "--yes"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, e2);
        Assert.Equal((ushort)235, server.HoldingRegisters[11]);

        // Negative signed integer literal (inline = syntax works cleanly with System.CommandLine)
        var (e3, _, _) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "HR:12", "--type", "int16", "--value=-42", "--yes"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, e3);
        Assert.Equal(unchecked((ushort)(short)-42), server.HoldingRegisters[12]);

        // Also test space-separated negative value
        var (e4, _, _) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "HR:13", "--type", "int16", "--value", "-43", "--yes"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, e4);
        Assert.Equal(unchecked((ushort)(short)-43), server.HoldingRegisters[13]);
    }

    [Theory]
    [InlineData("write", "--host", "10.0.1.20", "--address", "HR:10", "--value", "1", "--read-only")]
    [InlineData("write", "--host", "10.0.1.20", "--address", "IR:10", "--value", "1")]
    [InlineData("write", "--host", "10.0.1.20", "--address", "DI:1", "--value", "true")]
    [InlineData("write", "--host", "10.0.1.20", "--fc", "3", "--addr", "10", "--value", "1")]
    [InlineData("write", "--host", "10.0.1.20", "--address", "HR:10", "--type", "uint16", "--value", "70000")]
    [InlineData("write", "--host", "10.0.1.20", "--address", "HR:10", "--type", "float32", "--value", "NaN")]
    [InlineData("write", "--host", "10.0.1.20", "--address", "COIL:5", "--value", "true", "--scale-mult", "2")]
    [InlineData("write", "--host", "10.0.1.20", "--address", "HR:10.1", "--value", "true", "--scale-offset", "1")]
    [InlineData("write", "--host", "10.0.1.20", "--fc", "22", "--addr", "10", "--and-mask", "0xFFFE", "--or-mask", "0x0001", "--scale-mult", "2")]
    public async Task PreFlightSafetyBlocksBeforePromptingWithZeroWireTrafficAndExit2(params string[] args)
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        var (exitCode, stdout, stderr) = await InvokeAsync(
            args,
            server,
            time,
            isInputRedirected: false,
            stdinText: "y\n");

        Assert.Equal(ExitCodes.ValidationError, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.DoesNotContain("Proceed with write? [y/N]", stderr, StringComparison.Ordinal);
        Assert.Equal(0, server.ConnectionCount);
        Assert.Empty(server.RecordedRequests);
    }

    [Fact]
    public async Task ConfirmationPromptDisplaysDetailsOnStderrAcceptsYesDeclinesNoAndFailsFastOnRedirectedStdin()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        // Redirected stdin without --yes/-y/--force -> exit 2 immediately
        var (redirExit, redirOut, redirErr) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "HR:10", "--value", "42"],
            server,
            time,
            isInputRedirected: true);
        Assert.Equal(ExitCodes.ValidationError, redirExit);
        Assert.Equal(string.Empty, redirOut);
        Assert.Contains("--yes", redirErr, StringComparison.Ordinal);
        Assert.Equal(0, server.ConnectionCount);

        // Interactive decline -> exit 2, zero wire requests, preview shown on stderr
        var (declExit, declOut, declErr) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "HR:10", "--unit-id", "3", "--scale-mult", "0.1", "--scale-offset", "0.5", "--value", "24.0"],
            server,
            time,
            isInputRedirected: false,
            stdinText: "n\n");
        Assert.Equal(ExitCodes.ValidationError, declExit);
        Assert.Equal(string.Empty, declOut);
        Assert.Contains("10.0.1.20:502", declErr, StringComparison.Ordinal);
        Assert.Contains("Unit ID 3", declErr, StringComparison.Ordinal);
        Assert.Contains("HR:10", declErr, StringComparison.Ordinal);
        Assert.Contains("FC 0x06", declErr, StringComparison.Ordinal);
        Assert.Contains("24.0", declErr, StringComparison.Ordinal);
        Assert.Contains("0x00EB", declErr, StringComparison.Ordinal);
        Assert.Contains("[y/N]", declErr, StringComparison.Ordinal);
        Assert.Equal(0, server.ConnectionCount);

        // Interactive accept -> succeeds
        var (accExit, accOut, accErr) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "HR:10", "--value", "235", "--format", "json"],
            server,
            time,
            isInputRedirected: false,
            stdinText: "yes\n");
        Assert.Equal(ExitCodes.Success, accExit);
        Assert.Contains("Proceed with write? [y/N]:", accErr, StringComparison.Ordinal);
        Assert.DoesNotContain("Proceed with write?", accOut, StringComparison.Ordinal);
        Assert.Equal((ushort)235, server.HoldingRegisters[10]);

        // -y and --force aliases skip prompt even when stdin is redirected
        var (yExit, _, yErr) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "HR:11", "--value", "1", "-y"],
            server,
            time,
            isInputRedirected: true);
        var (fExit, _, fErr) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "HR:12", "--value", "2", "--force"],
            server,
            time,
            isInputRedirected: true);
        Assert.Equal(ExitCodes.Success, yExit);
        Assert.Equal(ExitCodes.Success, fExit);
        Assert.DoesNotContain("[y/N]", yErr, StringComparison.Ordinal);
        Assert.DoesNotContain("[y/N]", fErr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyPassAndMismatchReturnExit0AndExit5AcrossFormats()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        // Passing --verify
        var (okExit, okOut, okErr) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "HR:10", "--value", "55", "--verify", "--yes", "--format", "json"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, okExit);
        Assert.Equal(string.Empty, okErr);
        using (var doc = JsonDocument.Parse(okOut))
        {
            Assert.True(doc.RootElement.GetProperty("verified").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("succeeded").GetBoolean());
            Assert.Equal(55, doc.RootElement.GetProperty("read_back_value").GetInt32());
        }

        // Mismatching --verify returns exit code 5
        server.EnqueueResponse(ScriptedServerResponse.Raw([0x00, 0x01, 0x00, 0x00, 0x00, 0x06, 0x01, 0x06, 0x00, 0x0A, 0x00, 0x37]));
        server.EnqueueResponse(ScriptedServerResponse.ReadHoldingRegisters(0x0038));
        var (mmExit, mmOut, mmErr) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "HR:10", "--value", "55", "--verify", "--yes", "--format", "json"],
            server,
            time);
        Assert.Equal(ExitCodes.VerifyMismatch, mmExit);
        Assert.Contains("Verify mismatch", mmErr, StringComparison.Ordinal);
        using (var doc = JsonDocument.Parse(mmOut))
        {
            Assert.False(doc.RootElement.GetProperty("verified").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("succeeded").GetBoolean());
            Assert.Equal(56, doc.RootElement.GetProperty("read_back_value").GetInt32());
            Assert.Contains("0x0037", doc.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
        }

        // CSV, NDJSON, and ANSI-stripped table formats
        var (csvExit, csvOut, _) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "HR:10", "--value", "55", "--verify", "--yes", "--format", "csv"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, csvExit);
        var csvLines = csvOut.Trim().Split('\n', StringSplitOptions.TrimEntries);
        Assert.Equal("timestamp,target,unit_id,tag,address,function_code,requested_value,raw_hex,rtt_ms,verified,read_back_value,succeeded,error", csvLines[0]);
        Assert.Contains(",HR:10,0x06,55,0x0037,", csvLines[1], StringComparison.Ordinal);

        var (ndExit, ndOut, _) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "HR:10", "--value", "55", "--yes", "--format", "ndjson"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, ndExit);
        Assert.Single(ndOut.Trim().Split('\n'));

        var (tblExit, tblOut, _) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "HR:10", "--value", "55", "--verify", "--yes", "--format", "table", "--no-color"],
            server,
            time,
            isOutputRedirected: true);
        Assert.Equal(ExitCodes.Success, tblExit);
        Assert.DoesNotContain("\u001b[", tblOut, StringComparison.Ordinal);
        Assert.Contains("PASS", tblOut, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteEmitsModbusWriteActivityHexDumpOnStderrAndRollingLogEvents()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ips-write-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var logPath = Path.Combine(tempDir, "write.log");
            var time = new FakeTimeProvider(FixedNow);
            await using var server = new InMemoryModbusTcpServer(time);
            using var activities = new TestActivityCollector(filter: a => a.Source.Name == IpsTelemetry.InstrumentationScopeName);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var runtime = new CliRuntimeContext(
                server,
                time,
                IsOutputRedirected: true,
                NoColorEnv: null,
                IsErrorRedirected: true,
                GetEnvironmentVariable: static _ => null,
                BaseDirectory: tempDir);

            var exitCode = await CliApplication.RunAsync(
                ["write", "--host", "10.0.1.20", "--address", "HR:10", "--value", "77", "--verify", "--yes", "--hex-dump", "-v", "--log-file", logPath, "--log-format", "json"],
                stdout,
                stderr,
                runtime);

            Assert.Equal(ExitCodes.Success, exitCode);
            Assert.Contains("TX target=10.0.1.20:502", stderr.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("TX target=", stdout.ToString(), StringComparison.Ordinal);
            Assert.Contains(activities.Activities, a => a.OperationName == IpsActivityNames.ModbusWrite && a.Kind == ActivityKind.Internal);

            var logLines = await File.ReadAllLinesAsync(logPath);
            var eventIds = logLines
                .Select(static line =>
                {
                    using var doc = JsonDocument.Parse(line);
                    return doc.RootElement.GetProperty("event_id").GetInt32();
                })
                .ToArray();
            Assert.Contains(3000, eventIds); // WriteExecuted
            Assert.Contains(3003, eventIds); // WriteConfirmationOutcome
            Assert.Contains(3010, eventIds); // WriteVerifyPassed
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task WriteExitCodes3And4And5And130MapCorrectly()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        // Exit 3: connect failure
        server.EnqueueConnectFailure(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused));
        var (connExit, _, _) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "HR:0", "--value", "1", "--yes", "--format", "json"],
            server,
            time);
        Assert.Equal(ExitCodes.TransportError, connExit);

        // Exit 4: Modbus exception
        server.EnqueueResponse(ScriptedServerResponse.ModbusException((byte)ModbusExceptionCode.IllegalDataValue));
        var (excExit, _, excErr) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "HR:0", "--value", "1", "--yes", "--format", "json"],
            server,
            time);
        Assert.Equal(ExitCodes.ProtocolError, excExit);
        Assert.Contains("0x03 (IllegalDataValue)", excErr, StringComparison.Ordinal);

        // Exit 5: Coil verify mismatch
        server.EnqueueResponse(ScriptedServerResponse.Raw([0x00, 0x01, 0x00, 0x00, 0x00, 0x06, 0x01, 0x05, 0x00, 0x05, 0xFF, 0x00]));
        server.EnqueueResponse(ScriptedServerResponse.ReadCoils(false));
        var (coilMmExit, coilMmOut, _) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--address", "COIL:5", "--value", "true", "--verify", "--yes", "--format", "json"],
            server,
            time);
        Assert.Equal(ExitCodes.VerifyMismatch, coilMmExit);
        using (var doc = JsonDocument.Parse(coilMmOut))
        {
            Assert.False(doc.RootElement.GetProperty("verified").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("read_back_value").GetBoolean());
        }

        // Exit 5: Raw FC 0x16 verify mismatch
        server.EnqueueResponse(ScriptedServerResponse.Raw([0x00, 0x01, 0x00, 0x00, 0x00, 0x08, 0x01, 0x16, 0x00, 0x04, 0xFF, 0xFE, 0x00, 0x01]));
        server.EnqueueResponse(ScriptedServerResponse.ReadHoldingRegisters(0x0000));
        var (maskMmExit, _, _) = await InvokeAsync(
            ["write", "--host", "10.0.1.20", "--fc", "22", "--addr", "4", "--and-mask", "0xFFFE", "--or-mask", "0x0001", "--verify", "--yes"],
            server,
            time);
        Assert.Equal(ExitCodes.VerifyMismatch, maskMmExit);

        // Exit 130: cancelled token
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null);
        var cancelExit = await CliApplication.RunAsync(
            ["write", "--host", "10.0.1.20", "--address", "HR:0", "--value", "1", "--yes"],
            stdout,
            stderr,
            runtime,
            cts.Token);
        Assert.Equal(ExitCodes.Interrupted, cancelExit);
    }

    [Fact]
    public async Task InherentlyReadOnlyAreaTakesPrecedenceOverArgumentValidationAndLogsEvent3001()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ips-write-order-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var logPath = Path.Combine(tempDir, "order.log");
            var time = new FakeTimeProvider(FixedNow);
            await using var server = new InMemoryModbusTcpServer(time);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var runtime = new CliRuntimeContext(server, time, IsOutputRedirected: true, NoColorEnv: null, BaseDirectory: tempDir);

            var exitCode = await CliApplication.RunAsync(
                ["write", "--host", "10.0.1.20", "--address", "IR:10", "--format", "bogus", "--value", "1", "--log-file", logPath, "--log-format", "json"],
                stdout,
                stderr,
                runtime);

            Assert.Equal(ExitCodes.ValidationError, exitCode);
            Assert.Contains("read-only", stderr.ToString(), StringComparison.OrdinalIgnoreCase);

            var logLines = await File.ReadAllLinesAsync(logPath);
            var eventIds = logLines
                .Select(static line =>
                {
                    using var doc = JsonDocument.Parse(line);
                    return doc.RootElement.GetProperty("event_id").GetInt32();
                })
                .ToArray();
            Assert.Contains(3001, eventIds); // WriteBlocked
            Assert.DoesNotContain(1001, eventIds); // CliValidationFailed
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void AssertJsonEnvelope(
        string json,
        string expectedFc,
        string expectedAddress,
        string expectedRawHex,
        bool expectedSucceeded,
        bool? expectedVerified,
        bool checkNullError)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("2026-12-21T11:00:00.000Z", root.GetProperty("timestamp").GetString());
        Assert.Equal("10.0.1.20:502", root.GetProperty("target").GetString());
        Assert.Equal(1, root.GetProperty("unit_id").GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("tag").ValueKind);
        Assert.Equal(expectedAddress, root.GetProperty("address").GetString());
        Assert.Equal(expectedFc, root.GetProperty("function_code").GetString());
        Assert.True(root.TryGetProperty("requested_value", out _));
        Assert.Equal(expectedRawHex, root.GetProperty("raw_hex").GetString());
        Assert.True(root.TryGetProperty("rtt_ms", out _));
        Assert.Equal(expectedVerified, root.GetProperty("verified").ValueKind == JsonValueKind.Null ? null : root.GetProperty("verified").GetBoolean());
        Assert.True(root.TryGetProperty("read_back_value", out _));
        Assert.Equal(expectedSucceeded, root.GetProperty("succeeded").GetBoolean());
        if (checkNullError)
        {
            Assert.Equal(JsonValueKind.Null, root.GetProperty("error").ValueKind);
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> InvokeAsync(
        string[] args,
        ITcpStreamConnector connector,
        TimeProvider timeProvider,
        bool isInputRedirected = true,
        string? stdinText = null,
        bool isOutputRedirected = true)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var stdin = stdinText is null ? null : new StringReader(stdinText);
        var runtime = new CliRuntimeContext(
            connector,
            timeProvider,
            isOutputRedirected,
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
