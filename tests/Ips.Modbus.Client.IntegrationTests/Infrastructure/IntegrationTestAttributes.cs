using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Ips.Modbus.Client.IntegrationTests.Infrastructure;

/// <summary>
/// Environment gate helpers for opt-in live integration tests (spec §11.2).
/// </summary>
public static class IntegrationTestEnvironment
{
    public const string RunIntegrationTestsVar = "RUN_INTEGRATION_TESTS";
    public const string KeepTestDataVar = "KEEP_TEST_DATA";

    public const string SkipReason =
        "Skipped: set RUN_INTEGRATION_TESTS=true (or pass --settings integration.runsettings) to run live integration tests.";

    public static bool IsEnabled(Func<string, string?>? getEnvironmentVariable = null)
    {
        var getter = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var raw = getter(RunIntegrationTestsVar);
        return string.Equals(raw?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Emits <c>Category=Integration</c> (and optional <c>Suite=&lt;name&gt;</c>) xUnit traits for
/// <see cref="IntegrationFactAttribute"/> and <see cref="IntegrationTheoryAttribute"/>.
/// </summary>
public sealed class IntegrationTraitDiscoverer : ITraitDiscoverer
{
    public IEnumerable<KeyValuePair<string, string>> GetTraits(IAttributeInfo traitAttribute)
    {
        ArgumentNullException.ThrowIfNull(traitAttribute);

        yield return new KeyValuePair<string, string>("Category", "Integration");

        var suite = traitAttribute.GetNamedArgument<string?>(nameof(IntegrationFactAttribute.Suite));
        if (!string.IsNullOrWhiteSpace(suite))
        {
            yield return new KeyValuePair<string, string>("Suite", suite.Trim());
        }
    }
}

/// <summary>
/// Opt-in xUnit <see cref="FactAttribute"/> that auto-skips on plain <c>dotnet test</c> unless
/// <c>RUN_INTEGRATION_TESTS=true</c> is set in the process environment or runsettings.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
[TraitDiscoverer(
    "Ips.Modbus.Client.IntegrationTests.Infrastructure.IntegrationTraitDiscoverer",
    "Ips.Modbus.Client.IntegrationTests")]
public sealed class IntegrationFactAttribute : FactAttribute, ITraitAttribute
{
    public IntegrationFactAttribute()
    {
        if (!IntegrationTestEnvironment.IsEnabled())
        {
            Skip = IntegrationTestEnvironment.SkipReason;
        }
    }

    public string? Suite { get; set; }
}

/// <summary>
/// Opt-in xUnit <see cref="TheoryAttribute"/> that auto-skips on plain <c>dotnet test</c> unless
/// <c>RUN_INTEGRATION_TESTS=true</c> is set in the process environment or runsettings.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
[TraitDiscoverer(
    "Ips.Modbus.Client.IntegrationTests.Infrastructure.IntegrationTraitDiscoverer",
    "Ips.Modbus.Client.IntegrationTests")]
public sealed class IntegrationTheoryAttribute : TheoryAttribute, ITraitAttribute
{
    public IntegrationTheoryAttribute()
    {
        if (!IntegrationTestEnvironment.IsEnabled())
        {
            Skip = IntegrationTestEnvironment.SkipReason;
        }
    }

    public string? Suite { get; set; }
}
