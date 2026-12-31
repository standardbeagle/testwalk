using System.Text;

namespace Testwalk.Batching;

/// <summary>
/// Where one batch's processes live: a directory of its own under the tier's, a temporary directory with a short path
/// (<see cref="BatchTemp"/>) that every process of the batch gets as <c>TMPDIR</c> (and <c>TMP</c>, <c>TEMP</c>), and a name for the batch
/// (<c>TESTWALK_BATCH</c>, the <c>{batch}</c> placeholder) a project can give its instances, ports or databases, so two
/// batches running at once never share a file or a name. testwalk makes them before the batch and removes them after.
/// </summary>
public sealed class BatchPlace
{
    /// <summary>The variable naming the batch, the same text as <c>{batch}</c>.</summary>
    public const string NameVariable = "TESTWALK_BATCH";

    /// <summary>The variable naming the batch's own directory, the same path as <c>{batch.dir}</c>.</summary>
    public const string DirectoryVariable = "TESTWALK_BATCH_DIR";

    /// <summary>The placeholders a batch fills, which a tier's arguments and env values may hold.</summary>
    public static readonly string[] Placeholders = ["batch", "batch.dir"];

    private BatchPlace(string name, string directory, string? temp)
    {
        Name = name;
        Directory = directory;
        Temp = temp ?? Path.Combine(directory, "tmp");
        Reports = Path.Combine(directory, "reports");
    }

    /// <summary>The batch's name: short, unique in the run (its tag, the tier, the work), letters, digits and dashes only.</summary>
    public string Name { get; }

    public string Directory { get; }

    public string Temp { get; }

    /// <summary>A reports directory of the batch's own, for a driver that writes files there.</summary>
    public string Reports { get; }

    /// <summary>Makes <paramref name="work"/>'s place under <paramref name="root"/> (the tier's batches directory) for run <paramref name="run"/>, its temporary directory from <paramref name="temps"/>.</summary>
    public static BatchPlace Make(string root, string run, string tier, string work, BatchTemp temps)
    {
        var name = Clean($"{(run.Length > 6 ? run[^6..] : run)}-{tier}-{work}");
        var place = new BatchPlace(name, Path.Combine(root, Clean(work)), temps.Next());
        BatchTemp.Make(place.Temp);
        System.IO.Directory.CreateDirectory(place.Reports);
        return place;
    }

    /// <summary><paramref name="arg"/> with <c>{batch}</c> and <c>{batch.dir}</c> filled.</summary>
    public string Fill(string arg) => arg.Replace("{batch.dir}", Directory, StringComparison.Ordinal).Replace("{batch}", Name, StringComparison.Ordinal);

    /// <summary>The tier's variables for this batch: its placeholders filled, and its own temporary directory and name.</summary>
    public Dictionary<string, string> Variables(IReadOnlyDictionary<string, string> tier)
    {
        var variables = tier.ToDictionary(v => v.Key, v => Fill(v.Value), StringComparer.Ordinal);
        variables["TMPDIR"] = Temp;
        variables["TMP"] = Temp;
        variables["TEMP"] = Temp;
        // NuGet keeps the locks of its package folder in the temporary directory; batches that restore at once must share them.
        if ((!variables.TryGetValue("NUGET_SCRATCH", out var scratch) || string.IsNullOrEmpty(scratch))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NUGET_SCRATCH"))
            && NuGetScratch() is { } shared)
            variables["NUGET_SCRATCH"] = shared;
        variables[NameVariable] = Name;
        variables[DirectoryVariable] = Directory;
        // The room is this run's to share out; a testwalk that a test starts must not wait for it as well.
        variables[RoomFile.Variable] = "";
        // Nor is it one the scheduler started again.
        variables[RoomFile.RestartVariable] = "";
        return variables;
    }

    /// <summary>
    /// What stands at the top of the batch's temporary directory now, for <see cref="Forget"/>; made again if a process of the batch
    /// removed it. Null when it cannot be read.
    /// </summary>
    public HashSet<string>? InTemp()
    {
        try
        {
            BatchTemp.Make(Temp);
            return [.. System.IO.Directory.EnumerateFileSystemEntries(Temp)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Removes what came into the temporary directory since <paramref name="before"/>: the leavings of a process that was stopped in
    /// the middle, which it must not find when it is run again. The reason when it could not.
    /// </summary>
    public string? Forget(HashSet<string>? before)
    {
        if (before is null || InTemp() is not { } now) return $"could not clear {Temp}: it cannot be read";
        try
        {
            foreach (var path in now.Where(p => !before.Contains(p)))
            {
                if (System.IO.Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is null) System.IO.Directory.Delete(path, recursive: true);
                else File.Delete(path);
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"could not clear {Temp}: {e.Message}";
        }
    }

    /// <summary>Removes the batch's directories; the reason when it could not (a file a process still holds, or one it may not remove).</summary>
    public string? Remove()
    {
        string?[] left = [Remove(Temp), Remove(Directory)];
        return left.Any(l => l is not null) ? string.Join("; ", left.OfType<string>()) : null;
    }

    private static string? Remove(string directory)
    {
        try
        {
            if (System.IO.Directory.Exists(directory)) System.IO.Directory.Delete(directory, recursive: true);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"could not remove {directory}: {e.Message}";
        }
    }

    private static string Clean(string text)
    {
        var clean = new StringBuilder(text.Length);
        foreach (var c in text.ToLowerInvariant()) clean.Append(char.IsAsciiLetterOrDigit(c) ? c : '-');
        return clean.ToString().Trim('-');
    }

    // NuGet's own default, so that a plain `dotnet restore` shares the locks too. On Linux, where /tmp is everybody's, NuGet makes that
    // folder its user's alone, but not one that NUGET_SCRATCH names. Null when it is another user's.
    private static string? NuGetScratch()
    {
        var path = Path.Combine(Path.GetTempPath(), OperatingSystem.IsLinux() ? "NuGetScratch" + Environment.UserName : "NuGetScratch");
        if (!OperatingSystem.IsLinux()) return path;
        try
        {
            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            System.IO.Directory.CreateDirectory(path, ownerOnly);
            File.SetUnixFileMode(path, ownerOnly);
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
