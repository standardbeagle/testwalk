using System.Text.Json;

namespace Testwalk.Batching;

/// <summary>What the scheduler lets this run use now: null is no limit. <see cref="AtOnce"/>: pieces past it stop now, not at their end.</summary>
public sealed record Room(double? Cores, double? MemMb, bool AtOnce)
{
    public static Room Unlimited { get; } = new(null, null, false);

    /// <summary>
    /// How many of <paramref name="slots"/> fit. None, a run that waits holding next to nothing, is only for a room of 0 cores or 0 MB:
    /// any other room is at least one slot, as a small booking is (<see cref="TmanCapacity.FitSlots"/>), or it would wait for ever.
    /// </summary>
    public int Fit(int slots, SlotCost cost) => Cores <= 0 || MemMb <= 0 ? 0 : (int)Math.Clamp(
        Math.Floor(Math.Min((Cores ?? double.PositiveInfinity) / cost.Cores, (MemMb ?? double.PositiveInfinity) / cost.MemMb)), Math.Min(1, slots), slots);
}

/// <summary>
/// How a scheduler takes room back from a run that is under way, and gives it again: a file it names in
/// <see cref="Variable"/> and replaces whole (by rename) whenever its mind changes:
/// <c>{"cores": 4, "memMb": 2048, "now": false}</c>, each field optional. 0 cores or 0 MB is no room at all;
/// anything above is at least one slot. No file is no limit. A file that cannot be read
/// changes nothing: neither more room nor less is guessed.
/// </summary>
public sealed class RoomFile(string? path, TimeSpan? look = null)
{
    public const string Variable = "TMAN_ROOM_FILE";

    private static readonly TimeSpan Look = TimeSpan.FromSeconds(1);

    public static RoomFile Find(Func<string, string?> environment) => new(environment(Variable) is { Length: > 0 } path ? path : null);

    public Room Now { get; private set; } = Room.Unlimited;

    /// <summary>Reads the file; true when it says something else than <see cref="Now"/>, which then is what it says.</summary>
    public bool Read()
    {
        if (path is null || Parse() is not { } room || room == Now) return false;
        Now = room;
        return true;
    }

    /// <summary>Ends when the file says something new; never, for a run nobody named a file for.</summary>
    public async Task ChangedAsync(CancellationToken ct)
    {
        if (path is null) await Task.Delay(Timeout.Infinite, ct);
        while (!Read()) await Task.Delay(look ?? Look, ct);
    }

    private Room? Parse()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path!));
            var o = doc.RootElement;
            if (o.ValueKind != JsonValueKind.Object) return null;
            if (!Number(o, "cores", out var cores) || !Number(o, "memMb", out var mem)) return null;
            return new Room(cores, mem, o.TryGetProperty("now", out var now) && now.ValueKind == JsonValueKind.True);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return Room.Unlimited;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static bool Number(JsonElement o, string name, out double? value)
    {
        value = null;
        if (!o.TryGetProperty(name, out var v)) return true;
        if (v.ValueKind != JsonValueKind.Number || v.GetDouble() < 0) return false;
        value = v.GetDouble();
        return true;
    }
}
