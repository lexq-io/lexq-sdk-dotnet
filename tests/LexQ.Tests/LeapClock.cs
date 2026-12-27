namespace LexQ.Tests;

/// <summary>
/// The time of the system, which a test can put forward. The test then does not wait until an attempt
/// without an answer runs out of time, and an attempt with one has all the time it needs.
/// </summary>
internal sealed class LeapClock : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly HashSet<Timer> _timers = [];
    private long _ahead;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => TimeProvider.System.GetElapsedTime(0).Ticks + Volatile.Read(ref _ahead);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Puts the time forward, and starts what is due by then.</summary>
    internal void Leap(TimeSpan time)
    {
        lock (_lock)
        {
            Volatile.Write(ref _ahead, _ahead + time.Ticks);
            foreach (Timer timer in _timers)
            {
                timer.Reset();
            }
        }
    }

    /// <summary>A timer of the system that goes by the time of the clock.</summary>
    private sealed class Timer(LeapClock clock, TimerCallback callback, object? state) : ITimer
    {
        private readonly ITimer _timer = TimeProvider.System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        private long _due;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            lock (clock._lock)
            {
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    clock._timers.Remove(this);
                }
                else
                {
                    clock._timers.Add(this);
                    _due = clock.GetTimestamp() + dueTime.Ticks;
                }
                return _timer.Change(dueTime, period);
            }
        }

        /// <summary>Sets the timer of the system again. Its callback can run twice, which ends nothing twice.</summary>
        internal void Reset() => _timer.Change(TimeSpan.FromTicks(Math.Max(0, _due - clock.GetTimestamp())), Timeout.InfiniteTimeSpan);

        public void Dispose()
        {
            lock (clock._lock)
            {
                clock._timers.Remove(this);
            }
            _timer.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
