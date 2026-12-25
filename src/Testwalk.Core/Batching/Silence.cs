namespace Testwalk.Batching;

/// <summary>
/// Ends <see cref="Token"/> when nothing was heard for <paramref name="bound"/> of the time this process really ran. A run
/// that a scheduler froze (or a machine that slept) finds the clock hours on when it goes on; that is not silence, and
/// would void every batch at once. So a gap between two looks counts as no more than a few looks.
/// </summary>
public sealed class Silence : IDisposable
{
    private readonly CancellationTokenSource _over = new();
    private readonly CancellationTokenSource _done = new();
    private readonly TimeProvider _time;
    private readonly TimeSpan _bound;
    private readonly TimeSpan _look;
    private long _heard;
    private int _disposed;

    public Silence(TimeSpan bound, TimeProvider time)
    {
        (_bound, _time) = (bound, time);
        _look = TimeSpan.FromTicks(Math.Clamp(bound.Ticks / 10, TimeSpan.TicksPerMillisecond, TimeSpan.TicksPerSecond));
        _ = WatchAsync(_done.Token);
    }

    public CancellationToken Token => _over.Token;

    /// <summary>Something was heard: the count starts again.</summary>
    public void Heard() => Interlocked.Increment(ref _heard);

    private async Task WatchAsync(CancellationToken done)
    {
        try
        {
            var (silent, heard, last) = (TimeSpan.Zero, Interlocked.Read(ref _heard), _time.GetTimestamp());
            while (true)
            {
                await Task.Delay(_look, _time, done);
                var now = _time.GetTimestamp();
                var gap = _time.GetElapsedTime(last, now);
                last = now;
                if (Interlocked.Read(ref _heard) is var h && h != heard) (silent, heard) = (TimeSpan.Zero, h);
                else silent += gap < _look * 5 ? gap : _look * 5;
                if (silent < _bound) continue;
                await _over.CancelAsync();
                return;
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
