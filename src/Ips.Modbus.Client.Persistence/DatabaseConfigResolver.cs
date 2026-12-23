using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Client.Core.Persistence;
using Npgsql;

namespace Ips.Modbus.Client.Persistence;

/// <summary>
/// Resolves database connection and ingestion tuning settings using the strict 5-tier precedence
/// contract (spec §6.2):
/// CLI flags &gt; <c>IPS_DB_*</c> env vars &gt; libpq <c>PG*</c> env vars (connection fields only)
/// &gt; <c>--db-config &lt;path&gt;</c> JSONC file &gt; built-in defaults.
/// </summary>
public static class DatabaseConfigResolver
{
    private static readonly NpgsqlConnectionStringSanitizer Sanitizer = new();

    public static DatabaseConfigResolutionResult Resolve(
        DbCliConfigInput cli,
        Func<string, string?> getEnvironmentVariable,
        string? baseDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(cli);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        var secrets = new List<string>();
        var effectiveBaseDir = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppContext.BaseDirectory
            : baseDirectory;

        // Tier 4: JSONC --db-config <path> (extension-agnostic at runtime)
        DbConfigFileModel? fileConfig = null;
        if (!string.IsNullOrWhiteSpace(cli.ConfigPath))
        {
            if (!TryLoadConfigFile(cli.ConfigPath.Trim(), out fileConfig, out var fileError))
            {
                return Error(fileError!, secrets);
            }

            if (HasConnectionStringAndDiscrete(fileConfig!.ConnectionString, fileConfig.HasAnyDiscreteConnectionField))
            {
                return Error(
                    $"Invalid --db-config '{cli.ConfigPath}': cannot supply both 'connection_string' and discrete connection fields in the same layer.",
                    secrets);
            }
        }

        // Tier 3: Standard libpq PG* environment variables (connection fields only)
        var pgHost = ReadOptionalEnv(getEnvironmentVariable, "PGHOST");
        var pgPortRaw = ReadOptionalEnv(getEnvironmentVariable, "PGPORT");
        var pgDatabase = ReadOptionalEnv(getEnvironmentVariable, "PGDATABASE");
        var pgUser = ReadOptionalEnv(getEnvironmentVariable, "PGUSER");
        var pgPassword = ReadOptionalEnv(getEnvironmentVariable, "PGPASSWORD");
        var pgSslModeRaw = ReadOptionalEnv(getEnvironmentVariable, "PGSSLMODE");

        if (!TryParseOptionalInt(pgPortRaw, "PGPORT", 1, 65535, out var pgPort, out var pgErr)
            || !TryParseOptionalSslMode(pgSslModeRaw, "PGSSLMODE", out var pgSslMode, out pgErr))
        {
            return Error(pgErr!, secrets);
        }

        // Tier 2: IPS_DB_* environment variables
        var envConnStr = ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_CONNECTION_STRING");
        var envHost = ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_HOST");
        var envPortRaw = ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_PORT");
        var envDatabase = ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_NAME");
        var envUser = ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_USER");
        var envPassword = ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_PASSWORD");
        var envSslModeRaw = ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_SSL_MODE");

        var envHasDiscrete = envHost is not null || envPortRaw is not null || envDatabase is not null
            || envUser is not null || envPassword is not null || envSslModeRaw is not null;
        if (HasConnectionStringAndDiscrete(envConnStr, envHasDiscrete))
        {
            return Error(
                "Invalid IPS_DB_* environment configuration: cannot supply both IPS_DB_CONNECTION_STRING and discrete IPS_DB_HOST/PORT/NAME/USER/PASSWORD/SSL_MODE variables in the same layer.",
                secrets);
        }

        if (!TryParseOptionalInt(envPortRaw, "IPS_DB_PORT", 1, 65535, out var envPort, out var envErr)
            || !TryParseOptionalSslMode(envSslModeRaw, "IPS_DB_SSL_MODE", out var envSslMode, out envErr)
            || !TryParseOptionalBool(ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_ALLOW_OFFLINE_START"), "IPS_DB_ALLOW_OFFLINE_START", out var envAllowOfflineStart, out envErr)
            || !TryParseOptionalInt(ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_SPOOL_MAX_MB"), "IPS_DB_SPOOL_MAX_MB", 0, int.MaxValue, out var envSpoolMaxMb, out envErr)
            || !TryParseOptionalInt(ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_SHUTDOWN_TIMEOUT_MS"), "IPS_DB_SHUTDOWN_TIMEOUT_MS", 0, int.MaxValue, out var envShutdownTimeoutMs, out envErr)
            || !TryParseOptionalInt(ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_BATCH_SIZE"), "IPS_DB_BATCH_SIZE", 1, int.MaxValue, out var envBatchSize, out envErr)
            || !TryParseOptionalInt(ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_FLUSH_INTERVAL_MS"), "IPS_DB_FLUSH_INTERVAL_MS", 1, int.MaxValue, out var envFlushIntervalMs, out envErr)
            || !TryParseOptionalInt(ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_MEMORY_BUFFER_CAPACITY"), "IPS_DB_MEMORY_BUFFER_CAPACITY", 1, int.MaxValue, out var envMemoryCap, out envErr)
            || !TryParseOptionalInt(ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_WRITE_BUFFER_CAPACITY"), "IPS_DB_WRITE_BUFFER_CAPACITY", 1, int.MaxValue, out var envWriteCap, out envErr)
            || !TryParseOptionalInt(ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_SPOOL_SEGMENT_MB"), "IPS_DB_SPOOL_SEGMENT_MB", 1, int.MaxValue, out var envSpoolSegmentMb, out envErr)
            || !TryParseOptionalInt(ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_RECONNECT_MIN_DELAY_MS"), "IPS_DB_RECONNECT_MIN_DELAY_MS", 1, int.MaxValue, out var envReconnectMinMs, out envErr)
            || !TryParseOptionalInt(ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_RECONNECT_MAX_DELAY_MS"), "IPS_DB_RECONNECT_MAX_DELAY_MS", 1, int.MaxValue, out var envReconnectMaxMs, out envErr)
            || !TryParseOptionalInt(ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_REPLAY_BATCH_SIZE"), "IPS_DB_REPLAY_BATCH_SIZE", 1, int.MaxValue, out var envReplayBatchSize, out envErr)
            || !TryParseOptionalInt(ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_REPLAY_BATCH_DELAY_MS"), "IPS_DB_REPLAY_BATCH_DELAY_MS", 0, int.MaxValue, out var envReplayBatchDelayMs, out envErr))
        {
            return Error(envErr!, secrets);
        }

        var envSpoolDir = ReadOptionalEnv(getEnvironmentVariable, "IPS_DB_SPOOL_DIR");

        // Tier 1: CLI flags
        var cliConnStr = NormalizeOptional(cli.ConnectionString);
        var cliHost = NormalizeOptional(cli.Host);
        var cliDatabase = NormalizeOptional(cli.Database);
        var cliUser = NormalizeOptional(cli.Username);
        var cliPassword = NormalizeOptional(cli.Password);
        var cliSslModeRaw = NormalizeOptional(cli.SslMode);

        var cliHasDiscrete = cliHost is not null || cli.Port is not null || cliDatabase is not null
            || cliUser is not null || cliPassword is not null || cliSslModeRaw is not null;
        if (HasConnectionStringAndDiscrete(cliConnStr, cliHasDiscrete))
        {
            return Error(
                "Invalid CLI database configuration: cannot supply both --db-connection-string and discrete --db-host/--db-port/--db-name/--db-user/--db-password/--db-ssl-mode flags in the same layer.",
                secrets);
        }

        if (cli.Port is not null && cli.Port.Value is < 1 or > 65535)
        {
            return Error($"--db-port {cli.Port.Value} must be between 1 and 65535.", secrets);
        }

        if (!TryParseOptionalSslMode(cliSslModeRaw, "--db-ssl-mode", out var cliSslMode, out var cliErr))
        {
            return Error(cliErr!, secrets);
        }

        if (cli.SpoolMaxMb is < 0)
        {
            return Error($"--db-spool-max-mb {cli.SpoolMaxMb.Value} must be >= 0.", secrets);
        }

        if (cli.ShutdownFlushTimeoutMs is < 0)
        {
            return Error($"--db-shutdown-timeout-ms {cli.ShutdownFlushTimeoutMs.Value} must be >= 0.", secrets);
        }

        // Collect all raw passwords from every layer for mandatory redaction.
        AddSecret(secrets, fileConfig?.Password);
        AddSecret(secrets, pgPassword);
        AddSecret(secrets, envPassword);
        AddSecret(secrets, cliPassword);
        TryCaptureConnectionStringSecrets(fileConfig?.ConnectionString, secrets);
        TryCaptureConnectionStringSecrets(envConnStr, secrets);
        TryCaptureConnectionStringSecrets(cliConnStr, secrets);

        var hasAnyConnectionConfig = fileConfig?.HasAnyConnectionField == true
            || pgHost is not null || pgPort is not null || pgDatabase is not null || pgUser is not null || pgPassword is not null || pgSslMode is not null
            || envConnStr is not null || envHasDiscrete
            || cliConnStr is not null || cliHasDiscrete;

        if (!hasAnyConnectionConfig)
        {
            return new DatabaseConfigResolutionResult(
                HasDatabaseConfig: false,
                Options: null,
                ErrorMessage: null,
                secrets);
        }

        // Validate file tuning ranges.
        if (fileConfig is not null && !ValidateFileConfig(fileConfig, cli.ConfigPath!, out var fileValidationError))
        {
            return Error(fileValidationError!, secrets);
        }

        // Resolve tuning settings (CLI > IPS_DB_* > --db-config > built-in defaults).
        var connectTimeoutS = fileConfig?.ConnectTimeoutS ?? DatabaseDefaults.ConnectTimeoutSeconds;
        var commandTimeoutS = fileConfig?.CommandTimeoutS ?? DatabaseDefaults.CommandTimeoutSeconds;
        var maxPoolSize = fileConfig?.MaxPoolSize ?? DatabaseDefaults.MaxPoolSize;
        var allowOfflineStart = cli.AllowOfflineStart ?? envAllowOfflineStart ?? fileConfig?.AllowOfflineStart ?? DatabaseDefaults.AllowOfflineStart;
        var noAutoMigrate = cli.NoAutoMigrate ?? false;
        var spoolDir = NormalizeOptional(cli.SpoolDir) ?? envSpoolDir ?? NormalizeOptional(fileConfig?.SpoolDir) ?? Path.Combine(effectiveBaseDir, "spool");
        var spoolSegmentMb = envSpoolSegmentMb ?? fileConfig?.SpoolSegmentMb ?? DatabaseDefaults.SpoolSegmentMb;
        var spoolMaxMb = cli.SpoolMaxMb ?? envSpoolMaxMb ?? fileConfig?.SpoolMaxMb ?? DatabaseDefaults.SpoolMaxMb;
        var batchSize = envBatchSize ?? fileConfig?.BatchSize ?? DatabaseDefaults.BatchSize;
        var flushIntervalMs = envFlushIntervalMs ?? fileConfig?.FlushIntervalMs ?? DatabaseDefaults.FlushIntervalMs;
        var memoryBufferCapacity = envMemoryCap ?? fileConfig?.MemoryBufferCapacity ?? DatabaseDefaults.MemoryBufferCapacity;
        var writeBufferCapacity = envWriteCap ?? fileConfig?.WriteBufferCapacity ?? DatabaseDefaults.WriteBufferCapacity;
        var reconnectMinDelayMs = envReconnectMinMs ?? fileConfig?.ReconnectMinDelayMs ?? DatabaseDefaults.ReconnectMinDelayMs;
        var reconnectMaxDelayMs = envReconnectMaxMs ?? fileConfig?.ReconnectMaxDelayMs ?? DatabaseDefaults.ReconnectMaxDelayMs;
        var replayBatchSize = envReplayBatchSize ?? fileConfig?.ReplayBatchSize ?? DatabaseDefaults.ReplayBatchSize;
        var replayBatchDelayMs = envReplayBatchDelayMs ?? fileConfig?.ReplayBatchDelayMs ?? DatabaseDefaults.ReplayBatchDelayMs;
        var shutdownFlushTimeoutMs = cli.ShutdownFlushTimeoutMs ?? envShutdownTimeoutMs ?? fileConfig?.ShutdownFlushTimeoutMs ?? DatabaseDefaults.ShutdownFlushTimeoutMs;

        if (reconnectMaxDelayMs < reconnectMinDelayMs)
        {
            return Error(
                $"reconnect_max_delay_ms ({reconnectMaxDelayMs}) must be >= reconnect_min_delay_ms ({reconnectMinDelayMs}).",
                secrets);
        }

        // Apply connection settings lowest -> highest onto NpgsqlConnectionStringBuilder so
        // cross-layer discrete overrides cleanly supersede parameters in lower-tier connection strings.
        var builder = new NpgsqlConnectionStringBuilder
        {
            Port = DatabaseDefaults.Port,
            SslMode = NpgsqlConnectionStringSanitizer.MapSslMode(DatabaseDefaults.SslMode),
            Timeout = connectTimeoutS,
            CommandTimeout = commandTimeoutS,
            MaxPoolSize = maxPoolSize,
        };

        // Tier 4: --db-config
        if (fileConfig is not null)
        {
            if (!string.IsNullOrWhiteSpace(fileConfig.ConnectionString))
            {
                if (!ApplyConnectionStringLayer(fileConfig.ConnectionString, "--db-config connection_string", ref builder, out var err))
                {
                    return Error(err!, secrets);
                }
            }
            else
            {
                ApplyDiscreteLayer(
                    ref builder,
                    NormalizeOptional(fileConfig.Host),
                    fileConfig.Port,
                    NormalizeOptional(fileConfig.Database),
                    NormalizeOptional(fileConfig.Username),
                    NormalizeOptional(fileConfig.Password),
                    fileConfig.ParsedSslMode);
            }
        }

        // Tier 3: PG*
        ApplyDiscreteLayer(ref builder, pgHost, pgPort, pgDatabase, pgUser, pgPassword, pgSslMode);

        // Tier 2: IPS_DB_*
        if (envConnStr is not null)
        {
            if (!ApplyConnectionStringLayer(envConnStr, "IPS_DB_CONNECTION_STRING", ref builder, out var err))
            {
                return Error(err!, secrets);
            }
        }
        else
        {
            ApplyDiscreteLayer(ref builder, envHost, envPort, envDatabase, envUser, envPassword, envSslMode);
        }

        // Tier 1: CLI flags
        if (cliConnStr is not null)
        {
            if (!ApplyConnectionStringLayer(cliConnStr, "--db-connection-string", ref builder, out var err))
            {
                return Error(err!, secrets);
            }
        }
        else
        {
            ApplyDiscreteLayer(ref builder, cliHost, cli.Port, cliDatabase, cliUser, cliPassword, cliSslMode);
        }

        if (string.IsNullOrWhiteSpace(builder.Host))
        {
            return Error("Database configuration is missing a host (set --db-host, IPS_DB_HOST, PGHOST, --db-config, or a connection string).", secrets);
        }

        if (string.IsNullOrWhiteSpace(builder.Database))
        {
            return Error("Database configuration is missing a database name (set --db-name, IPS_DB_NAME, PGDATABASE, --db-config, or a connection string).", secrets);
        }

        var finalConnectionString = builder.ConnectionString;
        var sanitized = Sanitizer.Sanitize(finalConnectionString);

        var options = new DatabaseOptions(
            finalConnectionString,
            sanitized,
            connectTimeoutS,
            commandTimeoutS,
            maxPoolSize,
            allowOfflineStart,
            noAutoMigrate,
            spoolDir,
            spoolSegmentMb,
            spoolMaxMb,
            batchSize,
            flushIntervalMs,
            memoryBufferCapacity,
            writeBufferCapacity,
            reconnectMinDelayMs,
            reconnectMaxDelayMs,
            replayBatchSize,
            replayBatchDelayMs,
            shutdownFlushTimeoutMs);

        return new DatabaseConfigResolutionResult(
            HasDatabaseConfig: true,
            options,
            ErrorMessage: null,
            secrets);
    }

    private static bool ApplyConnectionStringLayer(
        string rawConnectionString,
        string sourceLabel,
        ref NpgsqlConnectionStringBuilder builder,
        out string? error)
    {
        if (!NpgsqlConnectionStringSanitizer.TryBuildNpgsqlConnectionStringBuilder(rawConnectionString, out var parsed, out var explicitKeys))
        {
            error = $"Invalid connection string in {sourceLabel}.";
            return false;
        }

        // Preserve tuning and lower-tier SSL mode unless explicitly specified in the connection string.
        if (!HasAnyKey(explicitKeys, "Timeout", "connect_timeout"))
        {
            parsed.Timeout = builder.Timeout;
        }

        if (!HasAnyKey(explicitKeys, "Command Timeout", "CommandTimeout"))
        {
            parsed.CommandTimeout = builder.CommandTimeout;
        }

        if (!HasAnyKey(explicitKeys, "Maximum Pool Size", "MaxPoolSize", "Max Pool Size"))
        {
            parsed.MaxPoolSize = builder.MaxPoolSize;
        }

        if (!HasAnyKey(explicitKeys, "SSL Mode", "SslMode", "sslmode"))
        {
            parsed.SslMode = builder.SslMode;
        }

        builder = parsed;
        error = null;
        return true;
    }

    private static bool HasAnyKey(HashSet<string> explicitKeys, params string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (explicitKeys.Contains(candidate))
            {
                return true;
            }
        }

        return false;
    }

    private static void ApplyDiscreteLayer(
        ref NpgsqlConnectionStringBuilder builder,
        string? host,
        int? port,
        string? database,
        string? username,
        string? password,
        DbSslMode? sslMode)
    {
        if (host is not null)
        {
            builder.Host = host;
        }

        if (port is { } p)
        {
            builder.Port = p;
        }

        if (database is not null)
        {
            builder.Database = database;
        }

        if (username is not null)
        {
            builder.Username = username;
        }

        if (password is not null)
        {
            builder.Password = password;
        }

        if (sslMode is { } s)
        {
            builder.SslMode = NpgsqlConnectionStringSanitizer.MapSslMode(s);
        }
    }

    private static bool TryLoadConfigFile(string path, out DbConfigFileModel? model, out string? error)
    {
        model = null;
        if (!ConfigurationParsingHelpers.TryReadStrictUtf8File(path, "Database config", out var fullPath, out var content, out var fileErr))
        {
            error = fileErr!.Message;
            return false;
        }

        try
        {
            var options = IpsJsoncOptions.CreateSerializerOptions();
            model = JsonSerializer.Deserialize<DbConfigFileModel>(content!, options);
            if (model is null)
            {
                error = $"Database config '{fullPath}' cannot be null.";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(model.SslMode))
            {
                if (!DbSslModeParser.TryParse(model.SslMode, out var parsedSsl))
                {
                    error = $"Database config '{fullPath}': invalid ssl_mode '{model.SslMode}'.";
                    return false;
                }

                model.ParsedSslMode = parsedSsl;
            }

            error = null;
            return true;
        }
        catch (JsonException ex)
        {
            error = $"Database config '{fullPath}': invalid JSONC ({ex.Message}).";
            return false;
        }
    }

    private static bool ValidateFileConfig(DbConfigFileModel cfg, string path, out string? error)
    {
        if (cfg.Port is < 1 or > 65535)
        {
            error = $"Database config '{path}': port {cfg.Port} must be between 1 and 65535.";
            return false;
        }

        if (cfg.ConnectTimeoutS is < 1)
        {
            error = $"Database config '{path}': connect_timeout_s must be >= 1.";
            return false;
        }

        if (cfg.CommandTimeoutS is < 1)
        {
            error = $"Database config '{path}': command_timeout_s must be >= 1.";
            return false;
        }

        if (cfg.MaxPoolSize is < 1)
        {
            error = $"Database config '{path}': max_pool_size must be >= 1.";
            return false;
        }

        if (cfg.SpoolSegmentMb is < 1)
        {
            error = $"Database config '{path}': spool_segment_mb must be >= 1.";
            return false;
        }

        if (cfg.SpoolMaxMb is < 0)
        {
            error = $"Database config '{path}': spool_max_mb must be >= 0.";
            return false;
        }

        if (cfg.BatchSize is < 1)
        {
            error = $"Database config '{path}': batch_size must be >= 1.";
            return false;
        }

        if (cfg.FlushIntervalMs is < 1)
        {
            error = $"Database config '{path}': flush_interval_ms must be >= 1.";
            return false;
        }

        if (cfg.MemoryBufferCapacity is < 1)
        {
            error = $"Database config '{path}': memory_buffer_capacity must be >= 1.";
            return false;
        }

        if (cfg.WriteBufferCapacity is < 1)
        {
            error = $"Database config '{path}': write_buffer_capacity must be >= 1.";
            return false;
        }

        if (cfg.ReconnectMinDelayMs is < 1)
        {
            error = $"Database config '{path}': reconnect_min_delay_ms must be >= 1.";
            return false;
        }

        if (cfg.ReconnectMaxDelayMs is < 1)
        {
            error = $"Database config '{path}': reconnect_max_delay_ms must be >= 1.";
            return false;
        }

        if (cfg.ReplayBatchSize is < 1)
        {
            error = $"Database config '{path}': replay_batch_size must be >= 1.";
            return false;
        }

        if (cfg.ReplayBatchDelayMs is < 0)
        {
            error = $"Database config '{path}': replay_batch_delay_ms must be >= 0.";
            return false;
        }

        if (cfg.ShutdownFlushTimeoutMs is < 0)
        {
            error = $"Database config '{path}': shutdown_flush_timeout_ms must be >= 0.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool HasConnectionStringAndDiscrete(string? connStr, bool hasDiscrete) =>
        !string.IsNullOrWhiteSpace(connStr) && hasDiscrete;

    private static string? ReadOptionalEnv(Func<string, string?> getEnv, string key) =>
        NormalizeOptional(getEnv(key));

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool TryParseOptionalInt(string? raw, string name, int min, int max, out int? value, out string? error)
    {
        value = null;
        error = null;
        if (raw is null)
        {
            return true;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < min || parsed > max)
        {
            var range = max == int.MaxValue ? $">= {min}" : $"between {min} and {max}";
            error = $"Invalid {name} value '{raw}'. Expected an integer {range}.";
            return false;
        }

        value = parsed;
        return true;
    }

    private static bool TryParseOptionalBool(string? raw, string name, out bool? value, out string? error)
    {
        value = null;
        error = null;
        if (raw is null)
        {
            return true;
        }

        if (!bool.TryParse(raw, out var parsed))
        {
            error = $"Invalid {name} value '{raw}'. Expected true or false.";
            return false;
        }

        value = parsed;
        return true;
    }

    private static bool TryParseOptionalSslMode(string? raw, string name, out DbSslMode? value, out string? error)
    {
        value = null;
        error = null;
        if (raw is null)
        {
            return true;
        }

        if (!DbSslModeParser.TryParse(raw, out var parsed))
        {
            error = $"Invalid {name} value '{raw}'. Expected Disable, Allow, Prefer, Require, VerifyCA (verify-ca), or VerifyFull (verify-full).";
            return false;
        }

        value = parsed;
        return true;
    }

    private static void AddSecret(List<string> secrets, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            secrets.Add(value);
        }
    }

    private static void TryCaptureConnectionStringSecrets(string? raw, List<string> secrets)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        if (NpgsqlConnectionStringSanitizer.TryBuildNpgsqlConnectionStringBuilder(raw, out var parsed))
        {
            AddSecret(secrets, parsed.Password);
            AddSecret(secrets, parsed.Passfile);
            AddSecret(secrets, parsed.SslPassword);
        }
    }

    private static DatabaseConfigResolutionResult Error(string message, List<string> secrets) =>
        new(HasDatabaseConfig: true, Options: null, message, secrets);

    private sealed class DbConfigFileModel
    {
        public string? ConnectionString { get; set; }
        public string? Host { get; set; }
        public int? Port { get; set; }
        public string? Database { get; set; }
        public string? Username { get; set; }
        public string? Password { get; set; }
        public string? SslMode { get; set; }
        public int? ConnectTimeoutS { get; set; }
        public int? CommandTimeoutS { get; set; }
        public int? MaxPoolSize { get; set; }
        public bool? AllowOfflineStart { get; set; }
        public string? SpoolDir { get; set; }
        public int? SpoolSegmentMb { get; set; }
        public int? SpoolMaxMb { get; set; }
        public int? BatchSize { get; set; }
        public int? FlushIntervalMs { get; set; }
        public int? MemoryBufferCapacity { get; set; }
        public int? WriteBufferCapacity { get; set; }
        public int? ReconnectMinDelayMs { get; set; }
        public int? ReconnectMaxDelayMs { get; set; }
        public int? ReplayBatchSize { get; set; }
        public int? ReplayBatchDelayMs { get; set; }
        public int? ShutdownFlushTimeoutMs { get; set; }

        [JsonIgnore]
        public DbSslMode? ParsedSslMode { get; set; }

        [JsonIgnore]
        public bool HasAnyDiscreteConnectionField =>
            !string.IsNullOrWhiteSpace(Host)
            || Port is not null
            || !string.IsNullOrWhiteSpace(Database)
            || !string.IsNullOrWhiteSpace(Username)
            || !string.IsNullOrWhiteSpace(Password)
            || !string.IsNullOrWhiteSpace(SslMode);

        [JsonIgnore]
        public bool HasAnyConnectionField =>
            !string.IsNullOrWhiteSpace(ConnectionString) || HasAnyDiscreteConnectionField;
    }
}
