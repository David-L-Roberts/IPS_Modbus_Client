using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Ips.Modbus.TestSupport;

/// <summary>
/// Snapshot of a single metric measurement captured by <see cref="TestMetricCollector"/>.
/// </summary>
public sealed record RecordedMeasurement(
    string InstrumentName,
    string? Unit,
    double Value,
    IReadOnlyDictionary<string, object?> Tags);

/// <summary>
/// Thread-safe <see cref="MeterListener"/> collector for offline unit tests (spec §11.2).
/// </summary>
public sealed class TestMetricCollector : IDisposable
{
    private readonly MeterListener _listener;
    private readonly ConcurrentQueue<RecordedMeasurement> _measurements = new();
    private readonly Meter? _meterFilter;

    public TestMetricCollector(
        string meterName = "IPS.Modbus.Client",
        Meter? meterFilter = null)
    {
        _meterFilter = meterFilter;
        _listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                var matchesMeter = _meterFilter is null
                    ? string.Equals(instrument.Meter.Name, meterName, StringComparison.Ordinal)
                    : ReferenceEquals(instrument.Meter, _meterFilter);

                if (matchesMeter)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };

        _listener.SetMeasurementEventCallback<long>(RecordLong);
        _listener.SetMeasurementEventCallback<int>(RecordInt);
        _listener.SetMeasurementEventCallback<double>(RecordDouble);
        _listener.Start();
    }

    public IReadOnlyList<RecordedMeasurement> Measurements => _measurements.ToArray();

    public void RecordObservableInstruments() => _listener.RecordObservableInstruments();

    private void RecordLong(Instrument instrument, long measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state) =>
        Enqueue(instrument, measurement, tags);

    private void RecordInt(Instrument instrument, int measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state) =>
        Enqueue(instrument, measurement, tags);

    private void RecordDouble(Instrument instrument, double measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state) =>
        Enqueue(instrument, measurement, tags);

    private void Enqueue(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var tagDict = new Dictionary<string, object?>(tags.Length, StringComparer.Ordinal);
        foreach (var tag in tags)
        {
            tagDict[tag.Key] = tag.Value;
        }

        _measurements.Enqueue(new RecordedMeasurement(instrument.Name, instrument.Unit, value, tagDict));
    }

    public void Dispose() => _listener.Dispose();
}
