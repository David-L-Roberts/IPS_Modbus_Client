using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.Client.Persistence;

namespace Ips.Modbus.Client.IntegrationTests.Infrastructure;

/// <summary>
/// Hierarchical configuration loader for opt-in live integration tests (spec §11.2):
/// (1) process env / <c>integration.runsettings</c> &gt; (2) gitignored repo-root <c>.env</c>
/// &gt; (3) tracked repo-root <c>.env.example</c>.
/// </summary>
public sealed record IntegrationTestConfig(
    DatabaseOptions Database,
    bool KeepTestData,
    string RepoRoot,
    IReadOnlyDictionary<string, string> EffectiveEnvironment)
{
    private const string ConnectionStringKey = "IPS_DB_CONNECTION_STRING";

    private static readonly string[] DiscreteConnectionKeys =
    [
        "IPS_DB_HOST",
        "IPS_DB_PORT",
        "IPS_DB_NAME",
        "IPS_DB_USER",
        "IPS_DB_PASSWORD",
        "IPS_DB_SSL_MODE",
    ];

    private static readonly (string PgKey, string IpsKey)[] PgToIpsKeyMap =
    [
        ("PGHOST", "IPS_DB_HOST"),
        ("PGPORT", "IPS_DB_PORT"),
        ("PGDATABASE", "IPS_DB_NAME"),
        ("PGUSER", "IPS_DB_USER"),
        ("PGPASSWORD", "IPS_DB_PASSWORD"),
        ("PGSSLMODE", "IPS_DB_SSL_MODE"),
    ];

    public static string FindRepoRoot(string? startDirectory = null)
    {
        var current = new DirectoryInfo(startDirectory ?? AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "IpsModbusClient.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not locate repository root containing IpsModbusClient.sln starting from '{startDirectory ?? AppContext.BaseDirectory}'.");
    }

    public static IntegrationTestConfig Load(string? repoRoot = null, Func<string, string?>? getProcessEnv = null)
    {
        var root = repoRoot ?? FindRepoRoot();
        var processEnvGetter = getProcessEnv ?? Environment.GetEnvironmentVariable;

        var exampleValues = LoadDotEnvFile(Path.Combine(root, ".env.example"));
        var dotEnvValues = LoadDotEnvFile(Path.Combine(root, ".env"));
        var processValues = CaptureRelevantProcessEnv(processEnvGetter, exampleValues.Keys, dotEnvValues.Keys);

        // Precedence: process env / runsettings (highest) > .env > .env.example (lowest).
        // When a higher tier chooses connection-string mode (or discrete mode) exclusively,
        // suppress lower-tier keys from the opposite mode so DatabaseConfigResolver does not
        // report a false same-layer conflict against .env.example defaults.
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        ApplyTier(merged, exampleValues);
        ApplyTier(merged, dotEnvValues);
        ApplyTier(merged, processValues);

        // Never allow .env or .env.example to flip the opt-in execution gate.
        merged.Remove(IntegrationTestEnvironment.RunIntegrationTestsVar);

        var keepTestData = false;
        if (merged.TryGetValue(IntegrationTestEnvironment.KeepTestDataVar, out var keepRaw)
            && !string.IsNullOrWhiteSpace(keepRaw))
        {
            if (!bool.TryParse(keepRaw.Trim(), out keepTestData))
            {
                throw new InvalidOperationException(
                    $"Invalid {IntegrationTestEnvironment.KeepTestDataVar} value '{keepRaw}'. Expected true or false.");
            }
        }

        var resolution = DatabaseConfigResolver.Resolve(
            new DbCliConfigInput(),
            key => merged.TryGetValue(key, out var value) ? value : null,
            root);

        if (!resolution.IsValid)
        {
            throw new InvalidOperationException(
                $"Invalid integration test database configuration: {resolution.ErrorMessage}");
        }

        if (!resolution.HasDatabaseConfig || resolution.Options is null)
        {
            throw new InvalidOperationException(
                "Integration test database configuration is missing. Configure IPS_DB_* in process env, .env, or .env.example.");
        }

        return new IntegrationTestConfig(resolution.Options, keepTestData, root, merged);
    }

    public static Dictionary<string, string> ParseDotEnv(string content)
    {
        ArgumentNullException.ThrowIfNull(content);

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = new StringReader(content);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith("export ", StringComparison.Ordinal))
            {
                line = line["export ".Length..].TrimStart();
            }

            var equalsIndex = line.IndexOf('=');
            if (equalsIndex <= 0)
            {
                continue;
            }

            var key = line[..equalsIndex].Trim();
            if (key.Length == 0)
            {
                continue;
            }

            var value = line[(equalsIndex + 1)..].Trim();
            if (value.Length >= 2
                && ((value.StartsWith('"') && value.EndsWith('"'))
                    || (value.StartsWith('\'') && value.EndsWith('\''))))
            {
                value = value[1..^1];
            }

            result[key] = value;
        }

        return result;
    }

    private static Dictionary<string, string> LoadDotEnvFile(string path) =>
        File.Exists(path)
            ? ParseDotEnv(File.ReadAllText(path))
            : new Dictionary<string, string>(StringComparer.Ordinal);

    private static Dictionary<string, string> CaptureRelevantProcessEnv(
        Func<string, string?> getter,
        IEnumerable<string> exampleKeys,
        IEnumerable<string> dotEnvKeys)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal)
        {
            ConnectionStringKey,
            IntegrationTestEnvironment.KeepTestDataVar,
            "IPS_DB_ALLOW_OFFLINE_START",
            "IPS_DB_SPOOL_DIR",
            "IPS_DB_SPOOL_MAX_MB",
            "IPS_DB_SHUTDOWN_TIMEOUT_MS",
            "IPS_DB_BATCH_SIZE",
            "IPS_DB_FLUSH_INTERVAL_MS",
            "IPS_DB_MEMORY_BUFFER_CAPACITY",
            "IPS_DB_WRITE_BUFFER_CAPACITY",
            "IPS_DB_SPOOL_SEGMENT_MB",
            "IPS_DB_RECONNECT_MIN_DELAY_MS",
            "IPS_DB_RECONNECT_MAX_DELAY_MS",
            "IPS_DB_REPLAY_BATCH_SIZE",
            "IPS_DB_REPLAY_BATCH_DELAY_MS",
            "PGHOST",
            "PGPORT",
            "PGDATABASE",
            "PGUSER",
            "PGPASSWORD",
            "PGSSLMODE",
        };
        keys.UnionWith(DiscreteConnectionKeys);
        keys.UnionWith(exampleKeys);
        keys.UnionWith(dotEnvKeys);

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            var raw = getter(key);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                values[key] = raw.Trim();
            }
        }

        return values;
    }

    private static void ApplyTier(Dictionary<string, string> target, Dictionary<string, string> tier)
    {
        if (tier.Count == 0)
        {
            return;
        }

        var hasConnStr = tier.TryGetValue(ConnectionStringKey, out var connStr) && !string.IsNullOrWhiteSpace(connStr);
        var hasDiscrete = DiscreteConnectionKeys.Any(k => tier.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v));

        if (hasConnStr && !hasDiscrete)
        {
            foreach (var key in DiscreteConnectionKeys)
            {
                target.Remove(key);
            }
        }
        else if (hasDiscrete && !hasConnStr)
        {
            target.Remove(ConnectionStringKey);
        }

        // If a higher tier sets a PG* variable without setting the paired IPS_DB_* variable
        // in the same tier, remove the lower-tier IPS_DB_* value so DatabaseConfigResolver
        // honors the higher-tier PG* override instead of letting .env.example shadow it.
        foreach (var (pgKey, ipsKey) in PgToIpsKeyMap)
        {
            if (tier.TryGetValue(pgKey, out var pgVal) && !string.IsNullOrWhiteSpace(pgVal)
                && (!tier.TryGetValue(ipsKey, out var ipsVal) || string.IsNullOrWhiteSpace(ipsVal)))
            {
                target.Remove(ipsKey);
            }
        }

        foreach (var (key, value) in tier)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                target[key] = value;
            }
        }
    }
}

/// <summary>
/// Tracks Sessions created during a live TimescaleDB integration test and deletes them via
/// <c>delete_session(UUID)</c> on disposal unless <c>KEEP_TEST_DATA=true</c> (spec §11.2).
/// </summary>
public sealed class TestSessionTracker(NpgsqlTagHistoryRepository repository, bool keepTestData) : IAsyncDisposable
{
    private readonly List<Guid> _sessionIds = [];

    public Guid Track(Guid sessionId)
    {
        _sessionIds.Add(sessionId);
        return sessionId;
    }

    public async ValueTask DisposeAsync()
    {
        if (keepTestData)
        {
            return;
        }

        foreach (var sessionId in _sessionIds)
        {
            try
            {
                await repository.DeleteSessionAsync(sessionId).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup so original test assertions are never masked.
            }
        }
    }
}
