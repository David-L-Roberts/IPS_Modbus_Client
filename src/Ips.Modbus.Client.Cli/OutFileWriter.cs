using System.Text;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Bench;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Supported file formats for <c>--out</c> data-stream output (spec §7.4).
/// </summary>
public enum DataStreamOutFormat
{
    Csv,
    Ndjson,
}

/// <summary>
/// Pre-flight validated and opened <c>--out</c> file handle supporting canonical sample streaming
/// (<c>read</c>, <c>poll</c>, <c>run</c>) and summary-only output (<c>bench</c>) (spec §7.4).
/// </summary>
public sealed class OutFileHandle : IDisposable
{
    private static readonly TimeSpan MaxFlushInterval = TimeSpan.FromSeconds(1);

    private readonly TextWriter _writer;
    private readonly bool _overwrite;
    private readonly TimeProvider _timeProvider;
    private bool _hasTruncated;
    private bool _csvHeaderWritten;
    private long _lastFlushTimestamp;
    private bool _disposed;

    private OutFileHandle(
        string path,
        DataStreamOutFormat format,
        bool isEmptyAtOpen,
        bool overwrite,
        TextWriter writer,
        TimeProvider timeProvider)
    {
        Path = path;
        Format = format;
        IsEmptyAtOpen = isEmptyAtOpen;
        _overwrite = overwrite;
        _writer = writer;
        _timeProvider = timeProvider;
        _csvHeaderWritten = !isEmptyAtOpen;
        _lastFlushTimestamp = timeProvider.GetTimestamp();
    }

    public string Path { get; }

    public DataStreamOutFormat Format { get; }

    public bool IsEmptyAtOpen { get; }

    public static OutFileHandle CreateForWriter(
        string path,
        DataStreamOutFormat format,
        bool isEmptyAtOpen,
        bool overwrite,
        TextWriter writer,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(writer);
        return new OutFileHandle(path, format, isEmptyAtOpen, overwrite, writer, timeProvider ?? TimeProvider.System);
    }

    public static bool TryOpen(
        string outPath,
        string? outFormatText,
        bool overwrite,
        out OutFileHandle? handle,
        out string? error) =>
        TryOpen(outPath, outFormatText, overwrite, timeProvider: null, out handle, out error);

    public static bool TryOpen(
        string outPath,
        string? outFormatText,
        bool overwrite,
        TimeProvider? timeProvider,
        out OutFileHandle? handle,
        out string? error)
    {
        handle = null;

        if (string.IsNullOrWhiteSpace(outPath))
        {
            error = "--out path cannot be empty.";
            return false;
        }

        var trimmedPath = outPath.Trim();
        if (!TryResolveFormat(trimmedPath, outFormatText, out var format, out error))
        {
            return false;
        }

        try
        {
            // Avoid truncating an existing file during pre-flight when --out-overwrite is set;
            // truncation happens only once the first write occurs.
            var mode = overwrite ? FileMode.OpenOrCreate : FileMode.Append;
            var stream = new FileStream(trimmedPath, mode, FileAccess.Write, FileShare.Read);
            var isEmpty = overwrite || stream.Length == 0;
            var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            handle = new OutFileHandle(trimmedPath, format, isEmpty, overwrite, writer, timeProvider ?? TimeProvider.System);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = $"Failed to open --out file '{trimmedPath}': {ex.Message}";
            return false;
        }
    }

    public void WriteSamples(IReadOnlyList<ReadSampleItem> samples, bool flush = true)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (samples.Count == 0)
        {
            MaybeFlush(flush);
            return;
        }

        EnsureTruncatedIfNeeded();

        switch (Format)
        {
            case DataStreamOutFormat.Ndjson:
                JsonReadOutputWriter.WriteSamplesNdjson(_writer, samples, flush: false);
                break;
            case DataStreamOutFormat.Csv:
                var includeHeader = !_csvHeaderWritten;
                CsvReadOutputWriter.WriteSamples(_writer, samples, includeHeader, flush: false);
                _csvHeaderWritten = true;
                break;
            default:
                throw new InvalidOperationException($"Unsupported --out format '{Format}'.");
        }

        MaybeFlush(flush);
    }

    public void WriteBenchSummary(BenchResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        ObjectDisposedException.ThrowIf(_disposed, this);

        EnsureTruncatedIfNeeded();

        switch (Format)
        {
            case DataStreamOutFormat.Ndjson:
                JsonBenchOutputWriter.Write(_writer, result);
                break;
            case DataStreamOutFormat.Csv:
                CsvBenchOutputWriter.Write(_writer, result, includeHeader: IsEmptyAtOpen);
                break;
            default:
                throw new InvalidOperationException($"Unsupported --out format '{Format}'.");
        }

        _lastFlushTimestamp = _timeProvider.GetTimestamp();
    }

    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _writer.Flush();
        _lastFlushTimestamp = _timeProvider.GetTimestamp();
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

    private void MaybeFlush(bool forceFlush)
    {
        if (forceFlush || _timeProvider.GetElapsedTime(_lastFlushTimestamp) >= MaxFlushInterval)
        {
            _writer.Flush();
            _lastFlushTimestamp = _timeProvider.GetTimestamp();
        }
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

        var extension = System.IO.Path.GetExtension(path);
        if (string.Equals(extension, ".csv", StringComparison.OrdinalIgnoreCase))
        {
            format = DataStreamOutFormat.Csv;
            error = null;
            return true;
        }

        if (string.Equals(extension, ".ndjson", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            format = DataStreamOutFormat.Ndjson;
            error = null;
            return true;
        }

        error = $"Cannot infer --out format from extension '{extension}'. Use .csv, .ndjson, .jsonl, or specify --out-format <csv|ndjson>.";
        return false;
    }
}
