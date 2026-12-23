using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Polling;
using Microsoft.Extensions.Logging;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Thread-safe streaming output sink for concurrent <see cref="SessionRunner"/> poll cycles,
/// writing canonical rows to <c>stdout</c> and optional <c>--out</c> while disabling <c>--out</c>
/// gracefully on mid-run disk errors (spec §7.4).
/// </summary>
internal sealed class RunOutputSink : IDisposable
{
    private readonly TextWriter _outputWriter;
    private readonly TextWriter _errorWriter;
    private readonly OutputFormat _format;
    private readonly ScrollingTablePollOutputWriter? _tableWriter;
    private readonly ILogger _logger;
    private readonly SecretRedactor _redactor;
    private readonly bool _writeStdout;
    private readonly Action<string>? _alertSink;
    private readonly object _gate = new();

    private OutFileHandle? _outFile;
    private bool _outDisabled;
    private bool _disposed;

    public RunOutputSink(
        TextWriter outputWriter,
        TextWriter errorWriter,
        OutputFormat format,
        bool stripAnsi,
        OutFileHandle? outFile,
        ILogger logger,
        SecretRedactor redactor,
        bool writeStdout = true,
        Action<string>? alertSink = null)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(errorWriter);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(redactor);

        _outputWriter = outputWriter;
        _errorWriter = errorWriter;
        _format = format;
        _outFile = outFile;
        _logger = logger;
        _redactor = redactor;
        _writeStdout = writeStdout;
        _alertSink = alertSink;

        if (_writeStdout)
        {
            if (format == OutputFormat.Table)
            {
                _tableWriter = new ScrollingTablePollOutputWriter(outputWriter, isTagMode: true, stripAnsi, includeTarget: true);
            }
            else if (format == OutputFormat.Csv)
            {
                CsvReadOutputWriter.WriteHeader(outputWriter, flush: true);
            }
        }
    }

    public void WriteCycle(PollCycleEvent cycle)
    {
        ArgumentNullException.ThrowIfNull(cycle);
        if (cycle.Samples.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_writeStdout)
            {
                WriteStdout(cycle.Samples);
            }

            WriteOutFileBestEffort(cycle.Samples);
        }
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
            if (_writeStdout)
            {
                _outputWriter.Flush();
            }

            if (_outFile is not null && !_outDisabled)
            {
                TryFlushAndDisposeBestEffort(_outFile);
            }

            _outFile = null;
        }
    }

    private void WriteStdout(IReadOnlyList<ReadSampleItem> samples)
    {
        switch (_format)
        {
            case OutputFormat.Json:
            case OutputFormat.Ndjson:
                // Streaming commands emit flushed NDJSON on both --format ndjson and --format json (spec §7.4).
                JsonReadOutputWriter.WriteSamplesNdjson(_outputWriter, samples, flush: true);
                break;

            case OutputFormat.Csv:
                CsvReadOutputWriter.WriteSamples(_outputWriter, samples, includeHeader: false, flush: true);
                break;

            case OutputFormat.Table:
                _tableWriter!.WriteSamples(samples);
                break;

            default:
                throw new InvalidOperationException($"Unsupported output format '{_format}'.");
        }
    }

    private void WriteOutFileBestEffort(IReadOnlyList<ReadSampleItem> samples)
    {
        if (_outFile is null || _outDisabled)
        {
            return;
        }

        try
        {
            _outFile.WriteSamples(samples, flush: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _outDisabled = true;
            var path = _outFile.Path;
            var redactedError = _redactor.Redact(ex.Message);
            TryFlushAndDisposeBestEffort(_outFile);
            _outFile = null;

            IpsLogMessages.OutFileDisabled(_logger, path, redactedError);
            if (!_logger.IsEnabled(LogLevel.Warning))
            {
                var warning = $"Warning: Disabling --out file '{path}' due to write error (polling continues): {redactedError}";
                if (_alertSink is not null)
                {
                    _alertSink(warning);
                }
                else
                {
                    _errorWriter.WriteLine(warning);
                    _errorWriter.Flush();
                }
            }
        }
    }

    private static void TryFlushAndDisposeBestEffort(OutFileHandle handle)
    {
        try
        {
            handle.Flush();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
        }

        try
        {
            handle.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
        }
    }
}
