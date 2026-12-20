using System.Reflection;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Persistence;
using Ips.Modbus.Protocol;
using Xunit;

namespace Ips.Modbus.Client.Persistence.Tests;

public sealed class ArchitectureDagTests
{
    [Fact]
    public void ProductionAssembliesFormAcyclicDagAndEmbedVersionInfo()
    {
        var protocolRefs = GetIpsRefs(typeof(ProtocolAssemblyMarker).Assembly);
        var coreRefs = GetIpsRefs(typeof(CoreAssemblyMarker).Assembly);
        var persistenceRefs = GetIpsRefs(typeof(PersistenceAssemblyMarker).Assembly);

        Assert.Empty(protocolRefs);
        Assert.Equal(["Ips.Modbus.Protocol"], coreRefs);
        Assert.Equal(["Ips.Modbus.Client.Core"], persistenceRefs);
        Assert.DoesNotContain("ipsModbusClient", persistenceRefs, StringComparer.OrdinalIgnoreCase);

        var infoVersion = typeof(PersistenceAssemblyMarker).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        Assert.NotNull(infoVersion);
        Assert.StartsWith("0.1.0+", infoVersion, StringComparison.Ordinal);

        Assembly[] productionAssemblies =
        [
            typeof(ProtocolAssemblyMarker).Assembly,
            typeof(CoreAssemblyMarker).Assembly,
            typeof(PersistenceAssemblyMarker).Assembly,
        ];
        foreach (var assembly in productionAssemblies)
        {
            Assert.DoesNotContain(
                assembly.GetReferencedAssemblies(),
                static name => name.Name?.StartsWith("OpenTelemetry", StringComparison.OrdinalIgnoreCase) == true);
        }
    }

    private static string[] GetIpsRefs(Assembly assembly) =>
        assembly.GetReferencedAssemblies()
            .Select(static name => name.Name ?? string.Empty)
            .Where(static name => name.StartsWith("Ips.", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("ips", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .ToArray();
}
