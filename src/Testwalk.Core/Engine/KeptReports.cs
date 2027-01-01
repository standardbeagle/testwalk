using System.Globalization;
using System.IO.Enumeration;
using Testwalk.Config;
using Testwalk.Models;
using Testwalk.Reports;

namespace Testwalk.Engine;

/// <summary>
/// What a tier that did not pass wrote, kept in the checkout after the teardown, so that a stack or a screenshot needs no second run:
/// the files of the tier's directory (its reports, its route records, anything beside them) in <c>.testwalk/failed/&lt;tier&gt;/</c>, which
/// git ignores. The tier's next failed run replaces the folder by a rename; a run with nothing to keep leaves it as it is. A file that
/// <see cref="CredentialScan.Withholds"/> is left out, as is one over the limit, and the tier's line counts them. Links are not followed.
/// </summary>
public sealed class KeptReports(CredentialScan scan, string repo, string run, long most = KeptReports.MostBytes)
{
    /// <summary>The most one tier's folder holds.</summary>
    public const long MostBytes = 100_000_000;

    /// <summary>Where the folders are, relative to the repository.</summary>
    public const string Root = ModelsTier.CoverageRoot + "/failed";

    // A folder being made is beside the one it replaces; one this old was left by a run that was killed.
    private static readonly TimeSpan Abandoned = TimeSpan.FromHours(1);

    /// <summary>Keeps the files in <paramref name="directory"/>, <paramref name="tier"/>'s; what its line says of them, null when it wrote none or <paramref name="ct"/> stopped the run.</summary>
    public string? Keep(TestTier tier, string directory, CancellationToken ct)
    {
        var root = Path.Combine(repo, Root);
        // A tier's name holds no dot, so these are no tier's.
        var made = Path.Combine(root, $"{tier.Name}.new-{run}");
        try
        {
            var leftOut = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var files = Files(tier, directory, leftOut);
            if (files.Count > 0) IgnoreInGit();
            var (kept, bytes) = (0, 0L);
            foreach (var file in files)
            {
                if (ct.IsCancellationRequested) return null;
                var name = Path.GetRelativePath(directory, file.FullName);
                try
                {
                    if (file.Length > most - bytes) LeaveOut(leftOut, string.Create(CultureInfo.InvariantCulture, $"over the limit of {most / 1_000_000.0:0.######} MB"));
                    // An empty file is made, never opened: a pipe, which is as empty, would be waited on for ever.
                    else if (file.Length > 0 && scan.Withholds(name, file.FullName) is { } why) LeaveOut(leftOut, why);
                    else
                    {
                        bytes += Copy(file, Path.Combine(made, name));
                        kept++;
                    }
                }
                catch (Exception e) when (e is UnauthorizedAccessException or FileNotFoundException)
                {
                    LeaveOut(leftOut, "that could not be read");
                }
            }
            var without = leftOut.Count == 0 ? "" : $" (left out: {string.Join(", ", leftOut.Select(l => $"{l.Value} {l.Key}"))})";
            if (kept == 0) return without.Length == 0 ? null : $"no file kept{without}";
            Replace(root, tier.Name, made);
            return $"kept in {Root}/{tier.Name}/{without}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return scan.Redact($"its files were not kept: {e.Message}");
        }
        finally
        {
            Remove(made);
        }
    }

    // The reports and the route records first, then the rest from the smallest on, so that the limit costs the fewest files.
    private static List<FileInfo> Files(TestTier tier, string directory, SortedDictionary<string, int> leftOut)
    {
        var found = new List<FileInfo>();
        var unread = new Stack<DirectoryInfo>([new DirectoryInfo(directory)]);
        while (unread.TryPop(out var next))
        {
            try
            {
                foreach (var entry in next.GetFileSystemInfos())
                {
                    if (entry.LinkTarget is not null) continue;
                    if (entry is DirectoryInfo inner) unread.Push(inner);
                    else found.Add((FileInfo)entry);
                }
            }
            catch (UnauthorizedAccessException)
            {
                LeaveOut(leftOut, "that could not be read");
            }
        }
        var reports = Path.Combine(directory, "reports");
        return [.. found.OrderBy(f => IsReport(f) ? 0 : 1).ThenBy(f => f.Length).ThenBy(f => f.FullName, StringComparer.Ordinal)];

        bool IsReport(FileInfo file) =>
            file.DirectoryName == directory ? file.Name == RouteRecords.FileName
            : file.DirectoryName == reports && tier.Reports != TestReport.None && FileSystemName.MatchesSimpleExpression(TestReports.Pattern(tier.Reports), file.Name);
    }

    private static void LeaveOut(SortedDictionary<string, int> leftOut, string why) => leftOut[why] = leftOut.GetValueOrDefault(why) + 1;

    private static long Copy(FileInfo file, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        using var copy = new FileStream(to, FileMode.Create, FileAccess.Write);
        if (file.Length == 0) return 0;
        using var from = file.OpenRead();
        from.CopyTo(copy);
        return copy.Length;
    }

    // Before the first file is there, or a commit made meanwhile could take it.
    private void IgnoreInGit()
    {
        var ignore = Path.Combine(repo, ModelsTier.CoverageRoot, ".gitignore");
        Directory.CreateDirectory(Path.GetDirectoryName(ignore)!);
        if (!File.Exists(ignore)) File.WriteAllText(ignore, "*\n");
    }

    private void Replace(string root, string tier, string made)
    {
        foreach (var left in Directory.GetDirectories(root, $"{tier}.*"))
            if (left != made && DateTime.UtcNow - Directory.GetLastWriteTimeUtc(left) > Abandoned) Remove(left);
        var (place, old) = (Path.Combine(root, tier), Path.Combine(root, $"{tier}.old-{run}"));
        if (Directory.Exists(place)) Directory.Move(place, old);
        try
        {
            Directory.Move(made, place);
        }
        catch (IOException) when (Directory.Exists(old) && !Directory.Exists(place))
        {
            Directory.Move(old, place);
            throw;
        }
        Remove(old);
    }

    // What cannot be removed is no failure of the run: git ignores it, and a later run tries again.
    private static void Remove(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
