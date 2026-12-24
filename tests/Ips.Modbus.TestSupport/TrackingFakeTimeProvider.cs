using Microsoft.Extensions.Time.Testing;

namespace Ips.Modbus.TestSupport;

/// <summary>
/// Wraps <see cref="FakeTimeProvider"/> so tests can wait until a component has armed its
/// timer (such as <c>TargetPoller</c>'s inter-cycle <c>Task.Delay</c>) before advancing fake time.
/// </summary>
public sealed class TrackingFakeTimeProvider(DateTimeOffset start) : TimeProvider
{
    private readonly FakeTimeProvider _inner = new(start);
    private readonly Dictionary<TimeSpan, int> _timerCounts = [];
    private readonly Dictionary<TimeSpan, int> _oneShotTimerCounts = [];
    private int _totalOneShotTimerCount;
    private readonly object _gate = new();

    public override TimeZoneInfo LocalTimeZone => _inner.LocalTimeZone;

    public override long TimestampFrequency => _inner.TimestampFrequency;

    public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();

    public override long GetTimestamp() => _inner.GetTimestamp();

    public void Advance(TimeSpan delta) => _inner.Advance(delta);

    public int GetTimerCount(TimeSpan dueTime)
    {
        lock (_gate)
        {
            return _timerCounts.GetValueOrDefault(dueTime);
        }
    }

    public int GetOneShotTimerCount(TimeSpan dueTime)
    {
        lock (_gate)
        {
            return _oneShotTimerCounts.GetValueOrDefault(dueTime);
        }
    }

    public int TotalOneShotTimerCount
    {
        get
        {
            lock (_gate)
            {
                return _totalOneShotTimerCount;
            }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = _inner.CreateTimer(callback, state, dueTime, period);
        if (dueTime != Timeout.InfiniteTimeSpan)
        {
            RecordTimer(dueTime, period);
        }

        return new TrackedTimer(this, timer);
    }

    private void RecordTimer(TimeSpan dueTime, TimeSpan period)
    {
        lock (_gate)
        {
            _timerCounts[dueTime] = _timerCounts.GetValueOrDefault(dueTime) + 1;
            if (period == Timeout.InfiniteTimeSpan)
            {
                _oneShotTimerCounts[dueTime] = _oneShotTimerCounts.GetValueOrDefault(dueTime) + 1;
                _totalOneShotTimerCount++;
            }
        }
    }

    private sealed class TrackedTimer(TrackingFakeTimeProvider owner, ITimer inner) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            var changed = inner.Change(dueTime, period);
            if (changed && dueTime != Timeout.InfiniteTimeSpan)
            {
                owner.RecordTimer(dueTime, period);
            }

            return changed;
        }

        public void Dispose() => inner.Dispose();

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
