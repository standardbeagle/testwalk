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
    private long _ticks;
    private long _stall;
    private int _disposed;

    public LostTime(TimeProvider time, ICpuPressure? pressure = null)
    {
        (_time, _pressure) = (time, pressure);
        _ = WatchAsync(_done.Token);
    }

    public TimeSpan Total => TimeSpan.FromTicks(Interlocked.Read(ref _ticks));

    /// <summary>The host's CPU stall in that time.</summary>
    public TimeSpan Stall => TimeSpan.FromTicks(Interlocked.Read(ref _stall));

    private async Task WatchAsync(CancellationToken done)
    {
        try
        {
            var (last, stalled) = (_time.GetTimestamp(), _pressure?.SomeTotal());
            while (true)
            {
                await Task.Delay(Look, _time, done);
                var now = _time.GetTimestamp();
                var gap = _time.GetElapsedTime(last, now);
                last = now;
                // A busy host is late by a little; that is the tier's own time.
                var stalledNow = _pressure?.SomeTotal();
                if (gap > Look * 5)
                {
                    Interlocked.Add(ref _ticks, (gap - Look).Ticks);
                    Interlocked.Add(ref _stall, HostLoad.Stalled(stalled, stalledNow).Ticks);
                }
                stalled = stalledNow;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _done.Cancel();
    }
}
