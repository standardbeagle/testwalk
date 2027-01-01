using System.Text.Json;
using System.Text.Json.Nodes;
using Testwalk.Runs;

namespace Testwalk.Batching;

/// <summary>What the scheduler lets this run use now: null is no limit. <see cref="AtOnce"/>: pieces past it stop now, not at their end.</summary>
public sealed record Room(double? Cores, double? MemMb, bool AtOnce)
{
    public static Room Unlimited { get; } = new(null, null, false);

    /// <summary>What this room and <paramref name="other"/> both allow.</summary>
    public Room Within(Room other) => new(Least(Cores, other.Cores), Least(MemMb, other.MemMb), AtOnce || other.AtOnce);

    private static double? Least(double? a, double? b) => a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);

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
/// <para>
/// While a run follows its file it says so beside it (<see cref="Follow"/>), so that a scheduler asks only those that would answer.
/// </para>
/// </summary>
public sealed class RoomFile(string? path, TimeSpan? look = null)
{
    public const string Variable = "TMAN_ROOM_FILE";

    /// <summary>
    /// Set (to anything) when the scheduler stopped this command to take its room back and now starts it again: the run goes on from
    /// what the stopped one had proved, as with <c>--resume</c>, without the command having to be another.
    /// </summary>
    public const string RestartVariable = "TMAN_RESTART";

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

    /// <summary>
    /// Says that this process follows the file until the result is disposed: <c>{"pid": 123, "startTicks": 456}</c> in a file of the
    /// same name with the extension <c>follows</c>. The start (clock ticks after boot, as in <c>/proc/&lt;pid&gt;/stat</c>) tells a later
    /// process with the same pid apart, since a killed run leaves the file behind. Not being able to say so is no fault of the run:
    /// it is then not asked for room, and <see cref="Following.Failed"/> has the reason.
    /// </summary>
    public Following Follow()
    {
        if (path is null || ProcFs.Stat(Environment.ProcessId) is not { } self) return new Following(null, "", null);
        var said = new JsonObject { ["pid"] = self.Pid, ["startTicks"] = self.StartTime }.ToJsonString();
        var follows = Path.ChangeExtension(path, "follows");
        var temporary = $"{follows}.{self.Pid}.tmp";
        try
        {
            File.WriteAllText(temporary, said);
            File.Move(temporary, follows, overwrite: true);
            return new Following(follows, said, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new Following(null, "", e.Message);
        }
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

/// <summary>That this process follows its room file, said in <paramref name="path"/> until disposed. <see cref="Failed"/>: why it could not be said.</summary>
public sealed class Following(string? path, string said, string? failed) : IDisposable
{
    public string? Failed => failed;

    /// <summary>Takes the word back, unless another process has said since that it is the one that follows.</summary>
    public void Dispose()
    {
        if (path is null) return;
        try
        {
            if (File.ReadAllText(path) == said) File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
