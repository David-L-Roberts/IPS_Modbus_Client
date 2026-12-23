using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.Client.Persistence;
using Npgsql;
using Xunit;

namespace Ips.Modbus.Client.Persistence.Tests;

public sealed class DatabaseConfigResolverTests : IDisposable
{
    private readonly string _tempDir;

    public DatabaseConfigResolverTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ips-dbcfg-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void NoConfigReturnsHasDatabaseConfigFalse()
    {
        var result = DatabaseConfigResolver.Resolve(
            new DbCliConfigInput(),
            static _ => null,
            _tempDir);

        Assert.True(result.IsValid);
        Assert.False(result.HasDatabaseConfig);
        Assert.Null(result.Options);
    }

    [Fact]
    public void ResolvesFullFiveTierPrecedenceAndAllTuningVariables()
    {
        // Extension-agnostic JSONC file (.cfg) with comments and trailing commas.
        var configPath = Path.Combine(_tempDir, "db.cfg");
        File.WriteAllText(configPath, """
            {
              // Tier 4 JSONC config
              "host": "file-host",
              "port": 5444,
              "database": "file_db",
              "username": "file_user",
              "password": "file-secret-password",
              "ssl_mode": "Require",
              "connect_timeout_s": 21,
              "command_timeout_s": 42,
              "max_pool_size": 16,
              "allow_offline_start": false,
              "spool_dir": "/file/spool",
              "spool_segment_mb": 8,
              "spool_max_mb": 128,
              "batch_size": 250,
              "flush_interval_ms": 2000,
              "memory_buffer_capacity": 5000,
              "write_buffer_capacity": 500,
              "reconnect_min_delay_ms": 1500,
              "reconnect_max_delay_ms": 20000,
              "replay_batch_size": 1500,
              "replay_batch_delay_ms": 75,
              "shutdown_flush_timeout_ms": 4000,
            }
            """);

        var env = new Dictionary<string, string?>
        {
            // Tier 3 libpq PG* overrides file
            ["PGHOST"] = "pg-host",
            ["PGPORT"] = "5433",
            ["PGDATABASE"] = "pg_db",
            ["PGUSER"] = "pg_user",
            ["PGPASSWORD"] = "pg-secret-password",
            ["PGSSLMODE"] = "verify-ca",

            // Tier 2 IPS_DB_* overrides PG* and file
            ["IPS_DB_HOST"] = "env-host",
            ["IPS_DB_USER"] = "env_user",
            ["IPS_DB_PASSWORD"] = "env-secret-password",
            ["IPS_DB_ALLOW_OFFLINE_START"] = "true",
            ["IPS_DB_SPOOL_DIR"] = "/env/spool",
            ["IPS_DB_SPOOL_MAX_MB"] = "64",
            ["IPS_DB_SHUTDOWN_TIMEOUT_MS"] = "3000",
            ["IPS_DB_BATCH_SIZE"] = "300",
            ["IPS_DB_FLUSH_INTERVAL_MS"] = "750",
            ["IPS_DB_MEMORY_BUFFER_CAPACITY"] = "12000",
            ["IPS_DB_WRITE_BUFFER_CAPACITY"] = "1200",
            ["IPS_DB_SPOOL_SEGMENT_MB"] = "6",
            ["IPS_DB_RECONNECT_MIN_DELAY_MS"] = "2000",
            ["IPS_DB_RECONNECT_MAX_DELAY_MS"] = "45000",
            ["IPS_DB_REPLAY_BATCH_SIZE"] = "3000",
            ["IPS_DB_REPLAY_BATCH_DELAY_MS"] = "25",
        };

        // Tier 1 CLI overrides host and spool_max_mb only
        var cli = new DbCliConfigInput(
            ConfigPath: configPath,
            Host: "cli-host",
            SpoolMaxMb: 32,
            NoAutoMigrate: true);

        var result = DatabaseConfigResolver.Resolve(cli, key => env.GetValueOrDefault(key), _tempDir);

        Assert.True(result.IsValid, result.ErrorMessage);
        Assert.True(result.HasDatabaseConfig);
        var opts = result.Options!;
        var csb = new NpgsqlConnectionStringBuilder(opts.ConnectionString);

        Assert.Equal("cli-host", csb.Host);
        Assert.Equal(5433, csb.Port);
        Assert.Equal("pg_db", csb.Database);
        Assert.Equal("env_user", csb.Username);
        Assert.Equal("env-secret-password", csb.Password);
        Assert.Equal(SslMode.VerifyCA, csb.SslMode);
        Assert.Equal(21, csb.Timeout);
        Assert.Equal(42, csb.CommandTimeout);
        Assert.Equal(16, csb.MaxPoolSize);

        Assert.True(opts.AllowOfflineStart);
        Assert.True(opts.NoAutoMigrate);
        Assert.Equal("/env/spool", opts.SpoolDir);
        Assert.Equal(6, opts.SpoolSegmentMb);
        Assert.Equal(32, opts.SpoolMaxMb);
        Assert.Equal(300, opts.BatchSize);
        Assert.Equal(750, opts.FlushIntervalMs);
        Assert.Equal(12000, opts.MemoryBufferCapacity);
        Assert.Equal(1200, opts.WriteBufferCapacity);
        Assert.Equal(2000, opts.ReconnectMinDelayMs);
        Assert.Equal(45000, opts.ReconnectMaxDelayMs);
        Assert.Equal(3000, opts.ReplayBatchSize);
        Assert.Equal(25, opts.ReplayBatchDelayMs);
        Assert.Equal(3000, opts.ShutdownFlushTimeoutMs);

        Assert.DoesNotContain("env-secret-password", opts.SanitizedConnectionString, StringComparison.Ordinal);
        Assert.Contains("env-secret-password", result.SecretsToRedact);
        Assert.Contains("pg-secret-password", result.SecretsToRedact);
        Assert.Contains("file-secret-password", result.SecretsToRedact);
    }

    [Fact]
    public void BuiltInDefaultsApplyWhenOnlyHostAndDatabaseProvided()
    {
        var result = DatabaseConfigResolver.Resolve(
            new DbCliConfigInput(Host: "localhost", Database: "ips"),
            static _ => null,
            "/app/bin");

        Assert.True(result.IsValid, result.ErrorMessage);
        var opts = result.Options!;
        var csb = new NpgsqlConnectionStringBuilder(opts.ConnectionString);

        Assert.Equal("localhost", csb.Host);
        Assert.Equal(5432, csb.Port);
        Assert.Equal("ips", csb.Database);
        Assert.Equal(SslMode.Prefer, csb.SslMode);
        Assert.Equal(15, opts.ConnectTimeoutSeconds);
        Assert.Equal(30, opts.CommandTimeoutSeconds);
        Assert.Equal(10, opts.MaxPoolSize);
        Assert.False(opts.AllowOfflineStart);
        Assert.Equal(Path.Combine("/app/bin", "spool"), opts.SpoolDir);
        Assert.Equal(4, opts.SpoolSegmentMb);
        Assert.Equal(256, opts.SpoolMaxMb);
        Assert.Equal(500, opts.BatchSize);
        Assert.Equal(1000, opts.FlushIntervalMs);
        Assert.Equal(10_000, opts.MemoryBufferCapacity);
        Assert.Equal(1_000, opts.WriteBufferCapacity);
        Assert.Equal(1000, opts.ReconnectMinDelayMs);
        Assert.Equal(30_000, opts.ReconnectMaxDelayMs);
        Assert.Equal(2000, opts.ReplayBatchSize);
        Assert.Equal(50, opts.ReplayBatchDelayMs);
        Assert.Equal(5000, opts.ShutdownFlushTimeoutMs);
    }

    [Fact]
    public void SameLayerConnectionStringAndDiscreteFieldConflictIsRejectedInEveryLayer()
    {
        // CLI conflict
        var cliConflict = DatabaseConfigResolver.Resolve(
            new DbCliConfigInput(ConnectionString: "Host=a;Database=b", Host: "c"),
            static _ => null,
            _tempDir);
        Assert.False(cliConflict.IsValid);
        Assert.Contains("CLI", cliConflict.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // IPS_DB_* conflict
        var envConflict = DatabaseConfigResolver.Resolve(
            new DbCliConfigInput(),
            key => key switch
            {
                "IPS_DB_CONNECTION_STRING" => "Host=a;Database=b",
                "IPS_DB_PORT" => "5433",
                _ => null,
            },
            _tempDir);
        Assert.False(envConflict.IsValid);
        Assert.Contains("IPS_DB_", envConflict.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // --db-config conflict
        var cfgPath = Path.Combine(_tempDir, "conflict.jsonc");
        File.WriteAllText(cfgPath, """{ "connection_string": "Host=a;Database=b", "username": "u" }""");
        var fileConflict = DatabaseConfigResolver.Resolve(
            new DbCliConfigInput(ConfigPath: cfgPath),
            static _ => null,
            _tempDir);
        Assert.False(fileConflict.IsValid);
        Assert.Contains("db-config", fileConflict.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CrossLayerDiscreteFieldOverridesLowerLayerConnectionStringAndUri()
    {
        var env = new Dictionary<string, string?>
        {
            ["IPS_DB_CONNECTION_STRING"] = "postgresql://env_user:uriSecret@env-host:5439/env_db?sslmode=require",
        };

        var result = DatabaseConfigResolver.Resolve(
            new DbCliConfigInput(Host: "cli-override", Port: 6543, Password: "cli-password"),
            key => env.GetValueOrDefault(key),
            _tempDir);

        Assert.True(result.IsValid, result.ErrorMessage);
        var opts = result.Options!;
        var csb = new NpgsqlConnectionStringBuilder(opts.ConnectionString);
        Assert.Equal("cli-override", csb.Host);
        Assert.Equal(6543, csb.Port);
        Assert.Equal("env_db", csb.Database);
        Assert.Equal("env_user", csb.Username);
        Assert.Equal("cli-password", csb.Password);
        Assert.Equal(SslMode.Require, csb.SslMode);
        Assert.DoesNotContain("uriSecret", opts.SanitizedConnectionString, StringComparison.Ordinal);
        Assert.DoesNotContain("cli-password", opts.SanitizedConnectionString, StringComparison.Ordinal);
    }

    [Fact]
    public void HigherTierConnectionStringWithoutSslModePreservesLowerTierPgSslModeAndIgnoresValueSubstrings()
    {
        var env = new Dictionary<string, string?>
        {
            ["PGSSLMODE"] = "require",
        };

        // Password contains "Timeout=99" literal, which must NOT be treated as an explicit Timeout key.
        var result = DatabaseConfigResolver.Resolve(
            new DbCliConfigInput(ConnectionString: "Host=cli-host;Database=cli_db;Password=\"abcTimeout=99\""),
            key => env.GetValueOrDefault(key),
            _tempDir);

        Assert.True(result.IsValid, result.ErrorMessage);
        var csb = new NpgsqlConnectionStringBuilder(result.Options!.ConnectionString);
        Assert.Equal(SslMode.Require, csb.SslMode);
        Assert.Equal(DatabaseDefaults.ConnectTimeoutSeconds, csb.Timeout);
    }

    [Fact]
    public void UnknownJsoncPropertyInDbConfigIsRejected()
    {
        var cfgPath = Path.Combine(_tempDir, "bad.json");
        File.WriteAllText(cfgPath, """{ "host": "h", "database": "d", "unexpected_key": true }""");

        var result = DatabaseConfigResolver.Resolve(
            new DbCliConfigInput(ConfigPath: cfgPath),
            static _ => null,
            _tempDir);

        Assert.False(result.IsValid);
        Assert.Contains("unexpected_key", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NpgsqlConnectionStringSanitizerRedactsPasswordsAndPreservesNonSecrets()
    {
        var sanitizer = new NpgsqlConnectionStringSanitizer();
        var sanitized = sanitizer.Sanitize(
            "Host=ts.local;Port=5432;Database=ips;Username=writer;Password=SuperSecret!;Passfile=/etc/pgpass;SslPassword=CertPass");

        Assert.DoesNotContain("SuperSecret!", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("/etc/pgpass", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("CertPass", sanitized, StringComparison.Ordinal);
        Assert.Contains("ts.local", sanitized, StringComparison.Ordinal);
        Assert.Contains("ips", sanitized, StringComparison.Ordinal);
        Assert.Contains("writer", sanitized, StringComparison.Ordinal);

        var uriSanitized = sanitizer.Sanitize("postgres://writer:UriPass@ts.local:5432/ips?sslmode=verify-full");
        Assert.DoesNotContain("UriPass", uriSanitized, StringComparison.Ordinal);
        Assert.Contains("ts.local", uriSanitized, StringComparison.Ordinal);
        Assert.Contains("ips", uriSanitized, StringComparison.Ordinal);
    }
}
