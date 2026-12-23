using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Persistence;
using Ips.Modbus.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Live observability services scoped to a single CLI command execution.
/// </summary>
public sealed class ObservabilityRuntime : IAsyncDisposable
{
    public required IpsResourceInfo Resource { get; init; }

    public required IpsTelemetry Telemetry { get; init; }

    public required ILoggerFactory LoggerFactory { get; init; }

    public required ILogger CommandLogger { get; init; }

    public required IModbusDiagnosticsSink DiagnosticsSink { get; init; }

    public required SecretRedactor Redactor { get; init; }

    public required LogLevelSwitch ConsoleLevelSwitch { get; init; }

    public required LogLevelSwitch FileLevelSwitch { get; init; }

    public required HexDumpSwitch HexDumpSwitch { get; init; }

    public RollingFileLoggerProvider? FileLoggerProvider { get; init; }

    public async ValueTask DisposeAsync()
    {
        if (FileLoggerProvider is not null)
        {
            await FileLoggerProvider.DisposeAsync().ConfigureAwait(false);
        }

        LoggerFactory.Dispose();
        Telemetry.Dispose();
    }
}

/// <summary>
/// Composition root wiring BCL OpenTelemetry instrumentation, <c>stderr</c> logging
/// (<c>LogToStandardErrorThreshold = Trace</c>), optional rolling file logging, credential redaction,
/// and the additive <see cref="IObservabilityBuilder"/> startup seam (spec §10.1–§10.4).
/// </summary>
public static class ObservabilityHost
{
    public static SecretRedactor CreateRedactor(
        CliRuntimeContext runtime,
        IReadOnlyList<string> rawArgs,
        IEnumerable<string?>? additionalSecrets = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(rawArgs);

        var getEnv = runtime.EffectiveGetEnvironmentVariable;
        List<string?> secrets =
        [
            getEnv("IPS_DB_PASSWORD"),
            getEnv("PGPASSWORD"),
            getEnv("OTEL_EXPORTER_OTLP_HEADERS"),
        ];

        foreach (var cliSecret in SecretRedactor.ExtractCliPasswordSecrets(rawArgs))
        {
            secrets.Add(cliSecret);
        }

        if (additionalSecrets is not null)
        {
            foreach (var extra in additionalSecrets)
            {
                secrets.Add(extra);
            }
        }

        return new SecretRedactor(secrets, new NpgsqlConnectionStringSanitizer());
    }

    public static void ConfigureConsoleLogging(
        ILoggingBuilder builder,
        LogLevelSwitch levelSwitch,
        TimeProvider timeProvider,
        SecretRedactor redactor,
        bool useColor)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(levelSwitch);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(redactor);

        builder.AddConsole(options =>
        {
            options.FormatterName = IpsConsoleFormatter.FormatterName;
            options.LogToStandardErrorThreshold = LogLevel.Trace;
        });

        builder.AddConsoleFormatter<IpsConsoleFormatter, IpsConsoleFormatterOptions>(options =>
        {
            options.TimeProvider = timeProvider;
            options.Redactor = redactor;
            options.UseColor = useColor;
        });

        builder.AddFilter<ConsoleLoggerProvider>((_, level) => levelSwitch.IsEnabled(level));
    }

    public static bool TryCreate(
        string commandName,
        GlobalObservabilityValues options,
        CliRuntimeContext runtime,
        TextWriter errorWriter,
        out ObservabilityRuntime? observability,
        out string? error,
        string? sessionId = null,
        string? sessionName = null,
        IEnumerable<string?>? additionalSecrets = null,
        Action<string>? alertSink = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(errorWriter);

        observability = null;
        var getEnv = runtime.EffectiveGetEnvironmentVariable;
        var redactor = CreateRedactor(runtime, options.RawArgs, additionalSecrets);

        if (!LogLevelResolver.TryResolve(
            commandName,
            options.LogLevel,
            options.Verbose,
            getEnv(LogLevelResolver.EnvironmentVariableName),
            out var levels,
            out error))
        {
            return false;
        }

        if (options.FileLogging == true && options.NoFileLogging)
        {
            error = "Cannot pass both --file-logging true and --no-file-logging at the same time.";
            return false;
        }

        if (!LogFilePathResolver.TryParseFormat(options.LogFormat, out var logFormat))
        {
            error = $"Invalid --log-format '{options.LogFormat}'. Expected text or json.";
            return false;
        }

        if (options.LogMaxSizeMb < 1)
        {
            error = $"--log-max-size-mb {options.LogMaxSizeMb} must be >= 1.";
            return false;
        }

        if (options.LogMaxFiles < 1)
        {
            error = $"--log-max-files {options.LogMaxFiles} must be >= 1.";
            return false;
        }

        var envLogDir = getEnv(LogFilePathResolver.EnvironmentVariableName);
        var hasLogDirFlag = !string.IsNullOrWhiteSpace(options.LogDir);
        var hasLogFileFlag = !string.IsNullOrWhiteSpace(options.LogFile);

        var fileLoggingEnabled = !options.NoFileLogging
            && options.FileLogging != false
            && (options.FileLogging == true
                || hasLogDirFlag
                || hasLogFileFlag
                || !string.IsNullOrWhiteSpace(envLogDir));

        string? resolvedLogPath = null;
        if (fileLoggingEnabled)
        {
            var baseDir = string.IsNullOrWhiteSpace(runtime.BaseDirectory)
                ? AppContext.BaseDirectory
                : runtime.BaseDirectory;
            var shortSessionId = Guid.TryParse(sessionId, out var sessionGuid)
                ? UuidV7.ToShortId(sessionGuid)
                : sessionId;

            if (!LogFilePathResolver.TryResolve(
                commandName,
                sessionName,
                shortSessionId,
                runtime.TimeProvider.GetUtcNow(),
                baseDir,
                options.LogDir,
                envLogDir,
                options.LogFile,
                out resolvedLogPath,
                out error))
            {
                return false;
            }
        }

        var useErrorColor = !runtime.IsErrorRedirected && !options.NoColor && string.IsNullOrEmpty(runtime.GetNoColorValue());

        var resource = IpsResourceInfo.Create(runtime.TimeProvider, sessionId);
        var telemetry = new IpsTelemetry(resource, redactor);
        var consoleLevelSwitch = new LogLevelSwitch(levels!.ConsoleLevel);
        var fileLevelSwitch = new LogLevelSwitch(levels.FileLevel);
        var hexDumpSwitch = new HexDumpSwitch(options.HexDump);

        var stderrLock = new object();
        void WriteStderrLine(string line)
        {
            if (alertSink is not null)
            {
                alertSink(line);
                return;
            }

            lock (stderrLock)
            {
                errorWriter.WriteLine(line);
                errorWriter.Flush();
            }
        }

        RollingFileLoggerProvider? fileProvider = null;
        if (fileLoggingEnabled && resolvedLogPath is not null)
        {
            var fileOptions = new RollingFileLoggerOptions(
                resolvedLogPath,
                logFormat,
                options.LogMaxSizeMb,
                options.LogMaxFiles);

            fileProvider = new RollingFileLoggerProvider(
                fileOptions,
                resource,
                fileLevelSwitch,
                runtime.TimeProvider,
                redactor,
                WriteStderrLine);
        }

        var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);

            if (alertSink is null && ReferenceEquals(errorWriter, Console.Error))
            {
                ConfigureConsoleLogging(builder, consoleLevelSwitch, runtime.TimeProvider, redactor, useErrorColor);
            }
            else
            {
                builder.AddProvider(new StderrTextWriterLoggerProvider(
                    errorWriter,
                    consoleLevelSwitch,
                    runtime.TimeProvider,
                    redactor,
                    useErrorColor,
                    alertSink));
            }

            if (fileProvider is not null)
            {
                builder.AddProvider(fileProvider);
                builder.AddFilter<RollingFileLoggerProvider>((_, level) => fileLevelSwitch.IsEnabled(level));
            }

            var observabilityBuilder = new ObservabilityBuilder(
                resource,
                telemetry.ActivitySource.Name,
                telemetry.Meter.Name,
                builder);
            runtime.ConfigureObservability?.Invoke(observabilityBuilder);
        });

        var transportLogger = loggerFactory.CreateLogger("Ips.Modbus.Transport");
        var commandLogger = loggerFactory.CreateLogger("Ips.Modbus.Client.Cli");

        var diagnosticsSink = new ObservabilityDiagnosticsSink(
            telemetry,
            transportLogger,
            hexDumpSwitch,
            (timestamp, line) =>
            {
                WriteStderrLine(line);
                fileProvider?.EnqueueHexDump(timestamp, line);
            },
            redactor,
            sessionId);

        if (fileProvider is { IsDisabled: false })
        {
            IpsLogMessages.FileLoggingStarted(commandLogger, fileProvider.FilePath, options.LogFormat);
        }

        observability = new ObservabilityRuntime
        {
            Resource = resource,
            Telemetry = telemetry,
            LoggerFactory = loggerFactory,
            CommandLogger = commandLogger,
            DiagnosticsSink = diagnosticsSink,
            Redactor = redactor,
            ConsoleLevelSwitch = consoleLevelSwitch,
            FileLevelSwitch = fileLevelSwitch,
            HexDumpSwitch = hexDumpSwitch,
            FileLoggerProvider = fileProvider,
        };
        error = null;
        return true;
    }
}

/// <summary>
/// Parsed global observability and logging option values passed into <see cref="ObservabilityHost"/>.
/// </summary>
public sealed record GlobalObservabilityValues(
    bool Verbose,
    string? LogLevel,
    bool HexDump,
    bool NoColor,
    bool? FileLogging,
    bool NoFileLogging,
    string? LogDir,
    string? LogFile,
    string LogFormat,
    int LogMaxSizeMb,
    int LogMaxFiles,
    IReadOnlyList<string> RawArgs);
