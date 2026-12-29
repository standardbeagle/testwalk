using Testwalk.Engine;

namespace Testwalk.Batching;

/// <summary>
/// How much of the clock's time this process did not have: a scheduler froze it, or the machine slept. Found as a look that
/// comes far later than it was due, the same way <see cref="Silence"/> tells a freeze from a silent test.
/// </summary>
public sealed class LostTime : IDisposable
{
    private static readonly TimeSpan Look = TimeSpan.FromSeconds(1);

    private readonly CancellationTokenSource _done = new();
    private readonly TimeProvider _time;
    private readonly ICpuPressure? _pressure;
    private readonly Lock _gate = new();
    private long _last;
    private TimeSpan? _stalled;
    private long _ticks;
    private long _stall;
    private int _disposed;

    public LostTime(TimeProvider time, ICpuPressure? pressure = null)
    {
        (_time, _pressure) = (time, pressure);
        (_last, _stalled) = (time.GetTimestamp(), pressure?.SomeTotal());
        _ = WatchAsync(_done.Token);
    }

    /// <summary>
    /// All of it until now. Work that saw this grow was overlapped by a pause: its own timers went on, so a time-out it reports from
    /// then on says nothing. A pause of less than 5 s is not told from a busy host.
    /// </summary>
    public TimeSpan Total
    {
        get
        {
            // After a pause the work's own word may come before the next look is due.
            LookNow();
            return TimeSpan.FromTicks(Interlocked.Read(ref _ticks));
        }
    }

    /// <summary>The host's CPU stall in that time.</summary>
    public TimeSpan Stall => TimeSpan.FromTicks(Interlocked.Read(ref _stall));

    /// <summary>
    /// Waits for <paramref name="change"/> with nothing running, and says how long that was and how much the host stalled in it,
    /// less what is counted as lost already. How <paramref name="change"/> ended is its owner's to see.
    /// </summary>
    public async Task<(TimeSpan Time, TimeSpan Stall)> IdleAsync(Task change)
    {
        var (lost, since, stalled, lostStall) = (Total, _time.GetTimestamp(), _pressure?.SomeTotal(), Stall);
        await Task.WhenAny(change);
        // A freeze that ended with the change is counted here, and not once more by the next look.
        var lostNow = Total;
        var time = _time.GetElapsedTime(since) - (lostNow - lost);
        var stall = HostLoad.Stalled(stalled, _pressure?.SomeTotal()) - (Stall - lostStall);
        return (time > TimeSpan.Zero ? time : TimeSpan.Zero, stall > TimeSpan.Zero ? stall : TimeSpan.Zero);
    }

    private async Task WatchAsync(CancellationToken done)
    {
        try
        {
            while (true)
            {
                await Task.Delay(Look, _time, done);
                LookNow();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // Each stretch of the clock is looked at once, by whoever looks first.
    private void LookNow()
    {
        lock (_gate)
        {
            var now = _time.GetTimestamp();
            var gap = _time.GetElapsedTime(_last, now);
            _last = now;
            // A busy host is late by a little; that is the tier's own time.
            var stalledNow = _pressure?.SomeTotal();
            if (gap > Look * 5)
            {
                Interlocked.Add(ref _ticks, (gap - Look).Ticks);
                Interlocked.Add(ref _stall, HostLoad.Stalled(_stalled, stalledNow).Ticks);
            }
            _stalled = stalledNow;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _done.Cancel();
    }
}
