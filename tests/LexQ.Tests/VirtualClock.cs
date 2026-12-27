namespace LexQ.Tests;

/// <summary>
/// A clock on which time passes only while a test waits. Its timers run on the thread of the test, so
/// a test of the 15-second deadline measures exactly 15 seconds and takes none.
/// </summary>
internal sealed class VirtualClock : TimeProvider
{
    /// <summary>What time it is when a test begins.</summary>
    internal static readonly DateTimeOffset Start = new(2026, 11, 10, 0, 0, 0, TimeSpan.Zero);

    private readonly List<Timer> _timers = [];

    /// <summary>How much time has passed.</summary>
    internal TimeSpan Now { get; private set; }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Now.Ticks;

    public override DateTimeOffset GetUtcNow() => Start + Now;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, () => callback(state));
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Lets time pass until the task ends, and returns its result.</summary>
    internal T Run<T>(Task<T> task)
    {
        while (!task.IsCompleted)
        {
            if (_timers.MinBy(timer => timer.Due) is { } next)
            {
                Fire(next);
            }
            // What waits for a Task.Delay that is canceled continues on another thread.
            else if (!((IAsyncResult)task).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(30)))
            {
                throw new InvalidOperationException("The call waits for something that no timer ends");
            }
        }
        return task.GetAwaiter().GetResult();
    }

    /// <summary>Lets some time pass.</summary>
    internal void Pass(TimeSpan time)
    {
        TimeSpan end = Now + time;
        while (_timers.MinBy(timer => timer.Due) is { } next && next.Due <= end)
        {
            Fire(next);
        }
        Now = end;
    }

    /// <summary>Runs an action once some time has passed.</summary>
    internal void After(TimeSpan time, Action action) => CreateTimer(_ => action(), null, time, Timeout.InfiniteTimeSpan);

    private void Fire(Timer timer)
    {
        _timers.Remove(timer);
        Now = timer.Due;
        timer.Callback();
    }

    private sealed class Timer(VirtualClock clock, Action callback) : ITimer
    {
        internal Action Callback => callback;

        internal TimeSpan Due { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            clock._timers.Remove(this);
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                Due = clock.Now + dueTime;
                clock._timers.Add(this);
            }
            return true;
        }

        public void Dispose() => clock._timers.Remove(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
