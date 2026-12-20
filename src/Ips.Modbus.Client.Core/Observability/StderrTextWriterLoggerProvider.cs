using Microsoft.Extensions.Logging;

namespace Ips.Modbus.Client.Core.Observability;

/// <summary>
/// <see cref="ILoggerProvider"/> that writes UTC single-line formatted logs to an injected
/// <c>stderr</c> <see cref="TextWriter"/> (or an optional interactive alert sink for <c>run -i</c>),
/// honoring <see cref="LogLevelSwitch"/> and mandatory redaction (spec §10.3–§10.4).
/// </summary>
public sealed class StderrTextWriterLoggerProvider(
    TextWriter errorWriter,
    LogLevelSwitch levelSwitch,
    TimeProvider timeProvider,
    SecretRedactor redactor,
    bool useColor = false,
    Action<string>? alertSink = null) : ILoggerProvider
{
    private readonly TextWriter _errorWriter = errorWriter ?? throw new ArgumentNullException(nameof(errorWriter));
    private readonly LogLevelSwitch _levelSwitch = levelSwitch ?? throw new ArgumentNullException(nameof(levelSwitch));
    private readonly TimeProvider _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    private readonly SecretRedactor _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
    private readonly object _writeLock = new();

    public ILogger CreateLogger(string categoryName) => new StderrLogger(this);

    public void Dispose()
    {
    }

    private void Write(LogLevel logLevel, string message, Exception? exception)
    {
        var line = IpsLogLineFormatter.FormatConsoleLine(
            _timeProvider.GetUtcNow(),
            logLevel,
            message,
            exception,
            _redactor,
            useColor);

        if (alertSink is not null)
        {
            alertSink(line);
            return;
        }

        lock (_writeLock)
        {
            _errorWriter.WriteLine(line);
            _errorWriter.Flush();
        }
    }

    private sealed class StderrLogger(StderrTextWriterLoggerProvider provider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => provider._levelSwitch.IsEnabled(logLevel);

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

            provider.Write(logLevel, formatter(state, exception), exception);
        }
    }
}
