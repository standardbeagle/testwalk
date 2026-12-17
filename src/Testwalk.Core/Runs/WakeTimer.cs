namespace Testwalk.Runs;

/// <summary>
/// The one timer to an instant. The drain uses it for the instants its workspace's policy and the
/// store set: the next renewal of a lease, the next attempt to reach the store, and, while idle,
/// the earliest instant something becomes claimable with no event (a lease running out, a parked
/// step's <c>wake_at</c>). The link uses it for the server's silence deadline on a worker's run
/// and the worker's next activity frame, and a <c>RunDeadline</c> for the worker's own git:
/// instants from the step's policy. The server's question deadlines wait on it for the earliest
/// pending <c>decide_by</c> (an instant from the step's or workspace's policy). The server's Tailscale
/// presence waits on it before reaching tailscaled's bus again (a back-off) and for a node key's warning window to open (a
/// deadline from the warning policy); a deploy, before following the server's host events again after the server dropped
/// the follow (a back-off). Every caller races it against the events that can come first
/// and the cancel; nothing else waits on a clock.
/// </summary>
public static class WakeTimer
{
    public static Task At(TimeProvider clock, DateTimeOffset wakeAt, CancellationToken ct)
    {
        var due = wakeAt - clock.GetUtcNow();
        if (due <= TimeSpan.Zero) return Task.CompletedTask;
        var timer = Task.Delay(due, clock, ct);
        // The clock may have passed wakeAt between reading it and starting the timer, which would
        // then fire that much late; read it again once the timer runs.
        return clock.GetUtcNow() >= wakeAt ? Task.CompletedTask : timer;
    }

    /// <summary>
    /// The beat after the one due at <paramref name="due"/>: one <paramref name="interval"/> on from
    /// that beat, never from the clock read once its work is done, since a clock that moved during
    /// the work would put every later beat a whole interval late. A beat already a whole interval or
    /// more behind <paramref name="now"/> (the work outlasted it) is due now, once, rather than once
    /// for each interval it missed.
    /// </summary>
    public static DateTimeOffset NextBeat(DateTimeOffset due, TimeSpan interval, DateTimeOffset now)
    {
        var next = due + interval;
        return next + interval <= now ? now : next;
    }
}
