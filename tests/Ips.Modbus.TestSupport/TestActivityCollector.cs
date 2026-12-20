using System.Collections.Concurrent;
using System.Diagnostics;

namespace Ips.Modbus.TestSupport;

/// <summary>
/// Thread-safe <see cref="ActivityListener"/> collector for offline unit tests (spec §11.2).
/// </summary>
public sealed class TestActivityCollector : IDisposable
{
    private readonly ActivityListener _listener;
    private readonly ConcurrentQueue<Activity> _activities = new();
    private readonly Func<Activity, bool>? _filter;

    public TestActivityCollector(
        string sourceName = "IPS.Modbus.Client",
        Func<Activity, bool>? filter = null)
    {
        _filter = filter;
        _listener = new ActivityListener
        {
            ShouldListenTo = source => string.Equals(source.Name, sourceName, StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (_filter is null || _filter(activity))
                {
                    _activities.Enqueue(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public IReadOnlyList<Activity> Activities => _activities.ToArray();

    public void Dispose() => _listener.Dispose();
}
