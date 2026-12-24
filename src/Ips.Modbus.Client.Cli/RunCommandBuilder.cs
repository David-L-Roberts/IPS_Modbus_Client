using System.CommandLine;
using Ips.Modbus.Client.Cli.Interactive;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.Client.Core.Polling;
using Ips.Modbus.Client.Persistence;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Builds and executes the concurrent multi-server <c>run</c> collector subcommand supporting
/// zero-DB standalone mode and healthy TimescaleDB Tag history persistence (spec §1.1, §5.5,
/// §6.1–§6.5, §7.1, §7.4–§7.5, §10.2, §10.4).
/// </summary>
internal static class RunCommandBuilder
{
    public static Command Build(GlobalCliOptions globalOptions, CliRuntimeContext runtime)
    {
        var manifestOption = new Option<string?>("--manifest")
        {
            Description = "Path to the Session Manifest JSONC file defining Target Servers and Tag Mapping CSVs.",
            Required = true,
        };
        var outOption = new Option<string?>("--out")
        {
            Description = "Write canonical sample records to a file (.csv, .ndjson, .jsonl) independently of --format.",
        };
        var outFormatOption = new Option<string?>("--out-format")
        {
            Description = "Override --out file format: csv or ndjson.",
        };
        var outOverwriteOption = new Option<bool>("--out-overwrite")
        {
            Description = "Truncate and overwrite --out instead of appending.",
        };
        var interactiveOption = new Option<bool>("--interactive", "-i")
        {
            Description = "Run the Session in modal interactive commissioning mode (fails fast if stdin is redirected).",
        };

        var dbOptions = new DbCliOptions();
        var command = new Command("run", "Run the Session Manifest multi-server Modbus collector.")
        {
            manifestOption,
            outOption,
            outFormatOption,
            outOverwriteOption,
            interactiveOption,
        };
        dbOptions.AddConnectionOptions(command, recursive: false);
        dbOptions.AddRuntimeOptions(command);

        command.SetAction(async (parseResult, ct) =>
        {
            var outputWriter = parseResult.InvocationConfiguration.Output;
            var errorWriter = parseResult.InvocationConfiguration.Error;
            var interactive = parseResult.GetValue(interactiveOption);
            if (interactive && runtime.IsInputRedirected)
            {
                errorWriter.WriteLine("Error: --interactive (-i) requires an interactive terminal (stdin is redirected).");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            var rawObsValues = globalOptions.GetObservabilityValues(parseResult);
            var fallbackRedactor = ObservabilityHost.CreateRedactor(runtime, rawObsValues.RawArgs);

            var manifestPath = parseResult.GetValue(manifestOption);
            if (string.IsNullOrWhiteSpace(manifestPath))
            {
                errorWriter.WriteLine("Error: --manifest cannot be empty.");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            var manifestResult = SessionManifestLoader.LoadFromFile(manifestPath.Trim());
            if (!manifestResult.IsValid)
            {
                var redactedError = fallbackRedactor.Redact(CliParsingHelpers.FormatValidationErrors(manifestResult.Errors));
                errorWriter.WriteLine($"Error: {redactedError}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            var manifest = manifestResult.Manifest!;
            var sessionGuid = UuidV7.NewGuid(runtime.TimeProvider);
            var sessionId = sessionGuid.ToString("D");

            // Resolve 5-tier DB config before creating ObservabilityHost so passwords from all layers
            // (including --db-config and connection strings) are registered with SecretRedactor.
            DatabaseOptions? resolvedDbOptions = null;
            IReadOnlyList<string>? dbSecrets = null;
            if (manifest.HasActiveTagHistory)
            {
                var cliDbInput = dbOptions.ReadCliInput(parseResult, includeRuntimeOptions: true);
                var dbResolution = DatabaseConfigResolver.Resolve(
                    cliDbInput,
                    runtime.EffectiveGetEnvironmentVariable,
                    runtime.BaseDirectory);
                dbSecrets = dbResolution.SecretsToRedact;

                if (!dbResolution.IsValid)
                {
                    var redactorWithSecrets = ObservabilityHost.CreateRedactor(runtime, rawObsValues.RawArgs, dbSecrets);
                    errorWriter.WriteLine($"Error: {redactorWithSecrets.Redact(dbResolution.ErrorMessage)}");
                    errorWriter.Flush();
                    return ExitCodes.ValidationError;
                }

                if (!dbResolution.HasDatabaseConfig || dbResolution.Options is null)
                {
                    const string dbErrorMsg =
                        "Tag history is enabled on one or more enabled Target Servers with non-None HistoryMode Tags, " +
                        "but database configuration is missing. Configure TimescaleDB or disable Tag history " +
                        "(enable_tag_history: false or HistoryMode=None) to run in zero-DB standalone mode.";
                    errorWriter.WriteLine($"Error: {dbErrorMsg}");
                    errorWriter.Flush();
                    return ExitCodes.DatabaseError;
                }

                resolvedDbOptions = dbResolution.Options;
            }

            // Wire manifest-level file logging defaults, overridable by explicit CLI flags (spec §10.4).
            var effectiveFileLogging = rawObsValues.NoFileLogging
                ? rawObsValues.FileLogging
                : rawObsValues.FileLogging ?? (manifest.FileLogging ? true : null);
            var effectiveMaxSizeMb = CliParsingHelpers.IsExplicitlySet(parseResult, globalOptions.LogMaxSizeMb)
                ? rawObsValues.LogMaxSizeMb
                : manifest.FileLoggingMaxFileSizeMb;
            var effectiveMaxFiles = CliParsingHelpers.IsExplicitlySet(parseResult, globalOptions.LogMaxFiles)
                ? rawObsValues.LogMaxFiles
                : manifest.FileLoggingMaxFiles;

            var effectiveObsValues = rawObsValues with
            {
                FileLogging = effectiveFileLogging,
                LogMaxSizeMb = effectiveMaxSizeMb,
                LogMaxFiles = effectiveMaxFiles,
            };

            InteractiveNoticeQueue? noticeQueue = interactive ? new InteractiveNoticeQueue() : null;
            if (!ObservabilityHost.TryCreate(
                "run",
                effectiveObsValues,
                runtime,
                errorWriter,
                out var observability,
                out var obsError,
                sessionId: sessionId,
                sessionName: manifest.SessionName,
                additionalSecrets: dbSecrets,
                alertSink: noticeQueue is not null ? noticeQueue.Enqueue : null))
            {
                errorWriter.WriteLine($"Error: {fallbackRedactor.Redact(obsError)}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            await using var obs = observability!;

            var formatText = parseResult.GetValue(globalOptions.Format);
            if (!CliParsingHelpers.TryParseOutputFormat(formatText, out var format))
            {
                var msg = $"Invalid --format '{formatText}'. Expected table, json, ndjson, or csv.";
                IpsLogMessages.CliValidationFailed(obs.CommandLogger, msg);
                errorWriter.WriteLine($"Error: {msg}");
                errorWriter.Flush();
                noticeQueue?.Flush(errorWriter);
                return ExitCodes.ValidationError;
            }

            var outPath = parseResult.GetValue(outOption);
            var outFormatText = parseResult.GetValue(outFormatOption);
            if (string.IsNullOrWhiteSpace(outPath) && !string.IsNullOrWhiteSpace(outFormatText))
            {
                const string msg = "--out-format requires --out <path>.";
                IpsLogMessages.CliValidationFailed(obs.CommandLogger, msg);
                errorWriter.WriteLine($"Error: {msg}");
                errorWriter.Flush();
                noticeQueue?.Flush(errorWriter);
                return ExitCodes.ValidationError;
            }

            ITagHistoryRepository? repository = null;
            TagHistoryWriter? writer = null;
            SessionTagCatalog? catalog = null;
            TagHistoryFilter? historyFilter = null;
            Exception? fatalDbFailure = null;
            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            if (resolvedDbOptions is not null)
            {
                ISchemaMigrator? migrator = null;
                if (!resolvedDbOptions.NoAutoMigrate)
                {
                    migrator = runtime.CreateSchemaMigrator is not null
                        ? runtime.CreateSchemaMigrator(resolvedDbOptions, obs.CommandLogger, obs.Redactor)
                        : new DbUpSchemaMigrator(obs.CommandLogger, obs.Redactor);
                }

                ISampleSpool? spool = null;
                if (resolvedDbOptions.SpoolMaxMb > 0)
                {
                    spool = runtime.CreateSampleSpool is not null
                        ? runtime.CreateSampleSpool(resolvedDbOptions)
                        : new NdjsonSampleSpool(resolvedDbOptions);
                }

                catalog = SessionTagCatalog.BuildFromManifest(sessionGuid, manifest);
                var sessionRecord = new SessionRecord(
                    sessionGuid,
                    manifest.SessionName,
                    runtime.TimeProvider.GetUtcNow(),
                    EndedAt: null,
                    SessionStatus.Running,
                    obs.Resource.Version,
                    Environment.MachineName,
                    manifest.ManifestSha256,
                    manifest.CanonicalJson);

                repository = runtime.CreateTagHistoryRepository is not null
                    ? runtime.CreateTagHistoryRepository(resolvedDbOptions, obs.CommandLogger, obs.Redactor)
                    : new NpgsqlTagHistoryRepository(resolvedDbOptions);
                writer = new TagHistoryWriter(
                    repository,
                    resolvedDbOptions,
                    runtime.TimeProvider,
                    obs.Telemetry,
                    obs.CommandLogger,
                    obs.Redactor,
                    spool,
                    migrator);
                writer.FatalFailure += ex =>
                {
                    Interlocked.CompareExchange(ref fatalDbFailure, ex, null);
                    try
                    {
                        runCts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                };

                try
                {
                    await writer.StartAsync(sessionRecord, catalog.Tags, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    await DisposePersistenceAsync(writer, repository).ConfigureAwait(false);
                    return ExitCodes.Success;
                }
                catch (Exception ex)
                {
                    var redacted = obs.Redactor.Redact(ex.Message);
                    IpsLogMessages.DbOperationFailed(obs.CommandLogger, "register_session", redacted);
                    errorWriter.WriteLine($"Error: Failed to connect/register Session in TimescaleDB: {redacted}");
                    errorWriter.Flush();
                    await DisposePersistenceAsync(writer, repository).ConfigureAwait(false);
                    noticeQueue?.Flush(errorWriter);
                    return ExitCodes.DatabaseError;
                }

                historyFilter = TagHistoryFilter.FromCatalog(sessionGuid, catalog);
            }

            if (!CliParsingHelpers.TryOpenOptionalOutFile(
                runtime,
                outPath,
                outFormatText,
                parseResult.GetValue(outOverwriteOption),
                out var outFile,
                out var outError))
            {
                var redactedOutError = obs.Redactor.Redact(outError);
                IpsLogMessages.CliValidationFailed(obs.CommandLogger, redactedOutError);
                errorWriter.WriteLine($"Error: {redactedOutError}");
                errorWriter.Flush();
                await CompleteAndDisposeAsync(writer, repository, resolvedDbOptions, SessionStatus.Failed, runtime, obs).ConfigureAwait(false);
                noticeQueue?.Flush(errorWriter);
                return ExitCodes.ValidationError;
            }

            var noColor = parseResult.GetValue(globalOptions.NoColor);
            var stripAnsi = runtime.IsOutputRedirected || noColor || !string.IsNullOrEmpty(runtime.GetNoColorValue());
            var globalReadOnly = parseResult.GetValue(globalOptions.ReadOnly);

            IpsLogMessages.SessionStarted(obs.CommandLogger, sessionId, manifest.SessionName);

            using var sink = new RunOutputSink(
                outputWriter,
                errorWriter,
                format,
                stripAnsi,
                outFile,
                obs.CommandLogger,
                obs.Redactor,
                writeStdout: !interactive,
                alertSink: noticeQueue is not null ? noticeQueue.Enqueue : null);

            var delegatingDiagnosticsSink = interactive ? new DelegatingDiagnosticsSink(obs.DiagnosticsSink) : null;
            await using var runner = new SessionRunner(
                manifest,
                sessionId,
                runtime.Connector,
                runtime.TimeProvider,
                delegatingDiagnosticsSink ?? obs.DiagnosticsSink,
                obs.Telemetry,
                obs.CommandLogger,
                globalReadOnly);

            var finalStatus = SessionStatus.Completed;
            var exitCode = ExitCodes.Success;

            try
            {
                Task HandlePollEventAsync(SessionPollEvent ev, InteractiveRunHost? interactiveHost)
                {
                    interactiveHost?.OnPollEvent(ev);
                    if (writer is not null && historyFilter is not null)
                    {
                        var records = historyFilter.Filter(ev.Cycle.Samples);
                        for (var i = 0; i < records.Count; i++)
                        {
                            writer.TryEnqueueSample(records[i]);
                        }
                    }

                    sink.WriteCycle(ev.Cycle);
                    return Task.CompletedTask;
                }

                if (!interactive)
                {
                    await runner.RunAsync(ev => HandlePollEventAsync(ev, interactiveHost: null), runCts.Token)
                        .ConfigureAwait(false);
                }
                else
                {
                    await using var host = new InteractiveRunHost(
                        manifest,
                        sessionGuid,
                        runner,
                        writer,
                        catalog,
                        noticeQueue!,
                        obs.Telemetry,
                        obs.CommandLogger,
                        obs.Redactor,
                        runtime.TimeProvider,
                        globalReadOnly);
                    delegatingDiagnosticsSink!.OnCompleted = host.OnDiagnostics;

                    using var pollingCts = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token);
                    var woOnlyConnections = manifest.EnabledTargetServers
                        .Where(static s => s.Tags.All(static t => t.Definition.Access == TagAccess.Wo))
                        .Select(s => runner.GetConnection(s.Name))
                        .Distinct()
                        .ToList();

                    var backgroundTasks = new List<Task>(1 + woOnlyConnections.Count)
                    {
                        Task.Run(() => runner.RunAsync(ev => HandlePollEventAsync(ev, host), pollingCts.Token), CancellationToken.None),
                    };
                    foreach (var woConnection in woOnlyConnections)
                    {
                        backgroundTasks.Add(Task.Run(() => woConnection.EnsureInitialConnectAsync(pollingCts.Token), CancellationToken.None));
                    }

                    var backgroundTask = Task.WhenAll(backgroundTasks);

                    try
                    {
                        var completionProvider = new ReplCompletionProvider(host);
                        await using var lineReader = runtime.CreateReplLineReader is not null
                            ? runtime.CreateReplLineReader(completionProvider)
                            : new PrettyPromptReplLineReader(completionProvider);

                        var engine = new InteractiveCommandEngine(
                            host,
                            obs,
                            format,
                            stripAnsi,
                            outputWriter,
                            errorWriter,
                            runtime,
                            initialExitCode: ExitCodes.Success,
                            commandName: "run");

                        await engine.RunAsync(lineReader, runCts.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        await pollingCts.CancelAsync().ConfigureAwait(false);
                        try
                        {
                            await backgroundTask.ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (pollingCts.IsCancellationRequested)
                        {
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (runCts.IsCancellationRequested)
            {
                if (Volatile.Read(ref fatalDbFailure) is { } fatalEx)
                {
                    finalStatus = SessionStatus.Failed;
                    var redacted = obs.Redactor.Redact(fatalEx.Message);
                    errorWriter.WriteLine($"Error: Fatal database error: {redacted}");
                    errorWriter.Flush();
                    exitCode = ExitCodes.DatabaseError;
                }
                else
                {
                    // Spec §7.5: clean SIGINT/SIGTERM stop of continuous run exits 0.
                    finalStatus = SessionStatus.Completed;
                    exitCode = ExitCodes.Success;
                }
            }
            catch (Exception ex)
            {
                finalStatus = SessionStatus.Failed;
                var redacted = obs.Redactor.Redact(ex.Message);
                IpsLogMessages.CliUnexpectedError(obs.CommandLogger, redacted);
                errorWriter.WriteLine($"Error: {redacted}");
                errorWriter.Flush();
                exitCode = ExitCodes.UnexpectedError;
            }
            finally
            {
                if (writer is not null)
                {
                    var completeExit = await CompleteAndDisposeAsync(writer, repository, resolvedDbOptions, finalStatus, runtime, obs)
                        .ConfigureAwait(false);
                    if (completeExit != ExitCodes.Success && exitCode == ExitCodes.Success)
                    {
                        exitCode = completeExit;
                    }
                }

                IpsLogMessages.SessionStopped(obs.CommandLogger, sessionId, manifest.SessionName);
                noticeQueue?.Flush(errorWriter);
            }

            return exitCode;
        });

        return command;
    }

    private sealed class DelegatingDiagnosticsSink(IModbusDiagnosticsSink inner) : IModbusDiagnosticsSink
    {
        public Action<ModbusTransactionDiagnostics>? OnCompleted { get; set; }

        public void OnTransactionCompleted(ModbusTransactionDiagnostics diagnostics)
        {
            inner.OnTransactionCompleted(diagnostics);
            OnCompleted?.Invoke(diagnostics);
        }
    }

    private static async Task<int> CompleteAndDisposeAsync(
        TagHistoryWriter? writer,
        ITagHistoryRepository? repository,
        DatabaseOptions? dbOptions,
        string finalStatus,
        CliRuntimeContext runtime,
        ObservabilityRuntime obs)
    {
        var exitCode = ExitCodes.Success;
        if (writer is not null)
        {
            var timeoutMs = dbOptions?.ShutdownFlushTimeoutMs ?? DatabaseDefaults.ShutdownFlushTimeoutMs;
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs), runtime.TimeProvider);
            using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, runtime.ForceAbortToken);

            try
            {
                await writer.CompleteAsync(finalStatus, shutdownCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var redacted = obs.Redactor.Redact(ex.Message);
                IpsLogMessages.DbOperationFailed(obs.CommandLogger, "complete_session", redacted);
                exitCode = ExitCodes.DatabaseError;
            }
        }

        await DisposePersistenceAsync(writer, repository).ConfigureAwait(false);
        return exitCode;
    }

    private static async Task DisposePersistenceAsync(TagHistoryWriter? writer, ITagHistoryRepository? repository)
    {
        if (writer is not null)
        {
            await writer.DisposeAsync().ConfigureAwait(false);
        }

        if (repository is not null)
        {
            await repository.DisposeAsync().ConfigureAwait(false);
        }
    }
}
