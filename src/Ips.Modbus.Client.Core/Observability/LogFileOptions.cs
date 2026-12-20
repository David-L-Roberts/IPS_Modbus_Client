using System.Globalization;

namespace Ips.Modbus.Client.Core.Observability;

/// <summary>
/// Supported output formats for rolling log files (spec §10.4).
/// </summary>
public enum LogFileFormat
{
    Text,
    Json,
}

/// <summary>
/// Configuration for <see cref="RollingFileLoggerProvider"/> (spec §10.4).
/// </summary>
public sealed record RollingFileLoggerOptions(
    string FilePath,
    LogFileFormat Format = LogFileFormat.Text,
    int MaxFileSizeMb = RollingFileLoggerOptions.DefaultMaxFileSizeMb,
    int MaxFiles = RollingFileLoggerOptions.DefaultMaxFiles,
    int QueueCapacity = RollingFileLoggerOptions.DefaultQueueCapacity,
    long? MaxFileSizeBytesOverride = null)
{
    public const int DefaultMaxFileSizeMb = 10;
    public const int DefaultMaxFiles = 10;
    public const int DefaultQueueCapacity = 4096;

    public long EffectiveMaxFileSizeBytes =>
        MaxFileSizeBytesOverride ?? ((long)Math.Max(1, MaxFileSizeMb) * 1024L * 1024L);
}

/// <summary>
/// Resolves rolling log file locations and collision-free default filenames (spec §10.4).
/// </summary>
public static class LogFilePathResolver
{
    public const string EnvironmentVariableName = "IPS_LOG_DIR";

    public static bool TryParseFormat(string? text, out LogFileFormat format)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "text":
                format = LogFileFormat.Text;
                return true;
            case "json":
                format = LogFileFormat.Json;
                return true;
            default:
                format = LogFileFormat.Text;
                return false;
        }
    }

    public static bool TryResolve(
        string? commandName,
        string? sessionName,
        string? shortSessionId,
        DateTimeOffset timestamp,
        string baseDirectory,
        string? logDirFlag,
        string? envLogDir,
        string? logFileFlag,
        out string? resolvedPath,
        out string? error)
    {
        resolvedPath = null;
        var hasLogDirFlag = !string.IsNullOrWhiteSpace(logDirFlag);
        var hasLogFileFlag = !string.IsNullOrWhiteSpace(logFileFlag);

        if (hasLogDirFlag && hasLogFileFlag)
        {
            error = "Cannot pass both --log-dir and --log-file at the same time.";
            return false;
        }

        if (hasLogFileFlag)
        {
            resolvedPath = Path.GetFullPath(logFileFlag!.Trim());
            error = null;
            return true;
        }

        var directory = hasLogDirFlag
            ? logDirFlag!.Trim()
            : !string.IsNullOrWhiteSpace(envLogDir)
                ? envLogDir.Trim()
                : Path.Combine(baseDirectory, "logs");

        var fileName = BuildDefaultFileName(commandName, sessionName, shortSessionId, timestamp);
        resolvedPath = Path.Combine(directory, fileName);
        error = null;
        return true;
    }

    public static string BuildDefaultFileName(
        string? commandName,
        string? sessionName,
        string? shortSessionId,
        DateTimeOffset timestamp)
    {
        var stamp = timestamp.ToUniversalTime().ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);

        if (!string.IsNullOrWhiteSpace(sessionName) && !string.IsNullOrWhiteSpace(shortSessionId))
        {
            var sanitized = SanitizeFileNameSegment(sessionName);
            var safeShortId = SanitizeFileNameSegment(shortSessionId);
            return $"{sanitized}_{stamp}_{safeShortId}.log";
        }

        var safeCommand = SanitizeFileNameSegment(string.IsNullOrWhiteSpace(commandName) ? "cli" : commandName.ToLowerInvariant());
        return $"ipsModbusClient_{safeCommand}_{stamp}.log";
    }

    public static string SanitizeFileNameSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Trim().ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (char.IsWhiteSpace(c) || c == '/' || c == '\\' || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|' || Array.IndexOf(invalid, c) >= 0)
            {
                chars[i] = '_';
            }
        }

        var result = new string(chars).Trim('_');
        return string.IsNullOrEmpty(result) ? "session" : result;
    }
}
