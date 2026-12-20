using Microsoft.Extensions.Logging;

namespace Ips.Modbus.Client.Core.Observability;

/// <summary>
/// Additive startup seam allowing a future OpenTelemetry/OTLP exporter package to attach without
/// modifying core protocol, polling, persistence, or CLI code (spec §10.1).
/// </summary>
public interface IObservabilityBuilder
{
    IpsResourceInfo Resource { get; }

    string ActivitySourceName { get; }

    string MeterName { get; }

    ILoggingBuilder Logging { get; }

    IObservabilityBuilder AddActivitySource(string sourceName);

    IObservabilityBuilder AddMeter(string meterName);

    IObservabilityBuilder ConfigureLogging(Action<ILoggingBuilder> configure);
}

/// <summary>
/// Default BCL-only <see cref="IObservabilityBuilder"/> implementation used at startup.
/// </summary>
public sealed class ObservabilityBuilder : IObservabilityBuilder
{
    private readonly List<string> _activitySources = [];
    private readonly List<string> _meters = [];

    public IpsResourceInfo Resource { get; }

    public string ActivitySourceName { get; }

    public string MeterName { get; }

    public ILoggingBuilder Logging { get; }

    public IReadOnlyList<string> ActivitySources => _activitySources;

    public IReadOnlyList<string> Meters => _meters;

    public ObservabilityBuilder(
        IpsResourceInfo resource,
        string activitySourceName,
        string meterName,
        ILoggingBuilder logging)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentException.ThrowIfNullOrWhiteSpace(activitySourceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(meterName);
        ArgumentNullException.ThrowIfNull(logging);

        Resource = resource;
        ActivitySourceName = activitySourceName;
        MeterName = meterName;
        Logging = logging;

        _activitySources.Add(activitySourceName);
        _meters.Add(meterName);
    }

    public IObservabilityBuilder AddActivitySource(string sourceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);
        if (!_activitySources.Contains(sourceName, StringComparer.Ordinal))
        {
            _activitySources.Add(sourceName);
        }

        return this;
    }

    public IObservabilityBuilder AddMeter(string meterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(meterName);
        if (!_meters.Contains(meterName, StringComparer.Ordinal))
        {
            _meters.Add(meterName);
        }

        return this;
    }

    public IObservabilityBuilder ConfigureLogging(Action<ILoggingBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(Logging);
        return this;
    }
}
