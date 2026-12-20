using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Ips.Modbus.Client.Core.Observability;

/// <summary>
/// Zero-dependency rolling <see cref="ILoggerProvider"/> backed by a bounded single-consumer
/// <see cref="Channel{T}"/> (4,096 entries default, <see cref="BoundedChannelFullMode.DropOldest"/>
/// with a single dropped-count notice), rotating <c>&lt;base&gt;.log</c> → <c>&lt;base&gt;.1.log</c> …
/// <c>&lt;base&gt;.&lt;max-1&gt;.log</c> (spec §10.4).
/// </summary>
public sealed class RollingFileLoggerProvider : ILoggerProvider, IAsyncDisposable
{
    private static readonly TimeSpan PeriodicFlushInterval = TimeSpan.FromSeconds(1);

    private readonly RollingFileLoggerOptions _options;
    private readonly IpsResourceInfo _resource;
    private readonly LogLevelSwitch _levelSwitch;
    private readonly TimeProvider _timeProvider;
    private readonly SecretRedactor _redactor;
    private readonly Action<string>? _warningSink;
    private readonly IRollingFileSystem _fileSystem;
    private readonly Channel<QueuedLogEntry> _channel;
    private readonly CancellationTokenSource _flushTimerCts = new();
    private readonly Task _consumerTask;

    private Stream? _activeStream;
    private StreamWriter? _activeWriter;
    private long _currentFileBytes;
    private long _droppedCount;
    private int _dropNoticeEmitted;
    private int _disabled;
    private int _disposed;

    public bool IsDisabled => Volatile.Read(ref _disabled) != 0;

    public string FilePath => _options.FilePath;

    public LogFileFormat Format => _options.Format;

    public RollingFileLoggerProvider(
        RollingFileLoggerOptions options,
        IpsResourceInfo resource,
        LogLevelSwitch levelSwitch,
        TimeProvider timeProvider,
        SecretRedactor redactor,
        Action<string>? warningSink = null,
        IRollingFileSystem? fileSystem = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(levelSwitch);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(redactor);

        if (options.MaxFiles < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxFiles must be >= 1.");
        }

        if (options.QueueCapacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "QueueCapacity must be >= 1.");
        }

        _options = options;
        _resource = resource;
        _levelSwitch = levelSwitch;
        _timeProvider = timeProvider;
        _redactor = redactor;
        _warningSink = warningSink;
        _fileSystem = fileSystem ?? new PhysicalRollingFileSystem();

        _channel = Channel.CreateBounded<QueuedLogEntry>(
            new BoundedChannelOptions(options.QueueCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            },
            itemDropped: _ => Interlocked.Increment(ref _droppedCount));

        if (!TryOpenActiveFile())
        {
            _consumerTask = Task.CompletedTask;
            return;
        }

        _consumerTask = Task.Run(ProcessQueueAsync);
    }

    public ILogger CreateLogger(string categoryName) => new RollingFileLogger(this, categoryName);

    public void EnqueueHexDump(DateTimeOffset timestamp, string line)
    {
        if (IsDisabled || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var (traceId, spanId) = IpsLogLineFormatter.GetCurrentTraceContext();
        var formatted = _options.Format == LogFileFormat.Json
            ? IpsLogLineFormatter.FormatJsonFileLine(
                timestamp,
                LogLevel.Debug,
                "Ips.Modbus.HexDump",
                IpsEventIds.HexDumpMirrored,
                line,
                traceId,
                spanId,
                _resource,
                attributes: null,
                exception: null,
                _redactor)
            : _redactor.Redact(line);

        _channel.Writer.TryWrite(new QueuedLogEntry(formatted, ImmediateFlush: false));
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();
        await _flushTimerCts.CancelAsync().ConfigureAwait(false);

        try
        {
            await _consumerTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            CloseActiveFile();
            _flushTimerCts.Dispose();
        }
    }

    private void EnqueueLog<TState>(
        string categoryName,
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (IsDisabled || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var timestamp = _timeProvider.GetUtcNow();
        var message = formatter(state, exception);
        var attributes = IpsLogLineFormatter.ExtractAttributes(state);
        var (traceId, spanId) = _options.Format == LogFileFormat.Json
            ? IpsLogLineFormatter.GetCurrentTraceContext()
            : (null, null);

        var line = FormatStructuredLine(
            timestamp,
            logLevel,
            categoryName,
            eventId,
            message,
            traceId,
            spanId,
            attributes,
            exception);

        _channel.Writer.TryWrite(new QueuedLogEntry(line, ImmediateFlush: logLevel >= LogLevel.Warning));
    }

    private async Task ProcessQueueAsync()
    {
        var reader = _channel.Reader;
        var dirty = false;
        Task<bool>? pendingReadTask = null;
        Task? flushDelayTask = null;

        while (true)
        {
            while (reader.TryRead(out var entry))
            {
                if (!TryWriteEntry(entry))
                {
                    return;
                }

                dirty = !entry.ImmediateFlush;
                if (entry.ImmediateFlush && !TryFlush())
                {
                    return;
                }
            }

            if (!TryEmitDropNoticeIfNeeded())
            {
                return;
            }

            if (IsDisabled)
            {
                return;
            }

            if (reader.Completion.IsCompleted)
            {
                if (dirty)
                {
                    TryFlush();
                }

                return;
            }

            pendingReadTask ??= reader.WaitToReadAsync().AsTask();
            if (dirty)
            {
                flushDelayTask ??= Task.Delay(PeriodicFlushInterval, _timeProvider, _flushTimerCts.Token);
                var completed = await Task.WhenAny(pendingReadTask, flushDelayTask).ConfigureAwait(false);
                if (completed == flushDelayTask)
                {
                    flushDelayTask = null;
                    if (!TryFlush())
                    {
                        return;
                    }

                    dirty = false;
                }
                else
                {
                    var hasMore = await pendingReadTask.ConfigureAwait(false);
                    pendingReadTask = null;
                    if (!hasMore)
                    {
                        if (dirty)
                        {
                            TryFlush();
                        }

                        return;
                    }
                }
            }
            else
            {
                flushDelayTask = null;
                var hasMore = await pendingReadTask.ConfigureAwait(false);
                pendingReadTask = null;
                if (!hasMore)
                {
                    return;
                }
            }
        }
    }

    private bool TryEmitDropNoticeIfNeeded()
    {
        var dropped = Interlocked.Read(ref _droppedCount);
        if (dropped <= 0 || Interlocked.Exchange(ref _dropNoticeEmitted, 1) != 0)
        {
            return true;
        }

        var message = $"Dropped {dropped} log entries due to bounded queue overflow.";
        var timestamp = _timeProvider.GetUtcNow();
        var line = FormatStructuredLine(
            timestamp,
            LogLevel.Warning,
            "Ips.Modbus.Logging",
            IpsEventIds.LogEntriesDropped,
            message,
            traceId: null,
            spanId: null,
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["dropped_count"] = dropped },
            exception: null);

        return TryWriteEntry(new QueuedLogEntry(line, ImmediateFlush: true)) && TryFlush();
    }

    private string FormatStructuredLine(
        DateTimeOffset timestamp,
        LogLevel level,
        string category,
        EventId eventId,
        string message,
        string? traceId,
        string? spanId,
        IReadOnlyDictionary<string, object?>? attributes,
        Exception? exception) =>
        _options.Format == LogFileFormat.Json
            ? IpsLogLineFormatter.FormatJsonFileLine(
                timestamp,
                level,
                category,
                eventId,
                message,
                traceId,
                spanId,
                _resource,
                attributes,
                exception,
                _redactor)
            : IpsLogLineFormatter.FormatTextFileLine(
                timestamp,
                level,
                category,
                message,
                attributes,
                exception,
                _redactor);

    private bool TryWriteEntry(QueuedLogEntry entry)
    {
        if (IsDisabled || _activeWriter is null)
        {
            return false;
        }

        try
        {
            // _activeWriter.NewLine is hardcoded to "\n" (1 byte in UTF-8).
            var entryBytes = Encoding.UTF8.GetByteCount(entry.Line) + 1;
            if (_currentFileBytes > 0 && _currentFileBytes + entryBytes > _options.EffectiveMaxFileSizeBytes)
            {
                Rotate();
            }

            _activeWriter!.WriteLine(entry.Line);
            _currentFileBytes += entryBytes;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Disable(ex);
            return false;
        }
    }

    private bool TryFlush()
    {
        if (IsDisabled || _activeWriter is null)
        {
            return false;
        }

        try
        {
            _activeWriter.Flush();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            Disable(ex);
            return false;
        }
    }

    private void Rotate()
    {
        CloseActiveFile();

        if (_options.MaxFiles <= 1)
        {
            _fileSystem.DeleteIfExists(_options.FilePath);
        }
        else
        {
            var oldestPath = BuildRotatedPath(_options.MaxFiles - 1);
            _fileSystem.DeleteIfExists(oldestPath);

            for (var index = _options.MaxFiles - 2; index >= 1; index--)
            {
                var source = BuildRotatedPath(index);
                if (_fileSystem.Exists(source))
                {
                    _fileSystem.MoveOverwrite(source, BuildRotatedPath(index + 1));
                }
            }

            if (_fileSystem.Exists(_options.FilePath))
            {
                _fileSystem.MoveOverwrite(_options.FilePath, BuildRotatedPath(1));
            }
        }

        OpenActiveFileCore();
    }

    private string BuildRotatedPath(int index)
    {
        var directory = Path.GetDirectoryName(_options.FilePath) ?? string.Empty;
        var extension = Path.GetExtension(_options.FilePath);
        var stem = Path.GetFileNameWithoutExtension(_options.FilePath);
        var name = string.IsNullOrEmpty(extension)
            ? $"{stem}.{index}"
            : $"{stem}.{index}{extension}";
        return string.IsNullOrEmpty(directory) ? name : Path.Combine(directory, name);
    }

    private bool TryOpenActiveFile()
    {
        try
        {
            OpenActiveFileCore();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            Disable(ex);
            return false;
        }
    }

    private void OpenActiveFileCore()
    {
        var directory = Path.GetDirectoryName(_options.FilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            _fileSystem.EnsureDirectory(directory);
        }

        _activeStream = _fileSystem.OpenAppend(_options.FilePath);
        _activeWriter = new StreamWriter(_activeStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 4096, leaveOpen: false)
        {
            AutoFlush = false,
            NewLine = "\n",
        };
        _currentFileBytes = _fileSystem.GetFileLength(_options.FilePath);
    }

    private void CloseActiveFile()
    {
        try
        {
            _activeWriter?.Dispose();
        }
        catch (IOException)
        {
        }
        finally
        {
            _activeWriter = null;
            _activeStream = null;
        }
    }

    private void Disable(Exception ex)
    {
        if (Interlocked.Exchange(ref _disabled, 1) != 0)
        {
            return;
        }

        CloseActiveFile();
        _channel.Writer.TryComplete();

        var reason = _redactor.Redact(ex.Message);
        var warningLine = IpsLogLineFormatter.FormatConsoleLine(
            _timeProvider.GetUtcNow(),
            LogLevel.Warning,
            $"File logging disabled due to I/O error: {reason}",
            exception: null,
            _redactor,
            useColor: false);
        _warningSink?.Invoke(warningLine);
    }

    private readonly record struct QueuedLogEntry(string Line, bool ImmediateFlush);

    private sealed class RollingFileLogger(RollingFileLoggerProvider provider, string categoryName) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            !provider.IsDisabled && provider._levelSwitch.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            if (!IsEnabled(logLevel))
            {
                return;
            }

            provider.EnqueueLog(categoryName, logLevel, eventId, state, exception, formatter);
        }
    }
}
