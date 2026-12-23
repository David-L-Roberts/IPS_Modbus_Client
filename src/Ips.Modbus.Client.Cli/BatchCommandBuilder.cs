using System.CommandLine;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Batch;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.Client.Persistence;
using Microsoft.Extensions.Logging;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Builds and executes the declarative <c>batch</c> subcommand supporting collect-all upfront safety
/// gating, single upfront write confirmation, offline <c>--dry-run</c>, multiplexed background polling,
/// auto-DB Session auditing with <c>--no-db</c> override, and isolated <c>--out</c>/<c>--poll-out</c>
/// outputs (spec §7.1, §7.4–§7.5, §9.1–§9.4, §10.2, §10.4).
/// </summary>
internal static class BatchCommandBuilder
{
    public static Command Build(GlobalCliOptions globalOptions, CliRuntimeContext runtime)
    {
        var batchFileArg = new Argument<string>("batch-file")
        {
            Description = "Path to the JSONC Batch Script file.",
        };

        var manifestOption = new Option<string?>("--manifest")
        {
            Description = "Path to the Session Manifest JSONC file (overrides \"manifest\" inside the Batch Script).",
        };
        var yesOption = new Option<bool>("--yes", "-y", "--force")
        {
            Description = "Skip the single upfront write confirmation prompt for batches containing write steps.",
        };
        var verifyOption = new Option<bool>("--verify")
        {
            Description = "Force read-back verification on every write step (overrides batch verify_writes and per-step verify; rejects WO writes).",
        };
        var continueOnErrorOption = new Option<bool>("--continue-on-error")
        {
            Description = "Override batch on_error to continue after step failures (still aborts with exit 2 on upfront validation/policy errors).",
        };
        var dryRunOption = new Option<bool>("--dry-run")
        {
            Description = "Validate and print the resolved execution plan offline with zero TCP or database connections.",
        };
        var noDbOption = new Option<bool>("--no-db")
        {
            Description = "Disable automatic TimescaleDB Session persistence even when the Session Manifest enables Tag history.",
        };
        var outOption = new Option<string?>("--out")
        {
            Description = "Write batch step report rows to a file (.csv, .ndjson, .jsonl) independently of --format.",
        };
        var outFormatOption = new Option<string?>("--out-format")
        {
            Description = "Override --out file format: csv or ndjson.",
        };
        var outOverwriteOption = new Option<bool>("--out-overwrite")
        {
            Description = "Truncate and overwrite --out instead of appending.",
        };
        var pollOutOption = new Option<string?>("--poll-out")
        {
            Description = "Write background poll Tag Samples to a separate file (.csv, .ndjson, .jsonl), isolated from stdout/--out.",
        };
        var pollOutFormatOption = new Option<string?>("--poll-out-format")
        {
            Description = "Override --poll-out file format: csv or ndjson.",
        };
        var pollOutOverwriteOption = new Option<bool>("--poll-out-overwrite")
        {
            Description = "Truncate and overwrite --poll-out instead of appending.",
        };

        var dbOptions = new DbCliOptions();
        var command = new Command("batch", "Execute a declarative JSONC Batch Script paired with a Session Manifest.")
        {
            batchFileArg,
            manifestOption,
            yesOption,
            verifyOption,
            continueOnErrorOption,
            dryRunOption,
            noDbOption,
            outOption,
            outFormatOption,
            outOverwriteOption,
            pollOutOption,
            pollOutFormatOption,
            pollOutOverwriteOption,
        };
        dbOptions.AddConnectionOptions(command, recursive: false);
        dbOptions.AddRuntimeOptions(command);

        command.SetAction(async (parseResult, ct) =>
        {
            var outputWriter = parseResult.InvocationConfiguration.Output;
            var errorWriter = parseResult.InvocationConfiguration.Error;
            var rawObsValues = globalOptions.GetObservabilityValues(parseResult);
            var fallbackRedactor = ObservabilityHost.CreateRedactor(runtime, rawObsValues.RawArgs);

            var formatText = parseResult.GetValue(globalOptions.Format);
            if (!CliParsingHelpers.TryParseOutputFormat(formatText, out var format))
            {
                errorWriter.WriteLine($"Error: Invalid --format '{formatText}'. Expected table, json, ndjson, or csv.");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            var outPath = parseResult.GetValue(outOption);
            var outFormatText = parseResult.GetValue(outFormatOption);
            if (string.IsNullOrWhiteSpace(outPath) && !string.IsNullOrWhiteSpace(outFormatText))
            {
                errorWriter.WriteLine("Error: --out-format requires --out <path>.");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            var pollOutPath = parseResult.GetValue(pollOutOption);
            var pollOutFormatText = parseResult.GetValue(pollOutFormatOption);
            if (string.IsNullOrWhiteSpace(pollOutPath) && !string.IsNullOrWhiteSpace(pollOutFormatText))
            {
                errorWriter.WriteLine("Error: --poll-out-format requires --poll-out <path>.");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            if (!string.IsNullOrWhiteSpace(outPath)
                && !string.IsNullOrWhiteSpace(pollOutPath)
                && string.Equals(Path.GetFullPath(outPath.Trim()), Path.GetFullPath(pollOutPath.Trim()), StringComparison.OrdinalIgnoreCase))
            {
                errorWriter.WriteLine("Error: --out and --poll-out must point to different files to keep step reports and poll samples isolated.");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            var batchPath = parseResult.GetValue(batchFileArg);
            if (string.IsNullOrWhiteSpace(batchPath))
            {
                errorWriter.WriteLine("Error: <batch-file> path cannot be empty.");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            var cliManifestPath = parseResult.GetValue(manifestOption);
            var policy = new BatchPolicyOptions(
                GlobalReadOnly: parseResult.GetValue(globalOptions.ReadOnly),
                ForceVerifyWrites: parseResult.GetValue(verifyOption),
                ContinueOnErrorOverride: parseResult.GetValue(continueOnErrorOption));

            // Collect-all upfront validation & policy gate before any TCP or DB connection (spec §9.3).
            var loadResult = BatchScriptLoader.LoadFromFile(
                batchPath,
                string.IsNullOrWhiteSpace(cliManifestPath) ? null : cliManifestPath.Trim(),
                policy);
            if (!loadResult.IsValid)
            {
                errorWriter.WriteLine($"Error: {fallbackRedactor.Redact(CliParsingHelpers.FormatValidationErrors(loadResult.Errors))}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            var batch = loadResult.Batch!;
            var manifest = batch.Manifest;
            var noColor = parseResult.GetValue(globalOptions.NoColor);
            var stripAnsi = runtime.IsOutputRedirected || noColor || !string.IsNullOrEmpty(runtime.GetNoColorValue());

            // Offline zero-network, zero-DB --dry-run (spec §9.3).
            if (parseResult.GetValue(dryRunOption))
            {
                if (!ObservabilityHost.TryCreate("batch", rawObsValues, runtime, errorWriter, out var dryObs, out var dryObsError))
                {
                    errorWriter.WriteLine($"Error: {fallbackRedactor.Redact(dryObsError)}");
                    errorWriter.Flush();
                    return ExitCodes.ValidationError;
                }

                await using var _ = dryObs!;
                var plan = BatchRunner.BuildDryRunPlan(batch, runtime.TimeProvider.GetUtcNow());
                using var drySink = new BatchOutputSink(outputWriter, format, stripAnsi);
                drySink.WriteDryRunPlan(plan);
                return ExitCodes.Success;
            }

            // Single upfront confirmation prompt if >= 1 write step and --yes/-y/--force absent (spec §9.3).
            var skipConfirm = parseResult.GetValue(yesOption);
            if (batch.WriteSteps.Count > 0 && !skipConfirm)
            {
                if (runtime.IsInputRedirected)
                {
                    errorWriter.WriteLine(
                        $"Error: Interactive confirmation required for {batch.WriteSteps.Count} write step(s), " +
                        "but stdin is redirected. Re-run with --yes (-y / --force) to confirm.");
                    errorWriter.Flush();
                    return ExitCodes.ValidationError;
                }

                BatchConfirmationWriter.WriteSummaryAndPrompt(errorWriter, batch);
                var answer = (runtime.InputReader ?? TextReader.Null).ReadLine()?.Trim();
                if (!WriteRequestHelpers.IsConfirmed(answer))
                {
                    errorWriter.WriteLine("Batch cancelled.");
                    errorWriter.Flush();
                    return ExitCodes.ValidationError;
                }
            }

            // Auto-DB activation unless --no-db is passed (spec §9.4).
            var noDb = parseResult.GetValue(noDbOption);
            var dbActive = !noDb && manifest.HasActiveTagHistory;
            var sessionGuid = dbActive ? UuidV7.NewGuid(runtime.TimeProvider) : (Guid?)null;
            var sessionId = sessionGuid?.ToString("D");

            DatabaseOptions? resolvedDbOptions = null;
            IReadOnlyList<string>? dbSecrets = null;
            if (dbActive)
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
                    errorWriter.WriteLine(
                        "Error: Tag history is enabled in the Session Manifest, but database configuration is missing. " +
                        "Configure TimescaleDB or pass --no-db to run without database persistence.");
                    errorWriter.Flush();
                    return ExitCodes.DatabaseError;
                }

                resolvedDbOptions = dbResolution.Options;
            }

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

            if (!ObservabilityHost.TryCreate(
                "batch",
                effectiveObsValues,
                runtime,
                errorWriter,
                out var observability,
                out var obsError,
                sessionId: sessionId,
                sessionName: dbActive ? manifest.SessionName : null,
                additionalSecrets: dbSecrets))
            {
                errorWriter.WriteLine($"Error: {fallbackRedactor.Redact(obsError)}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            await using var obs = observability!;

            if (batch.WriteSteps.Count > 0 && !skipConfirm && obs.CommandLogger.IsEnabled(LogLevel.Information))
            {
                // Already accepted above; record audit outcome at Information level.
                var writesLabel = $"writes={batch.WriteSteps.Count}";
                IpsLogMessages.WriteConfirmationOutcome(obs.CommandLogger, "accepted", batch.Name, writesLabel, "batch");
            }

            // Open --out (batch step report) and --poll-out (background poll samples) handles before connecting.
            BatchOutFileHandle? outFile = null;
            if (!string.IsNullOrWhiteSpace(outPath)
                && !BatchOutFileHandle.TryOpen(outPath, outFormatText, parseResult.GetValue(outOverwriteOption), out outFile, out var outError))
            {
                errorWriter.WriteLine($"Error: {obs.Redactor.Redact(outError)}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            OutFileHandle? pollOutFile = null;
            if (!CliParsingHelpers.TryOpenOptionalOutFile(
                runtime,
                pollOutPath,
                pollOutFormatText,
                parseResult.GetValue(pollOutOverwriteOption),
                out pollOutFile,
                out var pollOutError))
            {
                outFile?.Dispose();
                errorWriter.WriteLine($"Error: {obs.Redactor.Redact(pollOutError)}");
                errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            ITagHistoryRepository? repository = null;
            TagHistoryWriter? writer = null;
            SessionTagCatalog? catalog = null;
            TagHistoryFilter? historyFilter = null;
            Exception? fatalDbFailure = null;
            using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            if (resolvedDbOptions is not null && sessionGuid is not null)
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

                catalog = SessionTagCatalog.BuildFromManifest(sessionGuid.Value, manifest);
                var sessionRecord = new SessionRecord(
                    sessionGuid.Value,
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
                        batchCts.Cancel();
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
                    outFile?.Dispose();
                    pollOutFile?.Dispose();
                    await DisposePersistenceAsync(writer, repository).ConfigureAwait(false);
                    return ExitCodes.Interrupted;
                }
                catch (Exception ex)
                {
                    var redacted = obs.Redactor.Redact(ex.Message);
                    IpsLogMessages.DbOperationFailed(obs.CommandLogger, "register_session", redacted);
                    errorWriter.WriteLine($"Error: Failed to connect/register Session in TimescaleDB: {redacted}");
                    errorWriter.Flush();
                    outFile?.Dispose();
                    pollOutFile?.Dispose();
                    await DisposePersistenceAsync(writer, repository).ConfigureAwait(false);
                    return ExitCodes.DatabaseError;
                }

                historyFilter = TagHistoryFilter.FromCatalog(sessionGuid.Value, catalog);
            }

            using var stepSink = new BatchOutputSink(outputWriter, format, stripAnsi, outFile);
            using var pollSink = pollOutFile is not null
                ? new RunOutputSink(
                    outputWriter,
                    errorWriter,
                    OutputFormat.Ndjson,
                    stripAnsi,
                    pollOutFile,
                    obs.CommandLogger,
                    obs.Redactor,
                    writeStdout: false)
                : null;

            await using var runner = new BatchRunner(
                batch,
                sessionId,
                sessionGuid,
                runtime.Connector,
                runtime.TimeProvider,
                obs.DiagnosticsSink,
                writer,
                catalog,
                historyFilter,
                obs.Telemetry,
                obs.CommandLogger,
                obs.Redactor);

            var exitCode = ExitCodes.UnexpectedError;
            try
            {
                var result = await runner.ExecuteAsync(
                    onStepCompleted: step =>
                    {
                        stepSink.WriteStep(step);
                        return Task.CompletedTask;
                    },
                    onPollCycle: ev =>
                    {
                        pollSink?.WriteCycle(ev.Cycle);
                        return Task.CompletedTask;
                    },
                    cancellationReasonProvider: () =>
                    {
                        var fatal = Volatile.Read(ref fatalDbFailure);
                        return fatal is null
                            ? null
                            : ("DatabaseError", obs.Redactor.Redact(fatal.Message), ExitCodes.DatabaseError);
                    },
                    cancellationToken: batchCts.Token).ConfigureAwait(false);

                if (Volatile.Read(ref fatalDbFailure) is { } fatalEx)
                {
                    var redactedFatal = obs.Redactor.Redact(fatalEx.Message);
                    errorWriter.WriteLine($"Error: Fatal database error: {redactedFatal}");
                    errorWriter.Flush();
                    exitCode = ExitCodes.DatabaseError;
                    result = result with { Succeeded = false, ExitCode = exitCode };
                }
                else
                {
                    exitCode = result.ExitCode;
                }

                stepSink.WriteSummary(result);
            }
            catch (Exception ex)
            {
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
                    var finalStatus = exitCode == ExitCodes.Success ? SessionStatus.Completed : SessionStatus.Failed;
                    var timeoutMs = resolvedDbOptions?.ShutdownFlushTimeoutMs ?? DatabaseDefaults.ShutdownFlushTimeoutMs;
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
                        if (exitCode == ExitCodes.Success)
                        {
                            exitCode = ExitCodes.DatabaseError;
                        }
                    }

                    await DisposePersistenceAsync(writer, repository).ConfigureAwait(false);
                }
            }

            return exitCode;
        });

        return command;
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
