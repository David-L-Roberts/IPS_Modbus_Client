using System.CommandLine;
using Ips.Modbus.Client.Core.Persistence;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Shared database CLI option definitions scoped strictly to DB-capable commands (<c>run</c>,
/// <c>batch</c>, and <c>db</c>; excluded from standalone <c>repl</c>, <c>read</c>, <c>write</c>,
/// <c>poll</c>, <c>bench</c>, and <c>validate</c>) (spec §6.2, §7.1).
/// </summary>
internal sealed class DbCliOptions
{
    public Option<string?> ConfigPath { get; } = new("--db-config")
    {
        Description = "Path to a JSONC database configuration file (extension-agnostic; supports //, /* */, and trailing commas).",
    };

    public Option<string?> ConnectionString { get; } = new("--db-connection-string")
    {
        Description = "PostgreSQL/TimescaleDB connection string or URI (cannot be combined with discrete --db-* connection flags in the same layer).",
    };

    public Option<string?> Host { get; } = new("--db-host")
    {
        Description = "PostgreSQL/TimescaleDB server host (cannot be combined with --db-connection-string in the same layer).",
    };

    public Option<int?> Port { get; } = new("--db-port")
    {
        Description = "PostgreSQL/TimescaleDB TCP port (1..65535; default 5432).",
    };

    public Option<string?> Database { get; } = new("--db-name")
    {
        Description = "PostgreSQL/TimescaleDB database name.",
    };

    public Option<string?> Username { get; } = new("--db-user")
    {
        Description = "PostgreSQL/TimescaleDB username.",
    };

    public Option<string?> Password { get; } = new("--db-password")
    {
        Description = "PostgreSQL/TimescaleDB password (always redacted from logs and stderr).",
    };

    public Option<string?> SslMode { get; } = new("--db-ssl-mode")
    {
        Description = "PostgreSQL SSL mode: Disable, Allow, Prefer, Require, VerifyCA (verify-ca), or VerifyFull (verify-full).",
    };

    public Option<bool?> NoAutoMigrate { get; } = new("--no-auto-migrate")
    {
        Description = "Skip automatic embedded DbUp schema migrations at startup (use ipsModbusClient db init for DBA-managed environments).",
        Arity = ArgumentArity.ZeroOrOne,
        CustomParser = static result => ParseOptionalFlagBool(result, "--no-auto-migrate"),
    };

    public Option<bool?> AllowOfflineStart { get; } = new("--db-allow-offline-start")
    {
        Description = "Allow starting in Degraded state when TimescaleDB is transiently unreachable at startup.",
        Arity = ArgumentArity.ZeroOrOne,
        CustomParser = static result => ParseOptionalFlagBool(result, "--db-allow-offline-start"),
    };

    public Option<string?> SpoolDir { get; } = new("--db-spool-dir")
    {
        Description = "Directory for bounded local NDJSON Outage Spool segments (overrides IPS_DB_SPOOL_DIR; default <exe-dir>/spool).",
    };

    public Option<int?> SpoolMaxMb { get; } = new("--db-spool-max-mb")
    {
        Description = "Maximum Outage Spool disk usage in MB per Session (0 disables disk spill; default 256).",
    };

    public Option<int?> ShutdownFlushTimeoutMs { get; } = new("--db-shutdown-timeout-ms")
    {
        Description = "Graceful shutdown flush timeout in milliseconds (default 5000).",
    };

    public void AddConnectionOptions(Command command, bool recursive)
    {
        ArgumentNullException.ThrowIfNull(command);

        ConfigPath.Recursive = recursive;
        ConnectionString.Recursive = recursive;
        Host.Recursive = recursive;
        Port.Recursive = recursive;
        Database.Recursive = recursive;
        Username.Recursive = recursive;
        Password.Recursive = recursive;
        SslMode.Recursive = recursive;

        command.Options.Add(ConfigPath);
        command.Options.Add(ConnectionString);
        command.Options.Add(Host);
        command.Options.Add(Port);
        command.Options.Add(Database);
        command.Options.Add(Username);
        command.Options.Add(Password);
        command.Options.Add(SslMode);
    }

    public void AddRuntimeOptions(Command command)
    {
        ArgumentNullException.ThrowIfNull(command);

        command.Options.Add(NoAutoMigrate);
        command.Options.Add(AllowOfflineStart);
        command.Options.Add(SpoolDir);
        command.Options.Add(SpoolMaxMb);
        command.Options.Add(ShutdownFlushTimeoutMs);
    }

    public DbCliConfigInput ReadCliInput(ParseResult parseResult, bool includeRuntimeOptions)
    {
        ArgumentNullException.ThrowIfNull(parseResult);

        return new DbCliConfigInput(
            ConfigPath: parseResult.GetValue(ConfigPath),
            ConnectionString: parseResult.GetValue(ConnectionString),
            Host: parseResult.GetValue(Host),
            Port: parseResult.GetValue(Port),
            Database: parseResult.GetValue(Database),
            Username: parseResult.GetValue(Username),
            Password: parseResult.GetValue(Password),
            SslMode: parseResult.GetValue(SslMode),
            NoAutoMigrate: includeRuntimeOptions ? parseResult.GetValue(NoAutoMigrate) : null,
            AllowOfflineStart: includeRuntimeOptions ? parseResult.GetValue(AllowOfflineStart) : null,
            SpoolDir: includeRuntimeOptions ? parseResult.GetValue(SpoolDir) : null,
            SpoolMaxMb: includeRuntimeOptions ? parseResult.GetValue(SpoolMaxMb) : null,
            ShutdownFlushTimeoutMs: includeRuntimeOptions ? parseResult.GetValue(ShutdownFlushTimeoutMs) : null);
    }

    private static bool? ParseOptionalFlagBool(System.CommandLine.Parsing.ArgumentResult result, string flagName)
    {
        if (result.Tokens.Count == 0)
        {
            return true;
        }

        var raw = result.Tokens[0].Value;
        if (bool.TryParse(raw, out var parsed))
        {
            return parsed;
        }

        result.AddError($"Invalid {flagName} value '{raw}'. Expected true or false.");
        return null;
    }
}
