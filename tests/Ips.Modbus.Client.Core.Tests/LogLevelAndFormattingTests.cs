using Ips.Modbus.Client.Core.Observability;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed partial class LogLevelAndFormattingTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 20, 16, 45, 12, 345, TimeSpan.Zero);

    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "Failed op")]
    private static partial void LogFailedOp(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Heads up")]
    private static partial void LogHeadsUp(ILogger logger);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "Alert message")]
    private static partial void LogAlert(ILogger logger);

    [Theory]
    [InlineData("read", LogLevel.Warning)]
    [InlineData("write", LogLevel.Warning)]
    [InlineData("poll", LogLevel.Warning)]
    [InlineData("bench", LogLevel.Warning)]
    [InlineData("validate", LogLevel.Warning)]
    [InlineData("repl", LogLevel.Warning)]
    [InlineData("run", LogLevel.Information)]
    [InlineData("batch", LogLevel.Information)]
    [InlineData("db", LogLevel.Information)]
    public void ResolveUsesCommandAwareDefaultsAndInformationFileDefault(string command, LogLevel expectedConsole)
    {
        var ok = LogLevelResolver.TryResolve(command, logLevelFlag: null, verboseFlag: false, envLogLevel: null, out var resolved, out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.Equal(expectedConsole, resolved!.ConsoleLevel);
        Assert.Equal(LogLevel.Information, resolved.FileLevel);
    }

    [Fact]
    public void ResolveAppliesPrecedenceAndRejectsConflictingOrInvalidInputs()
    {
        // IPS_LOG_LEVEL overrides command default
        Assert.True(LogLevelResolver.TryResolve("read", null, false, "info", out var fromEnv, out _));
        Assert.Equal(LogLevel.Information, fromEnv!.ConsoleLevel);
        Assert.Equal(LogLevel.Information, fromEnv.FileLevel);

        // --verbose overrides IPS_LOG_LEVEL
        Assert.True(LogLevelResolver.TryResolve("read", null, true, "error", out var fromVerbose, out _));
        Assert.Equal(LogLevel.Debug, fromVerbose!.ConsoleLevel);
        Assert.Equal(LogLevel.Debug, fromVerbose.FileLevel);

        // --log-level overrides IPS_LOG_LEVEL
        Assert.True(LogLevelResolver.TryResolve("run", "trace", false, "warn", out var fromFlag, out _));
        Assert.Equal(LogLevel.Trace, fromFlag!.ConsoleLevel);
        Assert.Equal(LogLevel.Trace, fromFlag.FileLevel);

        // --log-level none disables logging
        Assert.True(LogLevelResolver.TryResolve("run", "none", false, null, out var noneLevel, out _));
        Assert.Equal(LogLevel.None, noneLevel!.ConsoleLevel);
        Assert.Equal(LogLevel.None, noneLevel.FileLevel);

        // Both --log-level and --verbose rejected
        Assert.False(LogLevelResolver.TryResolve("read", "info", true, null, out _, out var conflictError));
        Assert.Contains("--log-level", conflictError, StringComparison.Ordinal);
        Assert.Contains("--verbose", conflictError, StringComparison.Ordinal);

        // Invalid values rejected
        Assert.False(LogLevelResolver.TryResolve("read", "loud", false, null, out _, out var badFlag));
        Assert.Contains("loud", badFlag, StringComparison.Ordinal);

        Assert.False(LogLevelResolver.TryResolve("read", null, false, "noisy", out _, out var badEnv));
        Assert.Contains("IPS_LOG_LEVEL", badEnv, StringComparison.Ordinal);
    }

    [Fact]
    public void LogLevelSwitchTogglesBetweenDebugAndStartupLevel()
    {
        var levelSwitch = new LogLevelSwitch(LogLevel.Warning);
        Assert.Equal(LogLevel.Warning, levelSwitch.MinimumLevel);
        Assert.False(levelSwitch.IsEnabled(LogLevel.Debug));

        levelSwitch.SetVerbose(true);
        Assert.Equal(LogLevel.Debug, levelSwitch.MinimumLevel);
        Assert.True(levelSwitch.IsEnabled(LogLevel.Debug));
        Assert.False(levelSwitch.IsEnabled(LogLevel.Trace));

        levelSwitch.SetVerbose(false);
        Assert.Equal(LogLevel.Warning, levelSwitch.MinimumLevel);
        Assert.False(levelSwitch.IsEnabled(LogLevel.Information));
    }

    [Fact]
    public void EventIdsSpanAllFiveDocumentedRanges()
    {
        Assert.InRange(IpsEventIds.CliValidationFailed.Id, 1000, 1999);
        Assert.InRange(IpsEventIds.SessionStarted.Id, 1000, 1999);
        Assert.InRange(IpsEventIds.ModbusTransactionCompleted.Id, 2000, 2999);
        Assert.InRange(IpsEventIds.ModbusTransactionFailed.Id, 2000, 2999);
        Assert.InRange(IpsEventIds.WriteExecuted.Id, 3000, 3999);
        Assert.InRange(IpsEventIds.DbStateChanged.Id, 4000, 4999);
        Assert.InRange(IpsEventIds.FileLoggingDisabled.Id, 5000, 5999);
        Assert.InRange(IpsEventIds.LogEntriesDropped.Id, 5000, 5999);
    }

    [Fact]
    public void StderrLoggerFormatsUtcTimestampLevelColorAndRedactsSecrets()
    {
        var time = new FakeTimeProvider(FixedNow);
        var redactor = new SecretRedactor(["my-db-secret"]);
        var levelSwitch = new LogLevelSwitch(LogLevel.Debug);
        using var plainWriter = new StringWriter();
        using var colorWriter = new StringWriter();

        using var plainFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(new StderrTextWriterLoggerProvider(plainWriter, levelSwitch, time, redactor, useColor: false));
        });

        using var colorFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(new StderrTextWriterLoggerProvider(colorWriter, levelSwitch, time, redactor, useColor: true));
        });

        var plainLogger = plainFactory.CreateLogger("Ips.Modbus.Client.Cli");
        IpsLogMessages.ModbusTransactionCompleted(
            plainLogger,
            "10.0.1.20:502",
            "0x0001",
            1,
            "0x03",
            "Success",
            2.14,
            "tx=12B rx=13B");
        LogFailedOp(plainLogger, new InvalidOperationException("bad Password=inlineSecret and my-db-secret"));

        var plainLines = plainWriter.ToString().Trim().Split('\n', StringSplitOptions.TrimEntries);
        Assert.Equal(2, plainLines.Length);
        Assert.StartsWith("[2026-12-20T16:45:12.345Z] [DBG]", plainLines[0], StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b[", plainLines[0], StringComparison.Ordinal);
        Assert.StartsWith("[2026-12-20T16:45:12.345Z] [ERR]", plainLines[1], StringComparison.Ordinal);
        Assert.DoesNotContain("my-db-secret", plainLines[1], StringComparison.Ordinal);
        Assert.DoesNotContain("inlineSecret", plainLines[1], StringComparison.Ordinal);
        Assert.Contains(SecretRedactor.RedactedPlaceholder, plainLines[1], StringComparison.Ordinal);

        var colorLogger = colorFactory.CreateLogger("Ips.Modbus.Client.Cli");
        LogHeadsUp(colorLogger);
        var colorOutput = colorWriter.ToString();
        Assert.Contains("\u001b[", colorOutput, StringComparison.Ordinal);
        Assert.Contains("[WRN]", colorOutput, StringComparison.Ordinal);
    }

    [Fact]
    public void StderrLoggerRoutesToAlertSinkWhenConfigured()
    {
        var time = new FakeTimeProvider(FixedNow);
        var levelSwitch = new LogLevelSwitch(LogLevel.Information);
        List<string> alerts = [];
        using var writer = new StringWriter();

        using var factory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(new StderrTextWriterLoggerProvider(writer, levelSwitch, time, SecretRedactor.Default, useColor: false, alertSink: alerts.Add));
        });

        var alertLogger = factory.CreateLogger("Test");
        LogAlert(alertLogger);

        Assert.Equal(string.Empty, writer.ToString());
        var alert = Assert.Single(alerts);
        Assert.StartsWith("[2026-12-20T16:45:12.345Z] [INF] Alert message", alert, StringComparison.Ordinal);
    }
}
