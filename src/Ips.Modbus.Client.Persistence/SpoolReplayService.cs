using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ips.Modbus.Client.Persistence;

/// <summary>
/// Recovers pending Session directories from the local NDJSON Outage Spool by idempotently
/// upserting <c>sessions</c> and <c>session_tags</c>, replaying segments chronologically in
/// throttled <c>UNNEST</c> batches with whole-segment commit-then-delete semantics, applying
/// final completion metadata when present, and deleting each Session folder only after commit
/// (spec §6.5, §7.1, §10.2).
/// </summary>
public sealed class SpoolReplayService
{
    private readonly ISampleSpool _spool;
    private readonly ITagHistoryRepository _repository;
    private readonly DatabaseOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly IpsTelemetry? _telemetry;
    private readonly ILogger _logger;
    private readonly SecretRedactor _redactor;

    public SpoolReplayService(
        ISampleSpool spool,
        ITagHistoryRepository repository,
        DatabaseOptions options,
        TimeProvider timeProvider,
        IpsTelemetry? telemetry = null,
        ILogger? logger = null,
        SecretRedactor? redactor = null)
    {
        ArgumentNullException.ThrowIfNull(spool);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _spool = spool;
        _repository = repository;
        _options = options;
        _timeProvider = timeProvider;
        _telemetry = telemetry;
        _logger = logger ?? NullLogger.Instance;
        _redactor = redactor ?? SecretRedactor.Default;
    }

    public async Task<SpoolReplayResult> ReplayAllAsync(CancellationToken cancellationToken = default)
    {
        var pendingSessions = await _spool.ListPendingSessionsAsync(cancellationToken).ConfigureAwait(false);
        if (pendingSessions.Count == 0)
        {
            return new SpoolReplayResult(_options.SpoolDir, [], 0, 0, ErrorMessage: null);
        }

        var summaries = new List<ReplayedSessionSummary>(pendingSessions.Count);
        var succeeded = 0;
        var failed = 0;
        string? firstError = null;

        var replayActive = 1;
        _telemetry?.SetDbReplayActiveObserver(() => Volatile.Read(ref replayActive));

        try
        {
            foreach (var sessionId in pendingSessions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (summary, error) = await ReplaySessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
                summaries.Add(summary);

                if (error is null)
                {
                    succeeded++;
                }
                else
                {
                    failed++;
                    firstError ??= error;
                }
            }
        }
        finally
        {
            Volatile.Write(ref replayActive, 0);
        }

        return new SpoolReplayResult(_options.SpoolDir, summaries, succeeded, failed, firstError);
    }

    private async Task<(ReplayedSessionSummary Summary, string? Error)> ReplaySessionAsync(
        Guid sessionId,
        CancellationToken ct)
    {
        var sessionIdText = sessionId.ToString("D");
        var sessionName = sessionIdText;
        var segmentsReplayed = 0;
        var samplesReplayed = 0L;
        var writesReplayed = 0L;
        var samplesDroppedPermanent = 0L;
        var writesDroppedPermanent = 0L;
        var completionApplied = false;
        var folderDeleted = false;

        try
        {
            var metadata = await _spool.ReadSessionMetadataAsync(sessionId, ct).ConfigureAwait(false);
            if (metadata is null)
            {
                var missingMsg = $"Missing session.json metadata in Outage Spool folder for session '{sessionIdText}'.";
                IpsLogMessages.DbReplayFailed(_logger, sessionIdText, missingMsg);
                return (new ReplayedSessionSummary(sessionId, sessionName, 0, 0, 0, 0, 0, false, false), missingMsg);
            }

            sessionName = metadata.Session.SessionName;

            // 1) Idempotent sessions + session_tags upsert (ON CONFLICT DO NOTHING).
            await _repository.RegisterSessionAsync(metadata.Session, metadata.Tags, ct).ConfigureAwait(false);

            // 2) Replay segments chronologically with whole-segment commit-then-delete.
            var segments = await _spool.ListSegmentsAsync(sessionId, ct).ConfigureAwait(false);
            var replayBatchSize = Math.Max(1, _options.ReplayBatchSize);
            var replayDelay = TimeSpan.FromMilliseconds(Math.Max(0, _options.ReplayBatchDelayMs));

            foreach (var segment in segments)
            {
                ct.ThrowIfCancellationRequested();
                var recordKind = segment.Kind == SpoolSegmentKind.Samples ? "samples" : "writes";

                if (segment.Kind == SpoolSegmentKind.Writes)
                {
                    var writes = await _spool.ReadWriteSegmentAsync(sessionId, segment, ct).ConfigureAwait(false);
                    using var activity = _telemetry?.StartDbReplaySegmentActivity(
                        sessionIdText,
                        sessionName,
                        segment.SegmentId,
                        recordKind,
                        writes.Count,
                        nameof(DbWriterState.Replaying));

                    var segWritten = 0;
                    for (var offset = 0; offset < writes.Count; offset += replayBatchSize)
                    {
                        if (offset > 0 && replayDelay > TimeSpan.Zero)
                        {
                            await Task.Delay(replayDelay, _timeProvider, ct).ConfigureAwait(false);
                        }

                        var count = Math.Min(replayBatchSize, writes.Count - offset);
                        var chunk = Slice(writes, offset, count);
                        var outcome = await ExecuteWriteChunkAsync(sessionIdText, chunk, ct).ConfigureAwait(false);
                        if (outcome.Kind == ChunkOutcomeKind.Succeeded)
                        {
                            segWritten += count;
                            writesReplayed += count;
                        }
                        else if (outcome.Kind == ChunkOutcomeKind.PermanentDataDropped)
                        {
                            writesDroppedPermanent += count;
                        }
                        else
                        {
                            _telemetry?.CompleteDbReplaySegmentActivity(activity, succeeded: false, segWritten, outcome.Error);
                            return (
                                new ReplayedSessionSummary(sessionId, sessionName, segmentsReplayed, samplesReplayed, writesReplayed, samplesDroppedPermanent, writesDroppedPermanent, completionApplied, folderDeleted),
                                outcome.Error);
                        }
                    }

                    _telemetry?.CompleteDbReplaySegmentActivity(activity, succeeded: true, segWritten);
                    await _spool.DeleteSegmentAsync(sessionId, segment, ct).ConfigureAwait(false);
                    segmentsReplayed++;
                    if (_logger.IsEnabled(LogLevel.Information))
                    {
                        IpsLogMessages.DbReplaySegmentCompleted(_logger, sessionIdText, segment.SegmentId, recordKind, segWritten);
                    }
                }
                else
                {
                    var samples = await _spool.ReadSampleSegmentAsync(sessionId, segment, ct).ConfigureAwait(false);
                    using var activity = _telemetry?.StartDbReplaySegmentActivity(
                        sessionIdText,
                        sessionName,
                        segment.SegmentId,
                        recordKind,
                        samples.Count,
                        nameof(DbWriterState.Replaying));

                    var segWritten = 0;
                    for (var offset = 0; offset < samples.Count; offset += replayBatchSize)
                    {
                        if (offset > 0 && replayDelay > TimeSpan.Zero)
                        {
                            await Task.Delay(replayDelay, _timeProvider, ct).ConfigureAwait(false);
                        }

                        var count = Math.Min(replayBatchSize, samples.Count - offset);
                        var chunk = Slice(samples, offset, count);
                        var outcome = await ExecuteSampleChunkAsync(sessionIdText, chunk, ct).ConfigureAwait(false);
                        if (outcome.Kind == ChunkOutcomeKind.Succeeded)
                        {
                            segWritten += count;
                            samplesReplayed += count;
                        }
                        else if (outcome.Kind == ChunkOutcomeKind.PermanentDataDropped)
                        {
                            samplesDroppedPermanent += count;
                        }
                        else
                        {
                            _telemetry?.CompleteDbReplaySegmentActivity(activity, succeeded: false, segWritten, outcome.Error);
                            return (
                                new ReplayedSessionSummary(sessionId, sessionName, segmentsReplayed, samplesReplayed, writesReplayed, samplesDroppedPermanent, writesDroppedPermanent, completionApplied, folderDeleted),
                                outcome.Error);
                        }
                    }

                    _telemetry?.CompleteDbReplaySegmentActivity(activity, succeeded: true, segWritten);
                    await _spool.DeleteSegmentAsync(sessionId, segment, ct).ConfigureAwait(false);
                    segmentsReplayed++;
                    if (_logger.IsEnabled(LogLevel.Information))
                    {
                        IpsLogMessages.DbReplaySegmentCompleted(_logger, sessionIdText, segment.SegmentId, recordKind, segWritten);
                    }
                }
            }

            // 3) Apply completion metadata if the Session metadata recorded final ended_at / non-running status.
            if (metadata.Session.EndedAt is { } endedAt
                || !string.Equals(metadata.Session.Status, SessionStatus.Running, StringComparison.OrdinalIgnoreCase))
            {
                await _repository.UpdateSessionCompletionAsync(
                    sessionId,
                    metadata.Session.EndedAt ?? _timeProvider.GetUtcNow(),
                    metadata.Session.Status,
                    ct).ConfigureAwait(false);
                completionApplied = true;
            }

            // 4) Delete the Session folder only after all segments and completion metadata commit.
            await _spool.DeleteSessionAsync(sessionId, ct).ConfigureAwait(false);
            folderDeleted = true;

            if (_logger.IsEnabled(LogLevel.Information))
            {
                IpsLogMessages.DbReplaySessionCompleted(
                    _logger,
                    sessionIdText,
                    sessionName,
                    segmentsReplayed,
                    samplesReplayed,
                    writesReplayed);
            }

            return (
                new ReplayedSessionSummary(
                    sessionId,
                    sessionName,
                    segmentsReplayed,
                    samplesReplayed,
                    writesReplayed,
                    samplesDroppedPermanent,
                    writesDroppedPermanent,
                    completionApplied,
                    folderDeleted),
                null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var redacted = _redactor.Redact(ex.Message);
            IpsLogMessages.DbReplayFailed(_logger, sessionIdText, redacted);
            return (
                new ReplayedSessionSummary(
                    sessionId,
                    sessionName,
                    segmentsReplayed,
                    samplesReplayed,
                    writesReplayed,
                    samplesDroppedPermanent,
                    writesDroppedPermanent,
                    completionApplied,
                    folderDeleted),
                redacted);
        }
    }

    private async Task<ChunkOutcome> ExecuteSampleChunkAsync(string sessionIdText, TagSampleRecord[] chunk, CancellationToken ct)
    {
        try
        {
            await _repository.InsertTagSamplesBatchAsync(chunk, ct).ConfigureAwait(false);
            _telemetry?.RecordDbSamplesWritten(chunk.Length, nameof(DbWriterState.Replaying));
            return ChunkOutcome.Succeeded();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ClassifyChunkFailure(sessionIdText, ex, "samples", chunk.Length);
        }
    }

    private async Task<ChunkOutcome> ExecuteWriteChunkAsync(string sessionIdText, WriteAuditRecord[] chunk, CancellationToken ct)
    {
        try
        {
            await _repository.InsertWriteAuditRecordsAsync(chunk, ct).ConfigureAwait(false);
            _telemetry?.RecordDbWritesAudited(chunk.Length, "succeeded");
            return ChunkOutcome.Succeeded();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _telemetry?.RecordDbWritesAudited(chunk.Length, "failed");
            return ClassifyChunkFailure(sessionIdText, ex, "writes", chunk.Length);
        }
    }

    private ChunkOutcome ClassifyChunkFailure(string sessionIdText, Exception ex, string recordKind, int count)
    {
        var classification = DbErrorClassifier.Classify(ex);
        var redacted = _redactor.Redact(classification.Reason);

        if (classification.Category == DbErrorCategory.PermanentData)
        {
            _telemetry?.RecordDbSamplesDropped(count, "permanent");
            IpsLogMessages.DbPermanentDataError(_logger, classification.SqlState ?? string.Empty, recordKind, count, redacted);
            return ChunkOutcome.PermanentDataDropped();
        }

        if (classification.IsResourcePressure)
        {
            IpsLogMessages.DbResourcePressureAlert(_logger, classification.SqlState ?? string.Empty, redacted);
        }

        IpsLogMessages.DbReplayFailed(_logger, sessionIdText, redacted);
        return ChunkOutcome.Failed(redacted);
    }

    private static T[] Slice<T>(IReadOnlyList<T> source, int offset, int count)
    {
        var arr = new T[count];
        for (var i = 0; i < count; i++)
        {
            arr[i] = source[offset + i];
        }

        return arr;
    }

    private enum ChunkOutcomeKind
    {
        Succeeded,
        PermanentDataDropped,
        Failed,
    }

    private readonly record struct ChunkOutcome(ChunkOutcomeKind Kind, string? Error)
    {
        public static ChunkOutcome Succeeded() => new(ChunkOutcomeKind.Succeeded, null);
        public static ChunkOutcome PermanentDataDropped() => new(ChunkOutcomeKind.PermanentDataDropped, null);
        public static ChunkOutcome Failed(string error) => new(ChunkOutcomeKind.Failed, error);
    }
}
