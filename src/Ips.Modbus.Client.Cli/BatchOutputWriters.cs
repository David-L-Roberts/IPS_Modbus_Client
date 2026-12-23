using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Batch;
using Spectre.Console;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Confirmation summary preview, <c>--out</c> stream handle, and isolated <c>stdout</c> formatters
/// (<c>table</c>, <c>json</c>, <c>ndjson</c>, <c>csv</c>) for <c>ipsModbusClient batch</c> (spec §9.3–§9.4).
/// </summary>
internal static class BatchConfirmationWriter
{
    public static void WriteSummaryAndPrompt(TextWriter errorWriter, BatchScript batch)
    {
        ArgumentNullException.ThrowIfNull(errorWriter);
        ArgumentNullException.ThrowIfNull(batch);

        errorWriter.WriteLine($"Planned writes ({batch.WriteSteps.Count}):");
        foreach (var write in batch.WriteSteps)
        {
            var req = write.WriteRequest;
            var fcText = $"0x{((byte)req.EffectiveFunctionCode).ToString("X2", CultureInfo.InvariantCulture)}";
            var valText = req.RequestedValues is { Count: > 0 }
                ? CliOutputFormatting.FormatValueList(req.RequestedValues)
                : req.RequestedMaskText ?? string.Empty;
            var unitSuffix = !req.RawBypass && !string.IsNullOrEmpty(req.Units) ? $" {req.Units}" : string.Empty;
            var tagPart = write.ResolvedTag is not null ? $" tag={write.ResolvedTag.TagName}" : string.Empty;
            var verifyPart = req.Verify ? " [verify]" : string.Empty;

            errorWriter.WriteLine(
                $"  [{write.Index}] {write.Name}: target={write.TargetServer.Name} ({req.ConnectionOptions.TargetDisplay} uid={req.UnitId}){tagPart} addr={req.Address} fc={fcText} value={valText}{unitSuffix} raw={req.RawHex}{verifyPart}");
        }

        errorWriter.Write($"Execute {batch.WriteSteps.Count} write(s)? [y/N]: ");
        errorWriter.Flush();
    }
}

/// <summary>
/// Dedicated file handle for batch step <c>--out</c> reporting (strictly isolated from background poll <c>--poll-out</c>).
/// </summary>
internal sealed class BatchOutFileHandle : IDisposable
{
    private readonly TextWriter _writer;
    private readonly bool _overwrite;
    private bool _hasTruncated;
    private bool _csvHeaderWritten;
    private bool _disposed;

    private BatchOutFileHandle(
        string path,
        DataStreamOutFormat format,
        bool isEmptyAtOpen,
        bool overwrite,
        TextWriter writer)
    {
        Path = path;
        Format = format;
        _overwrite = overwrite;
        _writer = writer;
        _csvHeaderWritten = !isEmptyAtOpen;
    }

    public string Path { get; }

    public DataStreamOutFormat Format { get; }

    public static bool TryOpen(
        string outPath,
        string? outFormatText,
        bool overwrite,
        out BatchOutFileHandle? handle,
        out string? error)
    {
        handle = null;
        if (string.IsNullOrWhiteSpace(outPath))
        {
            error = "--out path cannot be empty.";
            return false;
        }

        var trimmed = outPath.Trim();
        if (!TryResolveFormat(trimmed, outFormatText, out var format, out error))
        {
            return false;
        }

        try
        {
            var mode = overwrite ? FileMode.OpenOrCreate : FileMode.Append;
            var stream = new FileStream(trimmed, mode, FileAccess.Write, FileShare.Read);
            var isEmpty = overwrite || stream.Length == 0;
            var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            handle = new BatchOutFileHandle(trimmed, format, isEmpty, overwrite, writer);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = $"Failed to open --out file '{trimmed}': {ex.Message}";
            return false;
        }
    }

    public void WriteStep(BatchStepResult step)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureTruncatedIfNeeded();

        if (Format == DataStreamOutFormat.Ndjson)
        {
            BatchOutputFormatting.WriteStepNdjson(_writer, step, flush: true);
        }
        else
        {
            BatchOutputFormatting.WriteStepCsv(_writer, step, includeHeader: !_csvHeaderWritten, flush: true);
            _csvHeaderWritten = true;
        }
    }

    public void WriteSummary(BatchRunResult result)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureTruncatedIfNeeded();

        if (Format == DataStreamOutFormat.Ndjson)
        {
            BatchOutputFormatting.WriteSummaryNdjson(_writer, result, flush: true);
        }
        else
        {
            if (!_csvHeaderWritten)
            {
                BatchOutputFormatting.WriteCsvHeader(_writer, flush: true);
                _csvHeaderWritten = true;
            }
            else
            {
                _writer.Flush();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _writer.Dispose();
    }

    private void EnsureTruncatedIfNeeded()
    {
        if (!_overwrite || _hasTruncated)
        {
            return;
        }

        _hasTruncated = true;
        if (_writer is StreamWriter streamWriter && streamWriter.BaseStream.CanSeek)
        {
            streamWriter.BaseStream.SetLength(0);
            streamWriter.BaseStream.Position = 0;
        }

        _csvHeaderWritten = false;
    }

    private static bool TryResolveFormat(
        string path,
        string? outFormatText,
        out DataStreamOutFormat format,
        out string? error)
    {
        format = DataStreamOutFormat.Ndjson;
        if (!string.IsNullOrWhiteSpace(outFormatText))
        {
            switch (outFormatText.Trim().ToLowerInvariant())
            {
                case "csv":
                    format = DataStreamOutFormat.Csv;
                    error = null;
                    return true;
                case "ndjson":
                    format = DataStreamOutFormat.Ndjson;
                    error = null;
                    return true;
                default:
                    error = $"Invalid --out-format '{outFormatText}'. Expected csv or ndjson.";
                    return false;
            }
        }

        var ext = System.IO.Path.GetExtension(path);
        if (string.Equals(ext, ".csv", StringComparison.OrdinalIgnoreCase))
        {
            format = DataStreamOutFormat.Csv;
            error = null;
            return true;
        }

        if (string.Equals(ext, ".ndjson", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            format = DataStreamOutFormat.Ndjson;
            error = null;
            return true;
        }

        error = $"Cannot infer --out format from extension '{ext}'. Use .csv, .ndjson, .jsonl, or specify --out-format <csv|ndjson>.";
        return false;
    }
}

/// <summary>
/// Thread-safe batch step &amp; summary sink writing exclusively to <c>stdout</c> and optional <c>--out</c>.
/// </summary>
internal sealed class BatchOutputSink : IDisposable
{
    private readonly TextWriter _outputWriter;
    private readonly OutputFormat _format;
    private readonly bool _stripAnsi;
    private readonly BatchOutFileHandle? _outFile;
    private readonly object _gate = new();
    private bool _tableHeaderWritten;
    private bool _csvHeaderWritten;
    private bool _disposed;

    public BatchOutputSink(
        TextWriter outputWriter,
        OutputFormat format,
        bool stripAnsi,
        BatchOutFileHandle? outFile = null)
    {
        _outputWriter = outputWriter;
        _format = format;
        _stripAnsi = stripAnsi;
        _outFile = outFile;
    }

    public void WriteStep(BatchStepResult step)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            switch (_format)
            {
                case OutputFormat.Table:
                    if (!_tableHeaderWritten)
                    {
                        _outputWriter.WriteLine($"{"Step",-5} {"Name",-18} {"Op",-13} {"Target/Tag",-22} {"Status",-8} {"Duration",-10} Detail");
                        _tableHeaderWritten = true;
                    }

                    var targetTag = !string.IsNullOrEmpty(step.Tag)
                        ? step.Tag
                        : (!string.IsNullOrEmpty(step.Target) ? step.Target : "-");
                    var durationText = $"{step.DurationMs.ToString("F1", CultureInfo.InvariantCulture)}ms";
                    var statusText = BatchTokens.ToStatusToken(step.Status).ToUpperInvariant();
                    _outputWriter.WriteLine(
                        $"{step.StepIndex.ToString(CultureInfo.InvariantCulture),-5} {Truncate(step.StepName, 18),-18} {step.Op,-13} {Truncate(targetTag, 22),-22} {statusText,-8} {durationText,-10} {step.Detail ?? string.Empty}");
                    _outputWriter.Flush();
                    break;

                case OutputFormat.Ndjson:
                    BatchOutputFormatting.WriteStepNdjson(_outputWriter, step, flush: true);
                    break;

                case OutputFormat.Csv:
                    BatchOutputFormatting.WriteStepCsv(_outputWriter, step, includeHeader: !_csvHeaderWritten, flush: true);
                    _csvHeaderWritten = true;
                    break;

                case OutputFormat.Json:
                    // Emitted as a single envelope in WriteSummary.
                    break;
            }

            _outFile?.WriteStep(step);
        }
    }

    public void WriteSummary(BatchRunResult result)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            switch (_format)
            {
                case OutputFormat.Table:
                    WriteTableSummary(result);
                    break;
                case OutputFormat.Json:
                    BatchOutputFormatting.WriteEnvelopeJson(_outputWriter, result);
                    break;
                case OutputFormat.Ndjson:
                    BatchOutputFormatting.WriteSummaryNdjson(_outputWriter, result, flush: true);
                    break;
                case OutputFormat.Csv:
                    if (!_csvHeaderWritten)
                    {
                        BatchOutputFormatting.WriteCsvHeader(_outputWriter, flush: true);
                        _csvHeaderWritten = true;
                    }
                    else
                    {
                        _outputWriter.Flush();
                    }

                    break;
            }

            _outFile?.WriteSummary(result);
        }
    }

    public void WriteDryRunPlan(BatchRunResult plan)
    {
        if (_format == OutputFormat.Json)
        {
            WriteSummary(plan);
            return;
        }

        foreach (var step in plan.Steps)
        {
            WriteStep(step);
        }

        WriteSummary(plan);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _outputWriter.Flush();
            _outFile?.Dispose();
        }
    }

    private void WriteTableSummary(BatchRunResult result)
    {
        var settings = new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(_outputWriter),
            Ansi = _stripAnsi ? AnsiSupport.No : AnsiSupport.Yes,
            ColorSystem = _stripAnsi ? ColorSystemSupport.NoColors : ColorSystemSupport.Detect,
            Interactive = InteractionSupport.No,
        };
        var console = AnsiConsole.Create(settings);

        var table = new Table
        {
            Border = _stripAnsi ? TableBorder.Ascii : TableBorder.Rounded,
        };
        table.AddColumn("Field");
        table.AddColumn("Value");
        table.AddRow("Batch", Markup.Escape(result.BatchName));
        if (result.DryRun)
        {
            table.AddRow("Mode", "DRY-RUN (0 network / 0 DB)");
        }
        else
        {
            table.AddRow("Status", result.Succeeded ? "PASSED" : $"FAILED (exit {result.ExitCode})");
            table.AddRow("Steps", $"total={result.Counts.Total} passed={result.Counts.Passed} failed={result.Counts.Failed} skipped={result.Counts.Skipped}");
            table.AddRow("Duration", $"{result.DurationMs.ToString("F1", CultureInfo.InvariantCulture)} ms");
        }

        if (!string.IsNullOrEmpty(result.SessionId))
        {
            table.AddRow("Session ID", Markup.Escape(result.SessionId));
        }

        console.Write(table);
        _outputWriter.Flush();
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..(maxLen - 1)] + "…";
}

internal static class BatchOutputFormatting
{
    public const string CsvHeader =
        "step_index,step_name,op,target,tag,address,status,duration_ms,value,raw_hex,units,expected,verified,error_category,error";

    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var opts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            WriteIndented = false,
        };
        opts.Converters.Add(new DecodedModbusValueJsonConverter());
        return opts;
    }

    public static void WriteCsvHeader(TextWriter writer, bool flush)
    {
        writer.WriteLine(CsvHeader);
        if (flush)
        {
            writer.Flush();
        }
    }

    public static void WriteStepCsv(TextWriter writer, BatchStepResult step, bool includeHeader, bool flush)
    {
        if (includeHeader)
        {
            writer.WriteLine(CsvHeader);
        }

        var statusToken = BatchTokens.ToStatusToken(step.Status);
        var durationStr = step.DurationMs.ToString(CultureInfo.InvariantCulture);
        var verifiedStr = step.Verified?.ToString().ToLowerInvariant() ?? string.Empty;

        // Expand multi-Tag bulk read steps to one row per Tag (spec §9.4).
        if (step.Op == "read" && step.Items is { Count: > 0 } items && (step.Tag is null || items.Count > 1))
        {
            foreach (var item in items)
            {
                var itemStatus = item.Quality == SampleQuality.Good ? "passed" : "failed";
                string[] row =
                [
                    step.StepIndex.ToString(CultureInfo.InvariantCulture),
                    step.StepName,
                    step.Op,
                    item.Target,
                    item.Tag ?? string.Empty,
                    item.Address,
                    itemStatus,
                    durationStr,
                    item.Value?.ToInvariantString() ?? string.Empty,
                    item.RawHex ?? string.Empty,
                    item.Units ?? string.Empty,
                    step.Expected ?? string.Empty,
                    verifiedStr,
                    item.Quality == SampleQuality.Good ? string.Empty : item.Quality.ToString(),
                    item.QualityDetail ?? string.Empty,
                ];
                writer.WriteLine(string.Join(',', row.Select(CliParsingHelpers.EscapeCsvField)));
            }
        }
        else
        {
            string[] row =
            [
                step.StepIndex.ToString(CultureInfo.InvariantCulture),
                step.StepName,
                step.Op,
                step.Target ?? string.Empty,
                step.Tag ?? string.Empty,
                step.Address ?? string.Empty,
                statusToken,
                durationStr,
                step.Value ?? string.Empty,
                step.RawHex ?? string.Empty,
                step.Units ?? string.Empty,
                step.Expected ?? string.Empty,
                verifiedStr,
                step.ErrorCategory ?? string.Empty,
                step.Error ?? string.Empty,
            ];
            writer.WriteLine(string.Join(',', row.Select(CliParsingHelpers.EscapeCsvField)));
        }

        if (flush)
        {
            writer.Flush();
        }
    }

    public static void WriteStepNdjson(TextWriter writer, BatchStepResult step, bool flush)
    {
        var dto = ToStepDto(step, recordType: "step");
        writer.WriteLine(JsonSerializer.Serialize(dto, JsonOptions));
        if (flush)
        {
            writer.Flush();
        }
    }

    public static void WriteSummaryNdjson(TextWriter writer, BatchRunResult result, bool flush)
    {
        var dto = new BatchSummaryNdjsonDto(
            RecordType: "summary",
            result.SchemaVersion,
            result.BatchName,
            result.ManifestPath,
            result.SessionId,
            result.DryRun,
            CliOutputFormatting.FormatUtcTimestamp(result.StartedAt),
            CliOutputFormatting.FormatUtcTimestamp(result.EndedAt),
            result.DurationMs,
            result.OnError,
            result.Succeeded,
            result.ExitCode,
            new BatchCountsDto(result.Counts.Total, result.Counts.Passed, result.Counts.Failed, result.Counts.Skipped));
        writer.WriteLine(JsonSerializer.Serialize(dto, JsonOptions));
        if (flush)
        {
            writer.Flush();
        }
    }

    public static void WriteEnvelopeJson(TextWriter writer, BatchRunResult result)
    {
        var dto = new BatchEnvelopeDto(
            result.SchemaVersion,
            result.BatchName,
            result.ManifestPath,
            result.SessionId,
            result.DryRun,
            CliOutputFormatting.FormatUtcTimestamp(result.StartedAt),
            CliOutputFormatting.FormatUtcTimestamp(result.EndedAt),
            result.DurationMs,
            result.OnError,
            result.Succeeded,
            result.ExitCode,
            new BatchCountsDto(result.Counts.Total, result.Counts.Passed, result.Counts.Failed, result.Counts.Skipped),
            result.Steps.Select(static s => ToStepDto(s, recordType: null)).ToArray());
        writer.WriteLine(JsonSerializer.Serialize(dto, JsonOptions));
        writer.Flush();
    }

    private static BatchStepDto ToStepDto(BatchStepResult step, string? recordType) => new(
        recordType,
        step.StepIndex,
        step.StepName,
        step.Op,
        step.Target,
        step.Tag,
        step.Address,
        step.FunctionCode,
        BatchTokens.ToStatusToken(step.Status),
        step.DurationMs,
        step.Value,
        step.RawHex,
        step.Units,
        step.Expected,
        step.Verified,
        step.ErrorCategory,
        step.Error,
        step.Items?.Select(static i => new SampleItemDto(
            CliOutputFormatting.FormatUtcTimestamp(i.Timestamp),
            i.SessionId,
            i.Target,
            i.UnitId,
            i.Tag,
            i.Address,
            i.DataType,
            i.RawHex,
            i.Value,
            i.Units,
            i.Quality.ToString(),
            i.QualityDetail)).ToArray());

    private sealed record BatchCountsDto(int Total, int Passed, int Failed, int Skipped);

    private sealed record BatchEnvelopeDto(
        string SchemaVersion,
        string BatchName,
        string Manifest,
        string? SessionId,
        bool DryRun,
        string StartedAt,
        string EndedAt,
        double DurationMs,
        string OnError,
        bool Succeeded,
        int ExitCode,
        BatchCountsDto Counts,
        BatchStepDto[] Steps);

    private sealed record BatchSummaryNdjsonDto(
        string RecordType,
        string SchemaVersion,
        string BatchName,
        string Manifest,
        string? SessionId,
        bool DryRun,
        string StartedAt,
        string EndedAt,
        double DurationMs,
        string OnError,
        bool Succeeded,
        int ExitCode,
        BatchCountsDto Counts);

    private sealed record BatchStepDto(
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RecordType,
        int StepIndex,
        string StepName,
        string Op,
        string? Target,
        string? Tag,
        string? Address,
        string? FunctionCode,
        string Status,
        double DurationMs,
        string? Value,
        string? RawHex,
        string? Units,
        string? Expected,
        bool? Verified,
        string? ErrorCategory,
        string? Error,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SampleItemDto[]? Items);

    private sealed record SampleItemDto(
        string Timestamp,
        string? SessionId,
        string Target,
        byte UnitId,
        string? Tag,
        string Address,
        string DataType,
        string? RawHex,
        DecodedModbusValue? Value,
        string? Units,
        string Quality,
        string? QualityDetail);
}
