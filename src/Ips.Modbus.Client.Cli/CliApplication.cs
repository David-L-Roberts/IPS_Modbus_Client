using System.CommandLine;
using Ips.Modbus.Client.Core.Interactive;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.Protocol;
using Microsoft.Extensions.Logging;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Environment and runtime dependencies injected into <see cref="CliApplication"/> for offline testing.
/// </summary>
public sealed record CliRuntimeContext(
    ITcpStreamConnector Connector,
    TimeProvider TimeProvider,
    bool IsOutputRedirected,
    string? NoColorEnv,
    bool IsErrorRedirected = true,
    Func<string, string?>? GetEnvironmentVariable = null,
    string? BaseDirectory = null,
    Action<IObservabilityBuilder>? ConfigureObservability = null,
    bool IsInputRedirected = true,
    TextReader? InputReader = null,
    Func<string, string?, bool, (OutFileHandle? Handle, string? Error)>? OpenOutFile = null,
    Func<IReplCompletionProvider, IReplLineReader>? CreateReplLineReader = null,
    Action<Func<bool>?>? SetInteractiveCancelHandler = null,
    Func<DatabaseOptions, ILogger, SecretRedactor, ISchemaMigrator>? CreateSchemaMigrator = null,
    Func<DatabaseOptions, ILogger, SecretRedactor, ITagHistoryRepository>? CreateTagHistoryRepository = null,
    Func<DatabaseOptions, ISampleSpool>? CreateSampleSpool = null,
    CancellationToken ForceAbortToken = default)
{
    internal Func<string, string?> EffectiveGetEnvironmentVariable =>
        GetEnvironmentVariable ?? (static _ => null);

    internal string? GetNoColorValue() =>
        EffectiveGetEnvironmentVariable("NO_COLOR") ?? NoColorEnv;

    internal bool TryOpenOutFile(
        string outPath,
        string? outFormatText,
        bool overwrite,
        out OutFileHandle? handle,
        out string? error)
    {
        if (OpenOutFile is not null)
        {
            (handle, error) = OpenOutFile(outPath, outFormatText, overwrite);
            return handle is not null && error is null;
        }

        return OutFileHandle.TryOpen(outPath, outFormatText, overwrite, TimeProvider, out handle, out error);
    }
}

/// <summary>
/// Global CLI options inherited across subcommands.
/// </summary>
public sealed record GlobalCliOptions(
    Option<bool> ReadOnly,
    Option<string> Format,
    Option<bool> Verbose,
    Option<string?> LogLevel,
    Option<bool> HexDump,
    Option<bool> NoColor,
    Option<bool?> FileLogging,
    Option<bool> NoFileLogging,
    Option<string?> LogDir,
    Option<string?> LogFile,
    Option<string> LogFormat,
    Option<int> LogMaxSizeMb,
    Option<int> LogMaxFiles,
    IReadOnlyList<string> RawArgs)
{
    public GlobalObservabilityValues GetObservabilityValues(ParseResult parseResult)
    {
        ArgumentNullException.ThrowIfNull(parseResult);
        return new GlobalObservabilityValues(
            parseResult.GetValue(Verbose),
            parseResult.GetValue(LogLevel),
            parseResult.GetValue(HexDump),
            parseResult.GetValue(NoColor),
            parseResult.GetValue(FileLogging),
            parseResult.GetValue(NoFileLogging),
            parseResult.GetValue(LogDir),
            parseResult.GetValue(LogFile),
            parseResult.GetValue(LogFormat) ?? "text",
            parseResult.GetValue(LogMaxSizeMb),
            parseResult.GetValue(LogMaxFiles),
            RawArgs);
    }
}

/// <summary>
/// Composition root for <c>ipsModbusClient</c> CLI parsing, dispatch, and exit-code mapping.
/// </summary>
public static class CliApplication
{
    public static RootCommand BuildRootCommand(CliRuntimeContext runtime, IReadOnlyList<string>? rawArgs = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        var readOnlyOption = new Option<bool>("--read-only")
        {
            Description = "Block all Modbus write function codes locally before any bytes hit the wire.",
            Recursive = true,
        };

        var formatOption = new Option<string>("--format")
        {
            Description = "Output format for primary command data on stdout: table, json, ndjson, or csv.",
            DefaultValueFactory = static _ => "table",
            Recursive = true,
        };

        var verboseOption = new Option<bool>("--verbose", "-v")
        {
            Description = "Shorthand for --log-level debug. Emits structured diagnostic logs to stderr (kept off stdout so piped data stays clean, e.g. ipsModbusClient read ... --format csv -v > data.csv 2> diag.log).",
            Recursive = true,
        };

        var logLevelOption = new Option<string?>("--log-level")
        {
            Description = "Minimum stderr/file log level: trace, debug, info, warn, error, or none (overrides IPS_LOG_LEVEL; mutually exclusive with --verbose).",
            Recursive = true,
        };

        var hexDumpOption = new Option<bool>("--hex-dump")
        {
            Description = "Emit single-line TX/RX wire hex traces to stderr (and mirror to the rolling .log file when enabled; kept off stdout so packet traces never corrupt piped output, e.g. ipsModbusClient read ... --format csv --hex-dump > data.csv 2> wire.log).",
            Recursive = true,
        };

        var noColorOption = new Option<bool>("--no-color")
        {
            Description = "Disable ANSI color codes and Unicode box-drawing on stdout and stderr (also honors NO_COLOR).",
            Recursive = true,
        };

        var fileLoggingOption = new Option<bool?>("--file-logging")
        {
            Description = "Enable or disable rolling file logging (--file-logging, --file-logging true, or --file-logging false).",
            Arity = ArgumentArity.ZeroOrOne,
            Recursive = true,
            CustomParser = static result =>
            {
                if (result.Tokens.Count == 0)
                {
                    return true;
                }

                var raw = result.Tokens[0].Value;
                if (bool.TryParse(raw, out var parsed))
                {
                    return parsed;
                }

                result.AddError($"Invalid --file-logging value '{raw}'. Expected true or false.");
                return null;
            },
        };

        var noFileLoggingOption = new Option<bool>("--no-file-logging")
        {
            Description = "Disable rolling file logging even if enabled by a Session Manifest or environment variable.",
            Recursive = true,
        };

        var logDirOption = new Option<string?>("--log-dir")
        {
            Description = "Directory for default rolling log files (overrides IPS_LOG_DIR; defaults to <exe-dir>/logs; mutually exclusive with --log-file).",
            Recursive = true,
        };

        var logFileOption = new Option<string?>("--log-file")
        {
            Description = "Explicit rolling log file path (mutually exclusive with --log-dir).",
            Recursive = true,
        };

        var logFormatOption = new Option<string>("--log-format")
        {
            Description = "Rolling log file format: text or json (OTel NDJSON).",
            DefaultValueFactory = static _ => "text",
            Recursive = true,
        };

        var logMaxSizeMbOption = new Option<int>("--log-max-size-mb")
        {
            Description = "Maximum size in MB per rolling log file before rotation (>= 1).",
            DefaultValueFactory = static _ => RollingFileLoggerOptions.DefaultMaxFileSizeMb,
            Recursive = true,
        };

        var logMaxFilesOption = new Option<int>("--log-max-files")
        {
            Description = "Maximum number of rolling log files to retain including the active file (>= 1).",
            DefaultValueFactory = static _ => RollingFileLoggerOptions.DefaultMaxFiles,
            Recursive = true,
        };

        var globalOptions = new GlobalCliOptions(
            readOnlyOption,
            formatOption,
            verboseOption,
            logLevelOption,
            hexDumpOption,
            noColorOption,
            fileLoggingOption,
            noFileLoggingOption,
            logDirOption,
            logFileOption,
            logFormatOption,
            logMaxSizeMbOption,
            logMaxFilesOption,
            rawArgs ?? []);

        var root = new RootCommand("IPS Modbus TCP client CLI and Tag history collector.");
        root.Options.Add(readOnlyOption);
        root.Options.Add(formatOption);
        root.Options.Add(verboseOption);
        root.Options.Add(logLevelOption);
        root.Options.Add(hexDumpOption);
        root.Options.Add(noColorOption);
        root.Options.Add(fileLoggingOption);
        root.Options.Add(noFileLoggingOption);
        root.Options.Add(logDirOption);
        root.Options.Add(logFileOption);
        root.Options.Add(logFormatOption);
        root.Options.Add(logMaxSizeMbOption);
        root.Options.Add(logMaxFilesOption);

        root.Subcommands.Add(ReadCommandBuilder.Build(globalOptions, runtime));
        root.Subcommands.Add(WriteCommandBuilder.Build(globalOptions, runtime));
        root.Subcommands.Add(PollCommandBuilder.Build(globalOptions, runtime));
        root.Subcommands.Add(RunCommandBuilder.Build(globalOptions, runtime));
        root.Subcommands.Add(ReplCommandBuilder.Build(globalOptions, runtime));
        root.Subcommands.Add(BatchCommandBuilder.Build(globalOptions, runtime));
        root.Subcommands.Add(ValidateCommandBuilder.Build(globalOptions, runtime));
        root.Subcommands.Add(BenchCommandBuilder.Build(globalOptions, runtime));
        root.Subcommands.Add(DbCommandBuilder.Build(globalOptions, runtime));
        return root;
    }

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter outputWriter,
        TextWriter errorWriter,
        CliRuntimeContext runtime,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(errorWriter);
        ArgumentNullException.ThrowIfNull(runtime);

        var redactor = ObservabilityHost.CreateRedactor(runtime, args);
        var root = BuildRootCommand(runtime, args);
        var parseResult = root.Parse(args);

        if (parseResult.Errors.Count > 0)
        {
            foreach (var error in parseResult.Errors)
            {
                errorWriter.WriteLine($"Error: {redactor.Redact(error.Message)}");
            }

            errorWriter.Flush();
            return ExitCodes.ValidationError;
        }

        var config = new InvocationConfiguration
        {
            Output = outputWriter,
            Error = errorWriter,
            EnableDefaultExceptionHandler = false,
            ProcessTerminationTimeout = TimeSpan.FromSeconds(2),
        };

        try
        {
            return await parseResult.InvokeAsync(config, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ExitCodes.Interrupted;
        }
        catch (Exception ex)
        {
            errorWriter.WriteLine($"Unexpected error: {redactor.Redact(ex.Message)}");
            errorWriter.Flush();
            return ExitCodes.UnexpectedError;
        }
    }
}
