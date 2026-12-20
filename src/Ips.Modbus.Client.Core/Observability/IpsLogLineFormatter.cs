using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Ips.Modbus.Client.Core.Observability;

/// <summary>
/// Shared log formatting helpers for <c>stderr</c>, rolling text <c>.log</c>, and OTel NDJSON
/// <c>.log</c> outputs with mandatory secret redaction (spec §10.3–§10.4).
/// </summary>
public static class IpsLogLineFormatter
{
    public static string FormatUtcTimestamp(DateTimeOffset timestamp) =>
        timestamp.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    public static string GetLevelToken(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "CRT",
        _ => "INF",
    };

    public static string GetOtelLevelName(LogLevel level) => level switch
    {
        LogLevel.Trace => "Trace",
        LogLevel.Debug => "Debug",
        LogLevel.Information => "Information",
        LogLevel.Warning => "Warning",
        LogLevel.Error => "Error",
        LogLevel.Critical => "Critical",
        _ => "Information",
    };

    public static string FormatConsoleLine(
        DateTimeOffset timestamp,
        LogLevel level,
        string message,
        Exception? exception,
        SecretRedactor redactor,
        bool useColor)
    {
        ArgumentNullException.ThrowIfNull(redactor);

        var ts = FormatUtcTimestamp(timestamp);
        var token = GetLevelToken(level);
        var coloredLevel = useColor ? WrapAnsiLevel(level, token) : $"[{token}]";
        var redactedMessage = redactor.Redact(message);

        var sb = new StringBuilder(ts.Length + redactedMessage.Length + 32);
        sb.Append('[').Append(ts).Append("] ").Append(coloredLevel).Append(' ').Append(redactedMessage);

        if (exception is not null)
        {
            sb.Append(" | ").Append(FlattenSingleLine(redactor.RedactException(exception)));
        }

        return sb.ToString();
    }

    public static string FormatTextFileLine(
        DateTimeOffset timestamp,
        LogLevel level,
        string category,
        string message,
        IReadOnlyDictionary<string, object?>? attributes,
        Exception? exception,
        SecretRedactor redactor)
    {
        ArgumentNullException.ThrowIfNull(redactor);

        var sb = new StringBuilder();
        sb.Append(FormatUtcTimestamp(timestamp))
            .Append(" [").Append(GetLevelToken(level)).Append("] ")
            .Append('[').Append(category).Append("] ")
            .Append(redactor.Redact(message));

        if (attributes is { Count: > 0 })
        {
            var wroteSeparator = false;
            foreach (var pair in attributes)
            {
                if (!wroteSeparator)
                {
                    sb.Append(" |");
                    wroteSeparator = true;
                }

                var valueText = SecretRedactor.IsSensitiveAttributeKey(pair.Key)
                    ? SecretRedactor.RedactedPlaceholder
                    : redactor.Redact(ConvertToInvariantString(pair.Value));

                sb.Append(' ').Append(pair.Key).Append('=').Append(valueText);
            }
        }

        if (exception is not null)
        {
            sb.Append(" | exception=").Append(FlattenSingleLine(redactor.RedactException(exception)));
        }

        return sb.ToString();
    }

    public static string FormatJsonFileLine(
        DateTimeOffset timestamp,
        LogLevel level,
        string category,
        EventId eventId,
        string message,
        string? traceId,
        string? spanId,
        IpsResourceInfo resource,
        IReadOnlyDictionary<string, object?>? attributes,
        Exception? exception,
        SecretRedactor redactor)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(redactor);

        var buffer = new ArrayBufferWriter<byte>(256);
        using var writer = new Utf8JsonWriter(buffer);

        writer.WriteStartObject();
        writer.WriteString("timestamp", FormatUtcTimestamp(timestamp));
        writer.WriteString("level", GetOtelLevelName(level));
        writer.WriteString("category", category);
        writer.WriteNumber("event_id", eventId.Id);
        writer.WriteString("message", redactor.Redact(message));
        writer.WriteString("trace_id", traceId);
        writer.WriteString("span_id", spanId);

        writer.WritePropertyName("service");
        writer.WriteStartObject();
        writer.WriteString("namespace", resource.Namespace);
        writer.WriteString("name", resource.Name);
        writer.WriteString("version", resource.Version);
        writer.WriteString("instance_id", resource.InstanceId);
        writer.WriteEndObject();

        writer.WritePropertyName("attributes");
        writer.WriteStartObject();
        if (attributes is { Count: > 0 })
        {
            foreach (var pair in attributes)
            {
                if (SecretRedactor.IsSensitiveAttributeKey(pair.Key))
                {
                    writer.WriteString(pair.Key, SecretRedactor.RedactedPlaceholder);
                }
                else
                {
                    WriteJsonValue(writer, pair.Key, pair.Value, redactor);
                }
            }
        }

        writer.WriteEndObject();

        if (exception is null)
        {
            writer.WriteNull("exception");
        }
        else
        {
            writer.WriteString("exception", redactor.RedactException(exception));
        }

        writer.WriteEndObject();
        writer.Flush();

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static Dictionary<string, object?>? ExtractAttributes<TState>(TState state)
    {
        if (state is not IEnumerable<KeyValuePair<string, object?>> pairs)
        {
            return null;
        }

        Dictionary<string, object?>? result = null;
        foreach (var pair in pairs)
        {
            if (string.Equals(pair.Key, "{OriginalFormat}", StringComparison.Ordinal))
            {
                continue;
            }

            result ??= new Dictionary<string, object?>(StringComparer.Ordinal);
            result[pair.Key] = pair.Value;
        }

        return result;
    }

    public static (string? TraceId, string? SpanId) GetCurrentTraceContext()
    {
        var current = Activity.Current;
        if (current is null)
        {
            return (null, null);
        }

        var traceId = current.TraceId == default ? null : current.TraceId.ToString();
        var spanId = current.SpanId == default ? null : current.SpanId.ToString();
        return (traceId, spanId);
    }

    private static string WrapAnsiLevel(LogLevel level, string token)
    {
        var code = level switch
        {
            LogLevel.Trace or LogLevel.Debug => "90",
            LogLevel.Information => "36",
            LogLevel.Warning => "33",
            LogLevel.Error or LogLevel.Critical => "31",
            _ => "37",
        };

        return $"\u001b[{code}m[{token}]\u001b[0m";
    }

    private static void WriteJsonValue(Utf8JsonWriter writer, string key, object? value, SecretRedactor redactor)
    {
        switch (value)
        {
            case null:
                writer.WriteNull(key);
                break;
            case bool b:
                writer.WriteBoolean(key, b);
                break;
            case byte v:
                writer.WriteNumber(key, v);
                break;
            case short v:
                writer.WriteNumber(key, v);
                break;
            case ushort v:
                writer.WriteNumber(key, v);
                break;
            case int v:
                writer.WriteNumber(key, v);
                break;
            case uint v:
                writer.WriteNumber(key, v);
                break;
            case long v:
                writer.WriteNumber(key, v);
                break;
            case ulong v:
                writer.WriteNumber(key, v);
                break;
            case float v when float.IsFinite(v):
                writer.WriteNumber(key, v);
                break;
            case double v when double.IsFinite(v):
                writer.WriteNumber(key, v);
                break;
            case decimal v:
                writer.WriteNumber(key, v);
                break;
            default:
                writer.WriteString(key, redactor.Redact(ConvertToInvariantString(value)));
                break;
        }
    }

    private static string ConvertToInvariantString(object? value) => value switch
    {
        null => string.Empty,
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private static string FlattenSingleLine(string text) =>
        text.Replace("\r\n", " | ", StringComparison.Ordinal)
            .Replace("\n", " | ", StringComparison.Ordinal)
            .Replace("\r", " | ", StringComparison.Ordinal);
}
