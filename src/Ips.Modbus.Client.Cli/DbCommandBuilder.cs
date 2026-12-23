using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.Client.Persistence;
using Spectre.Console;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Builds the <c>db</c> administration subcommand group: <c>db init</c> and
/// <c>db delete-session &lt;session-id&gt;</c> (spec §6.2–§6.3, §7.1, §7.5).
/// </summary>
internal static class DbCommandBuilder
{
    public static Command Build(GlobalCliOptions globalOptions, CliRuntimeContext runtime)
    {
        var dbOptions = new DbCliOptions();
        var dbCommand = new Command("db", "TimescaleDB schema administration and Session management.");
        dbOptions.AddConnectionOptions(dbCommand, recursive: true);

        dbCommand.Subcommands.Add(BuildInitCommand(globalOptions, dbOptions, runtime));
        dbCommand.Subcommands.Add(BuildDeleteSessionCommand(globalOptions, dbOptions, runtime));
        return dbCommand;
    }

    private static Command BuildInitCommand(
        GlobalCliOptions globalOptions,
        DbCliOptions dbOptions,
        CliRuntimeContext runtime)
    {
        var initCommand = new Command("init", "Run idempotent embedded DbUp schema migrations against TimescaleDB.");

        initCommand.SetAction(async (parseResult, ct) =>
        {
            var outputWriter = parseResult.InvocationConfiguration.Output;
            var errorWriter = parseResult.InvocationConfiguration.Error;
            var obsValues = globalOptions.GetObservabilityValues(parseResult);
            var fallbackRedactor = ObservabilityHost.CreateRedactor(runtime, obsValues.RawArgs);

            var formatText = parseResult.GetValue(globalOptions.Format);
            if (!CliParsingHelpers.TryParseOutputFormat(formatText, out var format))
            {
                errorWriter.WriteLine($"Error: Invalid --format '{formatText}'. Expected table, json, ndjson, or csv.");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            var cliInput = dbOptions.ReadCliInput(parseResult, includeRuntimeOptions: false);
            var resolution = DatabaseConfigResolver.Resolve(cliInput, runtime.EffectiveGetEnvironmentVariable, runtime.BaseDirectory);
            if (!resolution.IsValid)
            {
                var redactorWithSecrets = ObservabilityHost.CreateRedactor(runtime, obsValues.RawArgs, resolution.SecretsToRedact);
                errorWriter.WriteLine($"Error: {redactorWithSecrets.Redact(resolution.ErrorMessage)}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            if (!resolution.HasDatabaseConfig || resolution.Options is null)
            {
                errorWriter.WriteLine("Error: Database configuration is required for 'db init'. Specify --db-config, --db-connection-string, --db-host/--db-name, IPS_DB_*, or PG* environment variables.");
                errorWriter.Flush();
                return ExitCodes.DatabaseError;
            }

            if (!ObservabilityHost.TryCreate(
                "db",
                obsValues,
                runtime,
                errorWriter,
                out var observability,
                out var obsError,
                additionalSecrets: resolution.SecretsToRedact))
            {
                errorWriter.WriteLine($"Error: {fallbackRedactor.Redact(obsError)}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            await using var obs = observability!;
            var resolved = resolution.Options;
            var migrator = runtime.CreateSchemaMigrator is not null
                ? runtime.CreateSchemaMigrator(resolved, obs.CommandLogger, obs.Redactor)
                : new DbUpSchemaMigrator(obs.CommandLogger, obs.Redactor);

            SchemaMigrationResult migration;
            try
            {
                migration = await migrator.MigrateAsync(resolved, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return ExitCodes.Interrupted;
            }
            catch (Exception ex)
            {
                var redacted = obs.Redactor.Redact(ex.Message);
                IpsLogMessages.DbMigrationFailed(obs.CommandLogger, redacted);
                errorWriter.WriteLine($"Error: Database migration failed: {redacted}");
                errorWriter.Flush();
                return ExitCodes.DatabaseError;
            }

            if (!migration.Succeeded)
            {
                var redacted = obs.Redactor.Redact(migration.ErrorMessage ?? "Unknown migration error.");
                errorWriter.WriteLine($"Error: Database migration failed: {redacted}");
                errorWriter.Flush();
                return ExitCodes.DatabaseError;
            }

            var noColor = parseResult.GetValue(globalOptions.NoColor);
            var stripAnsi = runtime.IsOutputRedirected || noColor || !string.IsNullOrEmpty(runtime.GetNoColorValue());
            WriteInitResult(outputWriter, format, stripAnsi, migration);
            outputWriter.Flush();
            return ExitCodes.Success;
        });

        return initCommand;
    }

    private static Command BuildDeleteSessionCommand(
        GlobalCliOptions globalOptions,
        DbCliOptions dbOptions,
        CliRuntimeContext runtime)
    {
        var sessionIdArg = new Argument<string>("session-id")
        {
            Description = "UUID of the Session to remove atomically via delete_session(UUID).",
        };

        var deleteCommand = new Command("delete-session", "Atomically remove a Session and all its Tag Samples and Write Audit Records.")
        {
            sessionIdArg,
        };

        deleteCommand.SetAction(async (parseResult, ct) =>
        {
            var outputWriter = parseResult.InvocationConfiguration.Output;
            var errorWriter = parseResult.InvocationConfiguration.Error;
            var obsValues = globalOptions.GetObservabilityValues(parseResult);
            var fallbackRedactor = ObservabilityHost.CreateRedactor(runtime, obsValues.RawArgs);

            var formatText = parseResult.GetValue(globalOptions.Format);
            if (!CliParsingHelpers.TryParseOutputFormat(formatText, out var format))
            {
                errorWriter.WriteLine($"Error: Invalid --format '{formatText}'. Expected table, json, ndjson, or csv.");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            var rawSessionId = parseResult.GetValue(sessionIdArg);
            if (!Guid.TryParse(rawSessionId, out var sessionId))
            {
                errorWriter.WriteLine($"Error: Invalid session-id '{rawSessionId}'. Expected a valid UUID.");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            var cliInput = dbOptions.ReadCliInput(parseResult, includeRuntimeOptions: false);
            var resolution = DatabaseConfigResolver.Resolve(cliInput, runtime.EffectiveGetEnvironmentVariable, runtime.BaseDirectory);
            if (!resolution.IsValid)
            {
                var redactorWithSecrets = ObservabilityHost.CreateRedactor(runtime, obsValues.RawArgs, resolution.SecretsToRedact);
                errorWriter.WriteLine($"Error: {redactorWithSecrets.Redact(resolution.ErrorMessage)}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            if (!resolution.HasDatabaseConfig || resolution.Options is null)
            {
                errorWriter.WriteLine("Error: Database configuration is required for 'db delete-session'. Specify --db-config, --db-connection-string, --db-host/--db-name, IPS_DB_*, or PG* environment variables.");
                errorWriter.Flush();
                return ExitCodes.DatabaseError;
            }

            if (!ObservabilityHost.TryCreate(
                "db",
                obsValues,
                runtime,
                errorWriter,
                out var observability,
                out var obsError,
                additionalSecrets: resolution.SecretsToRedact))
            {
                errorWriter.WriteLine($"Error: {fallbackRedactor.Redact(obsError)}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            await using var obs = observability!;
            var resolved = resolution.Options;
            await using var repo = runtime.CreateTagHistoryRepository is not null
                ? runtime.CreateTagHistoryRepository(resolved, obs.CommandLogger, obs.Redactor)
                : new NpgsqlTagHistoryRepository(resolved);

            DeleteSessionResult result;
            try
            {
                result = await repo.DeleteSessionAsync(sessionId, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return ExitCodes.Interrupted;
            }
            catch (Exception ex)
            {
                var redacted = obs.Redactor.Redact(ex.Message);
                IpsLogMessages.DbOperationFailed(obs.CommandLogger, "delete_session", redacted);
                errorWriter.WriteLine($"Error: Failed to delete session '{sessionId:D}': {redacted}");
                errorWriter.Flush();
                return ExitCodes.DatabaseError;
            }

            if (obs.CommandLogger.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Information))
            {
                var sessionIdText = sessionId.ToString("D");
                IpsLogMessages.DbSessionDeleted(obs.CommandLogger, sessionIdText, result.DeletedSessions, result.DeletedSamples);
            }

            var noColor = parseResult.GetValue(globalOptions.NoColor);
            var stripAnsi = runtime.IsOutputRedirected || noColor || !string.IsNullOrEmpty(runtime.GetNoColorValue());
            WriteDeleteResult(outputWriter, format, stripAnsi, sessionId, result);
            outputWriter.Flush();
            return ExitCodes.Success;
        });

        return deleteCommand;
    }

    private static void WriteInitResult(TextWriter writer, OutputFormat format, bool stripAnsi, SchemaMigrationResult migration)
    {
        switch (format)
        {
            case OutputFormat.Json:
            case OutputFormat.Ndjson:
            {
                var payload = new
                {
                    succeeded = migration.Succeeded,
                    scripts_executed = migration.ExecutedScripts.Count,
                    scripts = migration.ExecutedScripts,
                };
                writer.WriteLine(JsonSerializer.Serialize(payload));
                break;
            }

            case OutputFormat.Csv:
                writer.WriteLine("succeeded,scripts_executed,scripts");
                writer.WriteLine($"true,{migration.ExecutedScripts.Count.ToString(CultureInfo.InvariantCulture)},{CliParsingHelpers.EscapeCsvField(string.Join(';', migration.ExecutedScripts))}");
                break;

            case OutputFormat.Table:
            {
                var console = CreateConsole(writer, stripAnsi);
                var table = new Table().Border(stripAnsi ? TableBorder.Simple : TableBorder.Rounded);
                table.AddColumn("Status");
                table.AddColumn("Scripts Executed");
                table.AddColumn("Scripts");
                table.AddRow(
                    "OK",
                    migration.ExecutedScripts.Count.ToString(CultureInfo.InvariantCulture),
                    migration.ExecutedScripts.Count == 0 ? "(up to date)" : string.Join(", ", migration.ExecutedScripts));
                console.Write(table);
                break;
            }
        }
    }

    private static void WriteDeleteResult(TextWriter writer, OutputFormat format, bool stripAnsi, Guid sessionId, DeleteSessionResult result)
    {
        switch (format)
        {
            case OutputFormat.Json:
            case OutputFormat.Ndjson:
            {
                var payload = new
                {
                    session_id = sessionId.ToString("D"),
                    deleted_sessions = result.DeletedSessions,
                    deleted_samples = result.DeletedSamples,
                };
                writer.WriteLine(JsonSerializer.Serialize(payload));
                break;
            }

            case OutputFormat.Csv:
                writer.WriteLine("session_id,deleted_sessions,deleted_samples");
                writer.WriteLine($"{sessionId:D},{result.DeletedSessions.ToString(CultureInfo.InvariantCulture)},{result.DeletedSamples.ToString(CultureInfo.InvariantCulture)}");
                break;

            case OutputFormat.Table:
            {
                var console = CreateConsole(writer, stripAnsi);
                var table = new Table().Border(stripAnsi ? TableBorder.Simple : TableBorder.Rounded);
                table.AddColumn("Session ID");
                table.AddColumn("Deleted Sessions");
                table.AddColumn("Deleted Samples");
                table.AddRow(
                    sessionId.ToString("D"),
                    result.DeletedSessions.ToString(CultureInfo.InvariantCulture),
                    result.DeletedSamples.ToString(CultureInfo.InvariantCulture));
                console.Write(table);
                break;
            }
        }
    }

    private static IAnsiConsole CreateConsole(TextWriter writer, bool stripAnsi) =>
        AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = stripAnsi ? AnsiSupport.No : AnsiSupport.Yes,
            ColorSystem = stripAnsi ? ColorSystemSupport.NoColors : ColorSystemSupport.Detect,
            Out = new AnsiConsoleOutput(writer),
        });
}
