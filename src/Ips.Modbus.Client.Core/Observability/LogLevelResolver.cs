using Microsoft.Extensions.Logging;

namespace Ips.Modbus.Client.Core.Observability;

/// <summary>
/// Resolved startup log levels for <c>stderr</c> and rolling file sinks (spec §10.3–§10.4).
/// </summary>
public sealed record ResolvedLogLevels(LogLevel ConsoleLevel, LogLevel FileLevel);

/// <summary>
/// Thread-safe runtime log level switch enabling dynamic <c>verbose [on|off]</c> toggling in
/// <c>repl</c> and <c>run -i</c> without restarting the host (spec §10.3).
/// </summary>
public sealed class LogLevelSwitch(LogLevel startupLevel)
{
    private readonly LogLevel _startupLevel = startupLevel;
    private int _currentLevel = (int)startupLevel;

    public LogLevel StartupLevel => _startupLevel;

    public LogLevel MinimumLevel => (LogLevel)Volatile.Read(ref _currentLevel);

    public bool IsEnabled(LogLevel logLevel)
    {
        var current = MinimumLevel;
        return current != LogLevel.None && logLevel >= current && logLevel != LogLevel.None;
    }

    public void SetLevel(LogLevel logLevel) => Volatile.Write(ref _currentLevel, (int)logLevel);

    public void SetVerbose(bool enabled) => SetLevel(enabled ? LogLevel.Debug : _startupLevel);
}

/// <summary>
/// Resolves command-aware default log levels and validates <c>--log-level</c>, <c>--verbose</c>,
/// and <c>IPS_LOG_LEVEL</c> precedence (spec §10.3).
/// </summary>
public static class LogLevelResolver
{
    public const string EnvironmentVariableName = "IPS_LOG_LEVEL";

    public static LogLevel GetCommandDefault(string? commandName) =>
        commandName?.Trim().ToLowerInvariant() switch
        {
            "run" or "batch" or "db" => LogLevel.Information,
            _ => LogLevel.Warning,
        };

    public static bool TryResolve(
        string? commandName,
        string? logLevelFlag,
        bool verboseFlag,
        string? envLogLevel,
        out ResolvedLogLevels? resolved,
        out string? error)
    {
        resolved = null;
        var hasLogLevelFlag = !string.IsNullOrWhiteSpace(logLevelFlag);

        if (hasLogLevelFlag && verboseFlag)
        {
            error = "Cannot pass both --log-level and --verbose at the same time.";
            return false;
        }

        if (hasLogLevelFlag)
        {
            if (!TryParseLevel(logLevelFlag!, out var parsedFlag))
            {
                error = $"Invalid --log-level '{logLevelFlag}'. Expected trace, debug, info, warn, error, or none.";
                return false;
            }

            resolved = new ResolvedLogLevels(parsedFlag, parsedFlag);
            error = null;
            return true;
        }

        if (verboseFlag)
        {
            resolved = new ResolvedLogLevels(LogLevel.Debug, LogLevel.Debug);
            error = null;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(envLogLevel))
        {
            if (!TryParseLevel(envLogLevel, out var parsedEnv))
            {
                error = $"Invalid {EnvironmentVariableName} '{envLogLevel}'. Expected trace, debug, info, warn, error, or none.";
                return false;
            }

            resolved = new ResolvedLogLevels(parsedEnv, parsedEnv);
            error = null;
            return true;
        }

        resolved = new ResolvedLogLevels(GetCommandDefault(commandName), LogLevel.Information);
        error = null;
        return true;
    }

    public static bool TryParseLevel(string text, out LogLevel level)
    {
        switch (text.Trim().ToLowerInvariant())
        {
            case "trace":
                level = LogLevel.Trace;
                return true;
            case "debug":
                level = LogLevel.Debug;
                return true;
            case "info" or "information":
                level = LogLevel.Information;
                return true;
            case "warn" or "warning":
                level = LogLevel.Warning;
                return true;
            case "error":
                level = LogLevel.Error;
                return true;
            case "critical":
                level = LogLevel.Critical;
                return true;
            case "none":
                level = LogLevel.None;
                return true;
            default:
                level = LogLevel.None;
                return false;
        }
    }
}
