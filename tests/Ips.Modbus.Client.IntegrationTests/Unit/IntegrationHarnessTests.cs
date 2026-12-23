using System.Text.Json;
using Ips.Modbus.Client.IntegrationTests.Infrastructure;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Ips.Modbus.Client.IntegrationTests.Unit;

public sealed class IntegrationHarnessTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("false", false)]
    [InlineData("1", false)]
    [InlineData("yes", false)]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData(" true ", true)]
    public void IsEnabledReturnsTrueOnlyWhenRunIntegrationTestsEqualsTrue(string? rawValue, bool expected)
    {
        var enabled = IntegrationTestEnvironment.IsEnabled(
            key => string.Equals(key, IntegrationTestEnvironment.RunIntegrationTestsVar, StringComparison.Ordinal)
                ? rawValue
                : null);

        Assert.Equal(expected, enabled);
    }

    [Fact]
    public void IntegrationFactAndTheoryAutoSkipWhenFlagIsNotTrue()
    {
        if (IntegrationTestEnvironment.IsEnabled())
        {
            return;
        }

        var fact = new IntegrationFactAttribute();
        var theory = new IntegrationTheoryAttribute();

        Assert.Equal(IntegrationTestEnvironment.SkipReason, fact.Skip);
        Assert.Equal(IntegrationTestEnvironment.SkipReason, theory.Skip);
    }

    [Fact]
    public void IntegrationTraitDiscovererEmitsCategoryIntegrationAndOptionalSuite()
    {
        var discoverer = new IntegrationTraitDiscoverer();

        var withoutSuite = discoverer.GetTraits(new StubAttributeInfo(suite: null)).ToArray();
        Assert.Equal([new KeyValuePair<string, string>("Category", "Integration")], withoutSuite);

        var withSuite = discoverer.GetTraits(new StubAttributeInfo(suite: "TimescaleDb")).ToArray();
        Assert.Equal(
            [
                new KeyValuePair<string, string>("Category", "Integration"),
                new KeyValuePair<string, string>("Suite", "TimescaleDb"),
            ],
            withSuite);
    }

    [Fact]
    public void ParseDotEnvHandlesCommentsBlankLinesExportAndQuotes()
    {
        const string content = """
            # Comment line
            
            export IPS_DB_HOST = localhost
            IPS_DB_NAME="ips_custom"
            IPS_DB_PASSWORD='p@ss=word#1'
            IPS_DB_PORT=5433
            MALFORMED_LINE_NO_EQUALS
            """;

        var parsed = IntegrationTestConfig.ParseDotEnv(content);

        Assert.Equal("localhost", parsed["IPS_DB_HOST"]);
        Assert.Equal("ips_custom", parsed["IPS_DB_NAME"]);
        Assert.Equal("p@ss=word#1", parsed["IPS_DB_PASSWORD"]);
        Assert.Equal("5433", parsed["IPS_DB_PORT"]);
        Assert.DoesNotContain("MALFORMED_LINE_NO_EQUALS", parsed.Keys);
    }

    [Fact]
    public void LoadAppliesThreeTierPrecedenceAndSuppressesLowerTierConnectionModeConflict()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(
            Path.Combine(temp.Path, ".env.example"),
            """
            IPS_DB_HOST=example-host
            IPS_DB_PORT=5432
            IPS_DB_NAME=example_db
            IPS_DB_USER=example_user
            IPS_DB_PASSWORD=example_pass
            IPS_DB_SSL_MODE=Prefer
            KEEP_TEST_DATA=false
            """);
        File.WriteAllText(
            Path.Combine(temp.Path, ".env"),
            """
            IPS_DB_HOST=dotenv-host
            IPS_DB_PORT=6432
            KEEP_TEST_DATA=true
            """);

        var processEnv = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["IPS_DB_HOST"] = "process-host",
        };

        var cfg = IntegrationTestConfig.Load(temp.Path, key => processEnv.GetValueOrDefault(key));
        Assert.True(cfg.KeepTestData);
        Assert.Contains("Host=process-host", cfg.Database.ConnectionString, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Port=6432", cfg.Database.ConnectionString, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Database=example_db", cfg.Database.ConnectionString, StringComparison.OrdinalIgnoreCase);

        // Process env connection string must override lower-tier discrete .env/.env.example fields cleanly.
        var connStrEnv = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["IPS_DB_CONNECTION_STRING"] = "Host=connstr-host;Port=7432;Database=connstr_db;Username=u;Password=p",
        };

        var connCfg = IntegrationTestConfig.Load(temp.Path, key => connStrEnv.GetValueOrDefault(key));
        Assert.Contains("Host=connstr-host", connCfg.Database.ConnectionString, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Port=7432", connCfg.Database.ConnectionString, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Database=connstr_db", connCfg.Database.ConnectionString, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LoadDefaultsKeepTestDataToFalse()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(
            Path.Combine(temp.Path, ".env.example"),
            """
            IPS_DB_HOST=localhost
            IPS_DB_PORT=5432
            IPS_DB_NAME=ips_modbus
            IPS_DB_USER=ips_dev
            IPS_DB_PASSWORD=ips_dev_password
            """);

        var cfg = IntegrationTestConfig.Load(temp.Path, static _ => null);
        Assert.False(cfg.KeepTestData);
    }

    [Fact]
    public void LoadDoesNotSuppressSameTierConnectionStringAndDiscreteConflict()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(
            Path.Combine(temp.Path, ".env.example"),
            """
            IPS_DB_CONNECTION_STRING=Host=a;Database=b;Username=c;Password=d
            IPS_DB_HOST=conflict-host
            """);

        Assert.Throws<InvalidOperationException>(() => IntegrationTestConfig.Load(temp.Path, static _ => null));
    }

    [Fact]
    public void LoadIgnoresRunIntegrationTestsInsideDotEnvFiles()
    {
        using var temp = new TempDirectory("ips-integration-harness");
        File.WriteAllText(
            Path.Combine(temp.Path, ".env"),
            """
            RUN_INTEGRATION_TESTS=true
            IPS_DB_HOST=localhost
            IPS_DB_NAME=ips_modbus
            """);

        var cfg = IntegrationTestConfig.Load(temp.Path, static _ => null);
        Assert.DoesNotContain(IntegrationTestEnvironment.RunIntegrationTestsVar, cfg.EffectiveEnvironment.Keys);
        Assert.False(IntegrationTestEnvironment.IsEnabled(static _ => null));
    }

    [Fact]
    public void LoadAllowsHigherTierPgEnvVarsToOverrideLowerTierIpsDbDefaults()
    {
        using var temp = new TempDirectory("ips-integration-harness");
        File.WriteAllText(
            Path.Combine(temp.Path, ".env.example"),
            """
            IPS_DB_HOST=example-host
            IPS_DB_PORT=5432
            IPS_DB_NAME=example_db
            IPS_DB_USER=example_user
            IPS_DB_PASSWORD=example_pass
            """);

        var processEnv = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PGHOST"] = "pg-override-host",
            ["PGPORT"] = "6543",
        };

        var cfg = IntegrationTestConfig.Load(temp.Path, key => processEnv.GetValueOrDefault(key));
        Assert.Contains("Host=pg-override-host", cfg.Database.ConnectionString, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Port=6543", cfg.Database.ConnectionString, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Database=example_db", cfg.Database.ConnectionString, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RepoDevStackContainsOnlyTimescaleDbAndPgAdminWithMatchingCredentialsAndNoSqlInitMounts()
    {
        var repoRoot = IntegrationTestConfig.FindRepoRoot();
        var compose = File.ReadAllText(Path.Combine(repoRoot, "docker-compose.yml"));
        var envExample = IntegrationTestConfig.ParseDotEnv(File.ReadAllText(Path.Combine(repoRoot, ".env.example")));
        using var serversDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "docker", "pgConfigs", "servers.json")));

        Assert.Contains("timescaledb:", compose, StringComparison.Ordinal);
        Assert.Contains("timescale/timescaledb:latest-pg16", compose, StringComparison.Ordinal);
        Assert.Contains("pg_isready", compose, StringComparison.Ordinal);
        Assert.Contains("pgadmin:", compose, StringComparison.Ordinal);
        Assert.Contains("dpage/pgadmin4", compose, StringComparison.Ordinal);
        Assert.Contains("./docker/pgConfigs/servers.json:/pgadmin4/servers.json:ro", compose, StringComparison.Ordinal);
        Assert.DoesNotContain("docker-entrypoint-initdb.d", compose, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(".sql", compose, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("RUN_INTEGRATION_TESTS", envExample.Keys);

        var pgAdminEmail = envExample["PGADMIN_DEFAULT_EMAIL"];
        Assert.False(pgAdminEmail.EndsWith(".local", StringComparison.OrdinalIgnoreCase));
        Assert.Contains($"PGADMIN_DEFAULT_EMAIL:-{pgAdminEmail}", compose, StringComparison.Ordinal);

        var server = serversDoc.RootElement.GetProperty("Servers").GetProperty("1");
        Assert.Equal("timescaledb", server.GetProperty("Host").GetString());
        Assert.Equal(int.Parse(envExample["IPS_DB_PORT"], System.Globalization.CultureInfo.InvariantCulture), server.GetProperty("Port").GetInt32());
        Assert.Equal(envExample["IPS_DB_NAME"], server.GetProperty("MaintenanceDB").GetString());
        Assert.Equal(envExample["IPS_DB_USER"], server.GetProperty("Username").GetString());

        var runsettings = File.ReadAllText(Path.Combine(repoRoot, "integration.runsettings"));
        Assert.Contains("<RUN_INTEGRATION_TESTS>true</RUN_INTEGRATION_TESTS>", runsettings, StringComparison.Ordinal);
    }

    [Fact]
    public void GrafanaReferenceQueriesAllExpandWithoutUnreplacedGrafanaMacros()
    {
        foreach (var (name, template) in GrafanaReferenceQueries.AllTemplates)
        {
            var expanded = GrafanaReferenceQueries.ExpandForNpgsql(template);
            Assert.False(
                expanded.Contains('$', StringComparison.Ordinal),
                $"Query '{name}' still contains an unexpanded Grafana macro token:\n{expanded}");
            Assert.False(string.IsNullOrWhiteSpace(expanded));
        }
    }

    private sealed class StubAttributeInfo(string? suite) : LongLivedMarshalByRefObject, IAttributeInfo
    {
        public IEnumerable<object> GetConstructorArguments() => [];

        public IEnumerable<IAttributeInfo> GetCustomAttributes(string assemblyQualifiedAttributeTypeName) => [];

        public TValue GetNamedArgument<TValue>(string argumentName)
        {
            if (string.Equals(argumentName, nameof(IntegrationFactAttribute.Suite), StringComparison.Ordinal)
                && suite is TValue typed)
            {
                return typed;
            }

            return default!;
        }
    }
}
