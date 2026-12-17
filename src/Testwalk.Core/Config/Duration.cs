using System.Text.Json.Serialization;

namespace Testwalk.Config;

/// <summary>
/// A positive span written as hours, minutes and seconds in that order, each at most once:
/// <c>90s</c>, <c>10m</c>, <c>1h</c>, <c>1h30m</c>. A span set in code below a second (a test's
/// stall window) prints its milliseconds too (<c>150ms</c>), which a workflow cannot write.
/// </summary>
[JsonConverter(typeof(DurationJsonConverter))]
public readonly record struct Duration(TimeSpan Value)
{
    private const string Units = "hms";
    private static readonly long[] UnitTicks = [TimeSpan.TicksPerHour, TimeSpan.TicksPerMinute, TimeSpan.TicksPerSecond];

    // Six digits per unit keeps every sum far inside TimeSpan and still allows 999999h.
    private const int MaxDigits = 6;

    public static bool TryParse(string text, out Duration duration)
    {
        duration = default;
        long ticks = 0;
        var lastUnit = -1;
        var pos = 0;
        while (pos < text.Length)
        {
            var start = pos;
            while (pos < text.Length && char.IsAsciiDigit(text[pos])) pos++;
            var digits = pos - start;
            if (digits == 0 || digits > MaxDigits || pos == text.Length) return false;
            var unit = Units.IndexOf(text[pos]);
            if (unit <= lastUnit) return false;
            ticks += int.Parse(text.AsSpan(start, digits)) * UnitTicks[unit];
            lastUnit = unit;
            pos++;
        }
        if (ticks <= 0) return false;
        duration = new Duration(TimeSpan.FromTicks(ticks));
        return true;
    }

    public override string ToString()
    {
        var text = "";
        if (Value.Days * 24 + Value.Hours is > 0 and var h) text += $"{h}h";
        if (Value.Minutes > 0) text += $"{Value.Minutes}m";
        if (Value.Seconds > 0) text += $"{Value.Seconds}s";
        if (Value.Milliseconds > 0) text += $"{Value.Milliseconds}ms";
        return text;
    }
}

/// <summary>
/// A retry back-off written <c>A..B</c>: the first retry waits A, each next one doubles, never
/// past B. A must not exceed B.
/// </summary>
[JsonConverter(typeof(BackoffJsonConverter))]
public readonly record struct Backoff(Duration Start, Duration Cap)
{
    public static bool TryParse(string text, out Backoff backoff)
    {
        backoff = default;
        var dots = text.IndexOf("..", StringComparison.Ordinal);
        if (dots < 0
            || !Duration.TryParse(text[..dots], out var start)
            || !Duration.TryParse(text[(dots + 2)..], out var cap)
            || start.Value > cap.Value)
            return false;
        backoff = new Backoff(start, cap);
        return true;
    }

    /// <summary>The wait before the retry that follows <paramref name="retriesSpent"/> earlier ones.</summary>
    public TimeSpan DelayFor(int retriesSpent)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(retriesSpent);
        var ticks = Start.Value.Ticks;
        for (var i = 0; i < retriesSpent && ticks < Cap.Value.Ticks; i++) ticks *= 2;
        return TimeSpan.FromTicks(Math.Min(ticks, Cap.Value.Ticks));
    }

    public override string ToString() => $"{Start}..{Cap}";
}
