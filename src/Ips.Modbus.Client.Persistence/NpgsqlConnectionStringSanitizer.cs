using Ips.Modbus.Client.Core.Observability;
using Npgsql;

namespace Ips.Modbus.Client.Persistence;

/// <summary>
/// Sanitizes PostgreSQL/Npgsql connection strings and URIs via <see cref="NpgsqlConnectionStringBuilder"/>
/// so passwords, passfiles, and SSL passwords never leak to logs, files, or exceptions (spec §10.4).
/// </summary>
public sealed class NpgsqlConnectionStringSanitizer : IConnectionStringSanitizer
{
    public string Sanitize(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return string.Empty;
        }

        if (!TryBuildNpgsqlConnectionStringBuilder(connectionString, out var builder))
        {
            return SecretRedactor.Default.Redact(connectionString);
        }

        if (!string.IsNullOrEmpty(builder.Password))
        {
            builder.Password = SecretRedactor.RedactedPlaceholder;
        }

        if (!string.IsNullOrEmpty(builder.Passfile))
        {
            builder.Passfile = SecretRedactor.RedactedPlaceholder;
        }

        if (!string.IsNullOrEmpty(builder.SslPassword))
        {
            builder.SslPassword = SecretRedactor.RedactedPlaceholder;
        }

        return builder.ConnectionString;
    }

    internal static bool TryBuildNpgsqlConnectionStringBuilder(
        string raw,
        out NpgsqlConnectionStringBuilder builder,
        out HashSet<string> explicitKeys)
    {
        builder = new NpgsqlConnectionStringBuilder();
        explicitKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var trimmed = raw.Trim();

        if (trimmed.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            return TryParsePostgresUri(trimmed, out builder, explicitKeys);
        }

        try
        {
            builder.ConnectionString = trimmed;
            foreach (string key in builder.Keys)
            {
                if (builder.ShouldSerialize(key))
                {
                    explicitKeys.Add(key);
                }
            }

            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    internal static bool TryBuildNpgsqlConnectionStringBuilder(string raw, out NpgsqlConnectionStringBuilder builder) =>
        TryBuildNpgsqlConnectionStringBuilder(raw, out builder, out _);

    private static bool TryParsePostgresUri(string uriText, out NpgsqlConnectionStringBuilder builder, HashSet<string> explicitKeys)
    {
        builder = new NpgsqlConnectionStringBuilder();
        if (!Uri.TryCreate(uriText, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(uri.Host))
        {
            builder.Host = uri.Host;
            explicitKeys.Add("Host");
        }

        if (!uri.IsDefaultPort && uri.Port > 0)
        {
            builder.Port = uri.Port;
            explicitKeys.Add("Port");
        }

        var database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
        if (!string.IsNullOrEmpty(database))
        {
            builder.Database = database;
            explicitKeys.Add("Database");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var colonIdx = uri.UserInfo.IndexOf(':', StringComparison.Ordinal);
            if (colonIdx >= 0)
            {
                builder.Username = Uri.UnescapeDataString(uri.UserInfo[..colonIdx]);
                builder.Password = Uri.UnescapeDataString(uri.UserInfo[(colonIdx + 1)..]);
                explicitKeys.Add("Username");
                explicitKeys.Add("Password");
            }
            else
            {
                builder.Username = Uri.UnescapeDataString(uri.UserInfo);
                explicitKeys.Add("Username");
            }
        }

        var query = uri.Query;
        if (!string.IsNullOrEmpty(query))
        {
            foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eqIdx = pair.IndexOf('=', StringComparison.Ordinal);
                var key = Uri.UnescapeDataString(eqIdx >= 0 ? pair[..eqIdx] : pair);
                var value = eqIdx >= 0 ? Uri.UnescapeDataString(pair[(eqIdx + 1)..]) : string.Empty;

                if (string.Equals(key, "sslmode", StringComparison.OrdinalIgnoreCase))
                {
                    if (Core.Persistence.DbSslModeParser.TryParse(value, out var parsedSsl))
                    {
                        builder.SslMode = MapSslMode(parsedSsl);
                        explicitKeys.Add("SSL Mode");
                    }
                    else
                    {
                        return false;
                    }
                }
                else if (string.Equals(key, "connect_timeout", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(value, out var connectTimeout))
                {
                    builder.Timeout = connectTimeout;
                    explicitKeys.Add("Timeout");
                }
                else
                {
                    try
                    {
                        builder[key] = value;
                        explicitKeys.Add(key);
                    }
                    catch (ArgumentException)
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    internal static SslMode MapSslMode(Core.Persistence.DbSslMode mode) => mode switch
    {
        Core.Persistence.DbSslMode.Disable => SslMode.Disable,
        Core.Persistence.DbSslMode.Allow => SslMode.Allow,
        Core.Persistence.DbSslMode.Prefer => SslMode.Prefer,
        Core.Persistence.DbSslMode.Require => SslMode.Require,
        Core.Persistence.DbSslMode.VerifyCA => SslMode.VerifyCA,
        Core.Persistence.DbSslMode.VerifyFull => SslMode.VerifyFull,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported SSL mode."),
    };
}
