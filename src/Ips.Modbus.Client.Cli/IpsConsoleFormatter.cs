using Ips.Modbus.Client.Core.Observability;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Options for <see cref="IpsConsoleFormatter"/>.
/// </summary>
public sealed class IpsConsoleFormatterOptions : ConsoleFormatterOptions
{
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    public SecretRedactor Redactor { get; set; } = SecretRedactor.Default;

    public bool UseColor { get; set; }
}

/// <summary>
/// Custom <see cref="ConsoleFormatter"/> emitting single-line UTC logs
/// <c>[yyyy-MM-ddTHH:mm:ss.fffZ] [LVL] ...</c> with mandatory credential redaction (spec §10.3).
/// </summary>
public sealed class IpsConsoleFormatter(IOptions<IpsConsoleFormatterOptions> options)
    : ConsoleFormatter(FormatterName)
{
    public const string FormatterName = "ips";

    private readonly IpsConsoleFormatterOptions _options = options.Value;

    public override void Write<TState>(
        in LogEntry<TState> logEntry,
        IExternalScopeProvider? scopeProvider,
        TextWriter textWriter)
    {
        ArgumentNullException.ThrowIfNull(textWriter);

        var message = logEntry.Formatter?.Invoke(logEntry.State, logEntry.Exception);
        if (string.IsNullOrEmpty(message) && logEntry.Exception is null)
        {
            return;
        }

        var line = IpsLogLineFormatter.FormatConsoleLine(
            _options.TimeProvider.GetUtcNow(),
            logEntry.LogLevel,
            message ?? string.Empty,
            logEntry.Exception,
            _options.Redactor,
            _options.UseColor);

        textWriter.WriteLine(line);
    }
}
