using System.Text;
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
/// Pre-flight validated and opened <c>--out</c> file handle. For <c>bench</c>, nothing is written
/// during measurement so disk I/O never skews latency; only the final summary record is flushed at completion.
/// </summary>
public sealed class OutFileHandle : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly bool _overwrite;
    private bool _disposed;

    private OutFileHandle(string path, DataStreamOutFormat format, bool isEmptyAtOpen, bool overwrite, StreamWriter writer)
    {
        Path = path;
        Format = format;
        IsEmptyAtOpen = isEmptyAtOpen;
        _overwrite = overwrite;
        _writer = writer;
    }

    public string Path { get; }

    public DataStreamOutFormat Format { get; }

    public bool IsEmptyAtOpen { get; }

    public static bool TryOpen(
        string outPath,
        string? outFormatText,
        bool overwrite,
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
            // truncation happens only once the benchmark finishes and writes the final summary.
            var mode = overwrite ? FileMode.OpenOrCreate : FileMode.Append;
            var stream = new FileStream(trimmedPath, mode, FileAccess.Write, FileShare.Read);
            var isEmpty = overwrite || stream.Length == 0;
            var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            handle = new OutFileHandle(trimmedPath, format, isEmpty, overwrite, writer);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = $"Failed to open --out file '{trimmedPath}': {ex.Message}";
            return false;
        }
    }

    public void WriteBenchSummary(BenchResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_overwrite)
        {
            _writer.BaseStream.SetLength(0);
            _writer.BaseStream.Position = 0;
        }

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
