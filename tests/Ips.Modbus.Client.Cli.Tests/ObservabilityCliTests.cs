using System.Diagnostics;
using System.Text.Json;
using Ips.Modbus.Client.Cli;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Protocol;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Cli.Tests;

public sealed class ObservabilityCliTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 20, 19, 15, 0, TimeSpan.Zero);

    [Fact]
    public void CliAssemblyDoesNotReferenceOpenTelemetryPackages()
    {
        var refs = typeof(CliApplication).Assembly.GetReferencedAssemblies();
        Assert.DoesNotContain(
            refs,
            static name => name.Name?.StartsWith("OpenTelemetry", StringComparison.OrdinalIgnoreCase) == true);
    }

    [Fact]
    public void ConfigureConsoleLoggingSetsLogToStandardErrorThresholdToTrace()
    {
        var services = new ServiceCollection();
        services.AddLogging(builder =>
            ObservabilityHost.ConfigureConsoleLogging(
                builder,
                new LogLevelSwitch(LogLevel.Warning),
                TimeProvider.System,
                SecretRedactor.Default,
                useColor: false));

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<ConsoleLoggerOptions>>().Value;

        Assert.Equal(LogLevel.Trace, options.LogToStandardErrorThreshold);
        Assert.Equal(IpsConsoleFormatter.FormatterName, options.FormatterName);
    }

    [Theory]
    [InlineData("read", "--host", "10.0.1.20", "--address", "HR:0", "--log-level", "debug", "--verbose")]
    [InlineData("read", "--host", "10.0.1.20", "--address", "HR:0", "--log-dir", "/tmp/a", "--log-file", "/tmp/b.log")]
    [InlineData("read", "--host", "10.0.1.20", "--address", "HR:0", "--log-level", "bogus")]
    [InlineData("read", "--host", "10.0.1.20", "--address", "HR:0", "--log-format", "xml")]
    [InlineData("read", "--host", "10.0.1.20", "--address", "HR:0", "--log-max-size-mb", "0")]
    [InlineData("read", "--host", "10.0.1.20", "--address", "HR:0", "--log-max-files", "0")]
    [InlineData("read", "--host", "10.0.1.20", "--address", "HR:0", "--file-logging", "true", "--no-file-logging")]
    public async Task InvalidOrConflictingObservabilityFlagsReturnExit2(params string[] args)
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        var (exitCode, stdout, stderr) = await InvokeAsync(args, server, time);

        Assert.Equal(ExitCodes.ValidationError, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.False(string.IsNullOrWhiteSpace(stderr));
    }

    [Fact]
    public async Task LogLevelPrecedenceAndInvalidEnvVarWorkEndToEndOnRead()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 42;

        // Default read level is Warning -> empty stderr on success
        var (defExit, _, defErr) = await InvokeAsync(
            ["read", "--host", "10.0.1.20", "--address", "HR:0", "--format", "json"],
            server,
            time);
        Assert.Equal(ExitCodes.Success, defExit);
        Assert.Equal(string.Empty, defErr);

        // IPS_LOG_LEVEL=debug enables [DBG] on stderr, keeping stdout clean
        var (envExit, envOut, envErr) = await InvokeAsync(
            ["read", "--host", "10.0.1.20", "--address", "HR:0", "--format", "json"],
            server,
            time,
            env: new Dictionary<string, string?> { ["IPS_LOG_LEVEL"] = "debug" });
        Assert.Equal(ExitCodes.Success, envExit);
        Assert.Contains("[DBG]", envErr, StringComparison.Ordinal);
        Assert.DoesNotContain("[DBG]", envOut, StringComparison.Ordinal);

        // Explicit --log-level warn overrides IPS_LOG_LEVEL=debug
        var (ovrExit, _, ovrErr) = await InvokeAsync(
            ["read", "--host", "10.0.1.20", "--address", "HR:0", "--log-level", "warn"],
            server,
            time,
            env: new Dictionary<string, string?> { ["IPS_LOG_LEVEL"] = "debug" });
        Assert.Equal(ExitCodes.Success, ovrExit);
        Assert.Equal(string.Empty, ovrErr);

        // Invalid IPS_LOG_LEVEL fails with exit 2
        var (badExit, badOut, badErr) = await InvokeAsync(
            ["read", "--host", "10.0.1.20", "--address", "HR:0"],
            server,
            time,
            env: new Dictionary<string, string?> { ["IPS_LOG_LEVEL"] = "invalid" });
        Assert.Equal(ExitCodes.ValidationError, badExit);
        Assert.Equal(string.Empty, badOut);
        Assert.Contains("IPS_LOG_LEVEL", badErr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StderrColorHonorsIsErrorRedirectedNoColorFlagAndNoColorEnv()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[0] = 7;

        // Interactive stderr with no opt-out emits ANSI on stderr only
        var (colorExit, colorOut, colorErr) = await InvokeAsync(
            ["read", "--host", "10.0.1.20", "--address", "HR:0", "--format", "json", "-v"],
            server,
            time,
            isErrorRedirected: false);
        Assert.Equal(ExitCodes.Success, colorExit);
        Assert.Contains("\u001b[", colorErr, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b[", colorOut, StringComparison.Ordinal);

        // --no-color strips ANSI from stderr
        var (_, _, noColorFlagErr) = await InvokeAsync(
            ["read", "--host", "10.0.1.20", "--address", "HR:0", "-v", "--no-color"],
            server,
            time,
            isErrorRedirected: false);
        Assert.DoesNotContain("\u001b[", noColorFlagErr, StringComparison.Ordinal);

        // NO_COLOR env strips ANSI from stderr
        var (_, _, noColorEnvErr) = await InvokeAsync(
            ["read", "--host", "10.0.1.20", "--address", "HR:0", "-v"],
            server,
            time,
            isErrorRedirected: false,
            env: new Dictionary<string, string?> { ["NO_COLOR"] = "1" });
        Assert.DoesNotContain("\u001b[", noColorEnvErr, StringComparison.Ordinal);

        // Redirected stderr strips ANSI
        var (_, _, redirectedErr) = await InvokeAsync(
            ["read", "--host", "10.0.1.20", "--address", "HR:0", "-v"],
            server,
            time,
            isErrorRedirected: true);
        Assert.DoesNotContain("\u001b[", redirectedErr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FileLoggingWorksWithZeroArgFlagDefaultBaseDirEnvDirCustomFileJsonAndHexMirror()
    {
        var tempDir = CreateTempDir();
        try
        {
            var time = new FakeTimeProvider(FixedNow);
            await using var server = new InMemoryModbusTcpServer(time);
            server.HoldingRegisters[10] = 99;

            // Zero-arg --file-logging adjacent to --host uses BaseDirectory/logs default naming
            var (zeroArgExit, _, _) = await InvokeAsync(
                ["read", "--file-logging", "--host", "10.0.1.20", "--address", "HR:10", "--format", "json"],
                server,
                time,
                baseDirectory: tempDir);
            Assert.Equal(ExitCodes.Success, zeroArgExit);
            var defaultLog = Path.Combine(tempDir, "logs", "ipsModbusClient_read_20261220T191500Z.log");
            Assert.True(File.Exists(defaultLog));

            // --file-logging false suppresses IPS_LOG_DIR
            var suppressedDir = Path.Combine(tempDir, "suppressed");
            var (supExit, _, _) = await InvokeAsync(
                ["read", "--file-logging", "false", "--host", "10.0.1.20", "--address", "HR:10"],
                server,
                time,
                env: new Dictionary<string, string?> { ["IPS_LOG_DIR"] = suppressedDir },
                baseDirectory: tempDir);
            Assert.Equal(ExitCodes.Success, supExit);
            Assert.False(Directory.Exists(suppressedDir));

            // --no-file-logging suppresses IPS_LOG_DIR
            var noFileDir = Path.Combine(tempDir, "nofile");
            var (noFileExit, _, _) = await InvokeAsync(
                ["read", "--no-file-logging", "--host", "10.0.1.20", "--address", "HR:10"],
                server,
                time,
                env: new Dictionary<string, string?> { ["IPS_LOG_DIR"] = noFileDir },
                baseDirectory: tempDir);
            Assert.Equal(ExitCodes.Success, noFileExit);
            Assert.False(Directory.Exists(noFileDir));

            // --log-file with --log-format json and --hex-dump mirrors wire traces as valid NDJSON
            var customJsonLog = Path.Combine(tempDir, "custom-json.log");
            var (jsonExit, jsonOut, jsonErr) = await InvokeAsync(
                ["read", "--host", "10.0.1.20", "--address", "HR:10", "--format", "csv", "--log-file", customJsonLog, "--log-format", "json", "--hex-dump", "-v"],
                server,
                time,
                baseDirectory: tempDir);
            Assert.Equal(ExitCodes.Success, jsonExit);
            Assert.DoesNotContain("TX target=", jsonOut, StringComparison.Ordinal);
            Assert.Contains("TX target=10.0.1.20:502", jsonErr, StringComparison.Ordinal);
            Assert.Contains("RX target=10.0.1.20:502", jsonErr, StringComparison.Ordinal);

            var lines = await File.ReadAllLinesAsync(customJsonLog);
            Assert.NotEmpty(lines);
            var parsed = lines.Select(l => JsonDocument.Parse(l)).ToArray();
            try
            {
                Assert.Contains(parsed, d => d.RootElement.GetProperty("event_id").GetInt32() == IpsEventIds.ModbusTransactionCompleted.Id);
                Assert.Equal(2, parsed.Count(d => d.RootElement.GetProperty("event_id").GetInt32() == IpsEventIds.HexDumpMirrored.Id));
            }
            finally
            {
                foreach (var doc in parsed)
                {
                    doc.Dispose();
                }
            }
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public async Task FileLoggingDiskErrorWarnsOnStderrWithoutFailingRead()
    {
        var tempDir = CreateTempDir();
        try
        {
            var blocker = Path.Combine(tempDir, "blocker");
            await File.WriteAllTextAsync(blocker, "file-not-directory");
            var time = new FakeTimeProvider(FixedNow);
            await using var server = new InMemoryModbusTcpServer(time);
            server.HoldingRegisters[0] = 123;

            var (exitCode, stdout, stderr) = await InvokeAsync(
                ["read", "--host", "10.0.1.20", "--address", "HR:0", "--format", "json", "--log-file", Path.Combine(blocker, "app.log")],
                server,
                time,
                baseDirectory: tempDir);

            Assert.Equal(ExitCodes.Success, exitCode);
            using var doc = JsonDocument.Parse(stdout);
            Assert.Equal(123, doc.RootElement.GetProperty("items")[0].GetProperty("value").GetInt32());
            Assert.Contains("File logging disabled", stderr, StringComparison.Ordinal);
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public async Task EndToEndReadEmitsSpanMetricsAndInvokesConfigureObservabilitySeam()
    {
        var uniqueHost = "10.99.88.77";
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[5] = 555;

        IpsResourceInfo? capturedResource = null;
        string? capturedSourceName = null;
        string? capturedMeterName = null;

        using var activities = new TestActivityCollector(
            filter: a => Equals(a.GetTagItem(IpsTelemetryAttributes.TargetServer), $"{uniqueHost}:502"));
        using var metrics = new TestMetricCollector();

        var (exitCode, _, _) = await InvokeAsync(
            ["read", "--host", uniqueHost, "--address", "HR:5", "--format", "json"],
            server,
            time,
            configureObservability: builder =>
            {
                capturedResource = builder.Resource;
                capturedSourceName = builder.ActivitySourceName;
                capturedMeterName = builder.MeterName;
            });

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.NotNull(capturedResource);
        Assert.Equal("ips", capturedResource!.Namespace);
        Assert.Equal("ipsModbusClient", capturedResource.Name);
        Assert.Equal("IPS.Modbus.Client", capturedSourceName);
        Assert.Equal("IPS.Modbus.Client", capturedMeterName);
        Assert.True(Guid.TryParse(capturedResource.InstanceId, out var instanceId));
        Assert.Equal(FixedNow, UuidV7.GetTimestamp(instanceId));

        var activity = Assert.Single(activities.Activities);
        Assert.Equal("modbus.transaction", activity.OperationName);
        Assert.Equal(ActivityKind.Client, activity.Kind);

        var txMetric = Assert.Single(
            metrics.Measurements,
            m => m.InstrumentName == IpsMetricNames.ModbusTransactions
                && Equals(m.Tags.GetValueOrDefault(IpsTelemetryAttributes.TargetServer), $"{uniqueHost}:502"));
        Assert.DoesNotContain(IpsTelemetryAttributes.SessionId, txMetric.Tags.Keys);
        Assert.DoesNotContain(IpsTelemetryAttributes.TransactionId, txMetric.Tags.Keys);
        Assert.DoesNotContain(IpsTelemetryAttributes.TagName, txMetric.Tags.Keys);

        Assert.Single(
            metrics.Measurements,
            m => m.InstrumentName == IpsMetricNames.ModbusTransactionDuration
                && Equals(m.Tags.GetValueOrDefault(IpsTelemetryAttributes.TargetServer), $"{uniqueHost}:502"));
    }

    [Fact]
    public async Task EndToEndReadRedactsSecretsFromStderrLogFileAndActivity()
    {
        var tempDir = CreateTempDir();
        try
        {
            var uniqueHost = "10.88.77.66";
            var time = new FakeTimeProvider(FixedNow);
            await using var server = new InMemoryModbusTcpServer(time);

            const string dbPass = "EnvDbPass_9988!";
            const string pgPass = "PgSecret_7766!";
            const string otlpHdr = "authorization=Bearer secret-otlp-token";
            const string connPw = "ConnStrSecret_5544!";

            server.EnqueueConnectFailure(
                new System.IO.IOException($"Leak test {dbPass} {pgPass} {otlpHdr} Password={connPw}"));

            using var activities = new TestActivityCollector(
                filter: a => Equals(a.GetTagItem(IpsTelemetryAttributes.TargetServer), $"{uniqueHost}:502"));

            var logFile = Path.Combine(tempDir, "redact.log");
            var (exitCode, _, stderr) = await InvokeAsync(
                ["read", "--host", uniqueHost, "--address", "HR:0", "-v", "--log-file", logFile, "--log-format", "json"],
                server,
                time,
                env: new Dictionary<string, string?>
                {
                    ["IPS_DB_PASSWORD"] = dbPass,
                    ["PGPASSWORD"] = pgPass,
                    ["OTEL_EXPORTER_OTLP_HEADERS"] = otlpHdr,
                },
                baseDirectory: tempDir);

            Assert.Equal(ExitCodes.TransportError, exitCode);
            var logText = await File.ReadAllTextAsync(logFile);
            var activity = Assert.Single(activities.Activities);
            var statusDesc = activity.StatusDescription ?? string.Empty;

            foreach (var secret in new[] { dbPass, pgPass, otlpHdr, "secret-otlp-token", connPw })
            {
                Assert.DoesNotContain(secret, stderr, StringComparison.Ordinal);
                Assert.DoesNotContain(secret, logText, StringComparison.Ordinal);
                Assert.DoesNotContain(secret, statusDesc, StringComparison.Ordinal);
            }
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> InvokeAsync(
        string[] args,
        ITcpStreamConnector connector,
        TimeProvider timeProvider,
        bool isErrorRedirected = true,
        IReadOnlyDictionary<string, string?>? env = null,
        string? baseDirectory = null,
        Action<IObservabilityBuilder>? configureObservability = null)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var runtime = new CliRuntimeContext(
            connector,
            timeProvider,
            IsOutputRedirected: true,
            NoColorEnv: null,
            IsErrorRedirected: isErrorRedirected,
            GetEnvironmentVariable: env is null ? null : key => env.GetValueOrDefault(key),
            BaseDirectory: baseDirectory,
            ConfigureObservability: configureObservability);

        var exitCode = await CliApplication.RunAsync(args, stdout, stderr, runtime);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ips-modbus-cli-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupTempDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
