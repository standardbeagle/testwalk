using Testwalk.Models;

namespace Testwalk.Tests;

/// <summary>
/// What the example samples' tests share: the docs that quote a run (the sample's README and its page on the site),
/// and the environment that keeps a sample's run from fetching what the host already has.
/// </summary>
internal static class ExampleSamples
{
    /// <summary>The sample's README and its docs page, each of which quotes the run's lines word for word.</summary>
    public static IEnumerable<(string Path, string Text)> Docs(string sample)
    {
        foreach (var path in new[] { $"samples/{sample}/README.md", $"site/src/content/docs/examples/{sample}.mdx" })
            yield return (path, File.ReadAllText(RepoFiles.FullPath(path)));
    }

    /// <summary>Fails unless every doc that quotes the sample's run quotes <paramref name="line"/>.</summary>
    public static void Quoted(string sample, string line)
    {
        foreach (var (path, text) in Docs(sample))
            Assert.True(text.Contains(line, StringComparison.Ordinal), $"{path} does not quote the run's line:\n{line}");
    }

    /// <summary>The host's package and build caches, which the sample's own HOME would otherwise start without.</summary>
    public static Dictionary<string, string> Caches()
    {
        var home = Environment.GetEnvironmentVariable("HOME")!;
        var env = new Dictionary<string, string>
        {
            ["NUGET_PACKAGES"] = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } nuget ? nuget : Path.Combine(home, ".nuget", "packages"),
            ["GOCACHE"] = Environment.GetEnvironmentVariable("GOCACHE") is { Length: > 0 } go ? go : Path.Combine(home, ".cache", "go-build"),
            ["GOMODCACHE"] = Environment.GetEnvironmentVariable("GOMODCACHE") is { Length: > 0 } mod ? mod : Path.Combine(home, "go", "pkg", "mod"),
        };
        if (Environment.GetEnvironmentVariable("STATEWALK_FEED") is { Length: > 0 } feed) env["STATEWALK_FEED"] = feed;
        return env;
    }

    /// <summary>The TLC jar the host already fetched, copied into the sample's HOME so TLC is not downloaded again.</summary>
    public static void ShareTlaTools(SampleGround sample)
    {
        var real = TlcContainer.JarPath(Environment.GetEnvironmentVariable("HOME")!);
        if (!File.Exists(real)) return;
        var copy = TlcContainer.JarPath(sample.Home);
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(real, copy);
    }

    /// <summary>Applies the one-line fix the README documents, failing if the bug is not where the README says.</summary>
    public static void Fix(SampleGround sample, string file, string bug, string fix)
    {
        var text = File.ReadAllText(Path.Combine(sample.Repo, file));
        Assert.True(text.Contains(bug, StringComparison.Ordinal), $"{file} no longer holds the documented bug:\n{bug}");
        sample.Write(file, text.Replace(bug, fix, StringComparison.Ordinal));
    }

    /// <summary>The line of the run that contains <paramref name="part"/>, trimmed.</summary>
    public static string Line(SampleRun run, string part) =>
        run.Lines.FirstOrDefault(l => l.Contains(part, StringComparison.Ordinal))?.Trim()
        ?? throw new Xunit.Sdk.XunitException($"no line of the run contains '{part}':\n{run}");
}
