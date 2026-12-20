using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;

namespace Ips.Modbus.Client.Core.Observability;

/// <summary>
/// Pluggable sanitizer seam for database connection strings (e.g., <c>NpgsqlConnectionStringBuilder</c>
/// in persistence hosts).
/// </summary>
public interface IConnectionStringSanitizer
{
    string Sanitize(string connectionString);
}

/// <summary>
/// Mandatory credential redactor ensuring DB passwords and OTLP auth headers never appear in logs,
/// files, <see cref="System.Diagnostics.Activity"/> tags, or formatted exceptions (spec §10.4).
/// </summary>
public sealed partial class SecretRedactor
{
    public const string RedactedPlaceholder = "***REDACTED***";

    private static readonly HashSet<string> SensitiveAttributeKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "password",
        "pwd",
        "passfile",
        "sslpassword",
        "ssl_password",
        "db_password",
        "pgpassword",
        "ips_db_password",
        "otel_exporter_otlp_headers",
        "authorization",
        "api_key",
        "apikey",
        "token",
        "secret",
    };

    private static readonly string[] SensitiveConnectionStringKeys =
    [
        "Password",
        "Pwd",
        "Passfile",
        "SslPassword",
        "SSL Password",
    ];

    private readonly string[] _registeredSecrets;
    private readonly IConnectionStringSanitizer? _connectionStringSanitizer;

    public static SecretRedactor Default { get; } = new();

    public SecretRedactor(
        IEnumerable<string?>? secrets = null,
        IConnectionStringSanitizer? connectionStringSanitizer = null)
    {
        _connectionStringSanitizer = connectionStringSanitizer;
        _registeredSecrets = secrets is null
            ? []
            : secrets
                .Where(static s => !string.IsNullOrEmpty(s))
                .Select(static s => s!)
                .Distinct(StringComparer.Ordinal)
                .OrderByDescending(static s => s.Length)
                .ToArray();
    }

    public static bool IsSensitiveAttributeKey(string key) =>
        !string.IsNullOrWhiteSpace(key) && SensitiveAttributeKeys.Contains(key.Trim());

    public static IReadOnlyList<string> ExtractCliPasswordSecrets(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        List<string> secrets = [];
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--db-password", StringComparison.Ordinal))
            {
                if (i + 1 < args.Count && !string.IsNullOrEmpty(args[i + 1]))
                {
                    secrets.Add(args[i + 1]);
                    i++;
                }
            }
            else if (arg.StartsWith("--db-password=", StringComparison.Ordinal))
            {
                var value = arg["--db-password=".Length..];
                if (!string.IsNullOrEmpty(value))
                {
                    secrets.Add(value);
                }
            }
        }

        return secrets;
    }

    public string Redact(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input ?? string.Empty;
        }

        var result = input;

        foreach (var secret in _registeredSecrets)
        {
            result = result.Replace(secret, RedactedPlaceholder, StringComparison.Ordinal);
        }

        result = ConnectionStringSecretRegex().Replace(result, $"$1{RedactedPlaceholder}");
        result = PostgresUriSecretRegex().Replace(result, $"$1{RedactedPlaceholder}@");
        result = CliPasswordFlagRegex().Replace(result, $"$1{RedactedPlaceholder}");
        result = OtlpHeadersRegex().Replace(result, $"$1{RedactedPlaceholder}");

        return result;
    }

    public string SanitizeConnectionString(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return string.Empty;
        }

        if (_connectionStringSanitizer is not null)
        {
            return Redact(_connectionStringSanitizer.Sanitize(connectionString));
        }

        if (connectionString.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase)
            || connectionString.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            return Redact(connectionString);
        }

        try
        {
            var builder = new DbConnectionStringBuilder
            {
                ConnectionString = connectionString,
            };

            foreach (var key in SensitiveConnectionStringKeys)
            {
                if (builder.ContainsKey(key))
                {
                    builder[key] = RedactedPlaceholder;
                }
            }

            return Redact(builder.ConnectionString);
        }
        catch (ArgumentException)
        {
            return Redact(connectionString);
        }
    }

    public string RedactException(Exception? exception)
    {
        if (exception is null)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        AppendRedactedException(sb, exception, depth: 0);
        return Redact(sb.ToString());
    }

    private void AppendRedactedException(StringBuilder sb, Exception exception, int depth)
    {
        if (depth > 8)
        {
            return;
        }

        if (depth > 0)
        {
            sb.Append(" ---> ");
        }

        sb.Append(exception.GetType().FullName);
        sb.Append(": ");
        sb.Append(Redact(exception.Message));

        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                AppendRedactedException(sb, inner, depth + 1);
            }
        }
        else if (exception.InnerException is not null)
        {
            AppendRedactedException(sb, exception.InnerException, depth + 1);
        }

        if (!string.IsNullOrEmpty(exception.StackTrace))
        {
            sb.AppendLine();
            sb.Append(Redact(exception.StackTrace));
        }
    }

    [GeneratedRegex(@"(?<!\w)((?:password|pwd|passfile|sslpassword|ssl\s+password)\s*=\s*)(?:""[^""]*""|'[^']*'|[^;\s]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionStringSecretRegex();

    [GeneratedRegex(@"(postgres(?:ql)?://[^:/\s@]+:)([^@\s]+)@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PostgresUriSecretRegex();

    [GeneratedRegex(@"(--db-password(?:\s+|=))(?:""[^""]*""|'[^']*'|[^\s]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CliPasswordFlagRegex();

    [GeneratedRegex(@"(OTEL_EXPORTER_OTLP_HEADERS\s*=\s*)(?:""[^""]*""|'[^']*'|[^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OtlpHeadersRegex();
}
