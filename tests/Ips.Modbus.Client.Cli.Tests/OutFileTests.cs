using System.Text;
using System.Text.Json;
using Ips.Modbus.Client.Cli;
using Ips.Modbus.Client.Core;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Cli.Tests;

public sealed class OutFileTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 22, 16, 0, 0, TimeSpan.Zero);
    private readonly string _tempDir;

    public OutFileTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ips-out-tests-{Guid.NewGuid():N}");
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
    public async Task ReadOutWritesCsvAndNdjsonIndependentlyOfStdoutFormat()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[10] = 250;

        var csvPath = Path.Combine(_tempDir, "samples.csv");
        var (exit1, stdout1, stderr1) = await InvokeAsync(
            ["read", "--host", "10.0.1.20", "--address", "HR:10", "--format", "json", "--out", csvPath],
            server,
            time);
        Assert.Equal(ExitCodes.Success, exit1);
        Assert.Equal(string.Empty, stderr1);
        using (var doc = JsonDocument.Parse(stdout1))
        {
            Assert.Equal("HR:10", doc.RootElement.GetProperty("items")[0].GetProperty("address").GetString());
        }

        var csvLines = (await File.ReadAllLinesAsync(csvPath)).ToArray();
        Assert.Equal(2, csvLines.Length);
        Assert.Equal("timestamp,session_id,target,unit_id,tag,address,data_type,raw_hex,value,units,quality,quality_detail", csvLines[0]);
        Assert.Contains(",HR:10,UINT16,0x00FA,250,,Good,", csvLines[1], StringComparison.Ordinal);

        var jsonlPath = Path.Combine(_tempDir, "samples.jsonl");
        var (exit2, stdout2, stderr2) = await InvokeAsync(
            ["read", "--host", "10.0.1.20", "--address", "HR:10", "--format", "table", "--out", jsonlPath],
            server,
            time);
        Assert.Equal(ExitCodes.Success, exit2);
        Assert.Equal(string.Empty, stderr2);
        Assert.Contains("HR:10", stdout2, StringComparison.Ordinal);

        var jsonlLines = (await File.ReadAllLinesAsync(jsonlPath)).ToArray();
        Assert.Single(jsonlLines);
        using (var doc = JsonDocument.Parse(jsonlLines[0]))
        {
            Assert.Equal("HR:10", doc.RootElement.GetProperty("address").GetString());
            Assert.Equal(250, doc.RootElement.GetProperty("value").GetInt32());
        }
    }

    [Fact]
    public async Task ReadOutAppendsCsvWithoutDuplicateHeaderAndOverwriteTruncates()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 10;

        var csvPath = Path.Combine(_tempDir, "append.csv");

        var (e1, _, _) = await InvokeAsync(["read", "--host", "10.0.1.20", "--address", "HR:0", "--out", csvPath], server, time);
        Assert.Equal(ExitCodes.Success, e1);

        server.HoldingRegisters[0] = 20;
        var (e2, _, _) = await InvokeAsync(["read", "--host", "10.0.1.20", "--address", "HR:0", "--out", csvPath], server, time);
        Assert.Equal(ExitCodes.Success, e2);

        var lines = await File.ReadAllLinesAsync(csvPath);
        Assert.Equal(3, lines.Length);
        Assert.StartsWith("timestamp,", lines[0], StringComparison.Ordinal);
        Assert.Contains(",10,,Good,", lines[1], StringComparison.Ordinal);
        Assert.Contains(",20,,Good,", lines[2], StringComparison.Ordinal);

        server.HoldingRegisters[0] = 30;
        var (e3, _, _) = await InvokeAsync(["read", "--host", "10.0.1.20", "--address", "HR:0", "--out", csvPath, "--out-overwrite"], server, time);
        Assert.Equal(ExitCodes.Success, e3);

        var overwritten = await File.ReadAllLinesAsync(csvPath);
        Assert.Equal(2, overwritten.Length);
        Assert.StartsWith("timestamp,", overwritten[0], StringComparison.Ordinal);
        Assert.Contains(",30,,Good,", overwritten[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadOutAllowsExplicitOutFormatOverrideAndFailsFastOnInvalidOutArgs()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 42;

        // Unrecognized extension without --out-format -> exit 2
        var unknownPath = Path.Combine(_tempDir, "data.txt");
        var (e1, _, err1) = await InvokeAsync(["read", "--host", "10.0.1.20", "--address", "HR:0", "--out", unknownPath], server, time);
        Assert.Equal(ExitCodes.ValidationError, e1);
        Assert.Contains("--out-format", err1, StringComparison.OrdinalIgnoreCase);

        // Explicit --out-format works on unrecognized extension
        var (e2, _, err2) = await InvokeAsync(["read", "--host", "10.0.1.20", "--address", "HR:0", "--out", unknownPath, "--out-format", "ndjson"], server, time);
        Assert.Equal(ExitCodes.Success, e2);
        Assert.Equal(string.Empty, err2);
        Assert.Single(await File.ReadAllLinesAsync(unknownPath));

        // --out-format without --out -> exit 2
        var (e3, _, err3) = await InvokeAsync(["read", "--host", "10.0.1.20", "--address", "HR:0", "--out-format", "csv"], server, time);
        Assert.Equal(ExitCodes.ValidationError, e3);
        Assert.Contains("--out", err3, StringComparison.OrdinalIgnoreCase);

        // Directory path fails to open -> exit 2
        var (e4, _, err4) = await InvokeAsync(["read", "--host", "10.0.1.20", "--address", "HR:0", "--out", _tempDir, "--out-format", "csv"], server, time);
        Assert.Equal(ExitCodes.ValidationError, e4);
        Assert.False(string.IsNullOrWhiteSpace(err4));
    }

    [Fact]
    public void OutFileHandleThrottlesNonForcedFlushToOneSecond()
    {
        var time = new FakeTimeProvider(FixedNow);
        using var writer = new CountingTextWriter();
        using var handle = OutFileHandle.CreateForWriter(
            "stream.ndjson",
            DataStreamOutFormat.Ndjson,
            isEmptyAtOpen: true,
            overwrite: false,
            writer,
            time);

        var sample = new ReadSampleItem(
            FixedNow,
            null,
            "10.0.1.20:502",
            1,
            null,
            "HR:0",
            "UINT16",
            "0x0001",
            DecodedModbusValue.FromUnsignedInt(1),
            null,
            SampleQuality.Good,
            null);

        handle.WriteSamples([sample], flush: false);
        Assert.Equal(0, writer.FlushCount);

        time.Advance(TimeSpan.FromMilliseconds(999));
        handle.WriteSamples([sample], flush: false);
        Assert.Equal(0, writer.FlushCount);

        time.Advance(TimeSpan.FromMilliseconds(1));
        handle.WriteSamples([sample], flush: false);
        Assert.Equal(1, writer.FlushCount);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> InvokeAsync(
        string[] args,
        InMemoryModbusTcpServer server,
        TimeProvider timeProvider)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(server, timeProvider, IsOutputRedirected: true, NoColorEnv: null);
        var exitCode = await CliApplication.RunAsync(args, stdout, stderr, runtime);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    private sealed class CountingTextWriter : TextWriter
    {
        public int FlushCount { get; private set; }

        public override Encoding Encoding => Encoding.UTF8;

        public override void WriteLine(string? value)
        {
        }

        public override void Flush() => FlushCount++;
    }
}
