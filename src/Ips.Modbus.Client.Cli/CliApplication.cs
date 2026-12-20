using System.CommandLine;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Environment and runtime dependencies injected into <see cref="CliApplication"/> for offline testing.
/// </summary>
public sealed record CliRuntimeContext(
    ITcpStreamConnector Connector,
    TimeProvider TimeProvider,
    bool IsOutputRedirected,
    string? NoColorEnv);

/// <summary>
/// Global CLI options inherited across subcommands.
/// </summary>
public sealed record GlobalCliOptions(
    Option<bool> ReadOnly,
    Option<string> Format,
    Option<bool> Verbose,
    Option<bool> HexDump,
    Option<bool> NoColor);

/// <summary>
/// Composition root for <c>ipsModbusClient</c> CLI parsing, dispatch, and exit-code mapping.
/// </summary>
public static class CliApplication
{
    public static RootCommand BuildRootCommand(CliRuntimeContext runtime)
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
            Description = "Emit structured diagnostic summaries to stderr (kept off stdout so piped data stays clean, e.g. ipsModbusClient read ... --format csv -v > data.csv 2> diag.log).",
            Recursive = true,
        };

        var hexDumpOption = new Option<bool>("--hex-dump")
        {
            Description = "Emit single-line TX/RX wire hex traces to stderr (kept off stdout so packet traces never corrupt piped output, e.g. ipsModbusClient read ... --format csv --hex-dump > data.csv 2> wire.log).",
            Recursive = true,
        };

        var noColorOption = new Option<bool>("--no-color")
        {
            Description = "Disable ANSI color codes and Unicode box-drawing on stdout (also honors NO_COLOR).",
            Recursive = true,
        };

        var globalOptions = new GlobalCliOptions(
            readOnlyOption,
            formatOption,
            verboseOption,
            hexDumpOption,
            noColorOption);

        var root = new RootCommand("IPS Modbus TCP client CLI and Tag history collector.");
        root.Options.Add(readOnlyOption);
        root.Options.Add(formatOption);
        root.Options.Add(verboseOption);
        root.Options.Add(hexDumpOption);
        root.Options.Add(noColorOption);

        root.Subcommands.Add(ReadCommandBuilder.Build(globalOptions, runtime));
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

        var root = BuildRootCommand(runtime);
        var parseResult = root.Parse(args);

        if (parseResult.Errors.Count > 0)
        {
            foreach (var error in parseResult.Errors)
            {
                errorWriter.WriteLine($"Error: {error.Message}");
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
            errorWriter.WriteLine($"Unexpected error: {ex.Message}");
            errorWriter.Flush();
            return ExitCodes.UnexpectedError;
        }
    }
}
