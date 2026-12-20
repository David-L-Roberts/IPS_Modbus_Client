using System.Reflection;

namespace Ips.Modbus.Client.Core.Observability;

/// <summary>
/// IPS OpenTelemetry resource metadata attached to structured JSON logs and future OTLP export (spec §10.1).
/// </summary>
public sealed record IpsResourceInfo(
    string Namespace,
    string Name,
    string Version,
    string InstanceId)
{
    public const string DefaultNamespace = "ips";
    public const string DefaultServiceName = "ipsModbusClient";

    public static IpsResourceInfo Create(
        TimeProvider timeProvider,
        string? sessionId = null,
        string? version = null,
        string? serviceName = null)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);

        var resolvedVersion = string.IsNullOrWhiteSpace(version)
            ? GetDefaultVersion()
            : version;
        var resolvedInstanceId = string.IsNullOrWhiteSpace(sessionId)
            ? UuidV7.NewGuid(timeProvider).ToString("D")
            : sessionId;

        return new IpsResourceInfo(
            DefaultNamespace,
            string.IsNullOrWhiteSpace(serviceName) ? DefaultServiceName : serviceName,
            resolvedVersion,
            resolvedInstanceId);
    }

    public IReadOnlyDictionary<string, object> ToAttributes() =>
        new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["service.namespace"] = Namespace,
            ["service.name"] = Name,
            ["service.version"] = Version,
            ["service.instance.id"] = InstanceId,
        };

    public static string GetDefaultVersion()
    {
        var assembly = typeof(IpsResourceInfo).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            return informational;
        }

        return assembly.GetName().Version?.ToString() ?? "0.0.0";
    }
}
