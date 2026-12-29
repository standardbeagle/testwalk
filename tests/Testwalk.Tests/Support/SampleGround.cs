using System.Text.Json;

namespace Testwalk.Tests;

/// <summary>
/// One of the repository's sample projects (<c>samples/&lt;name&gt;</c>) copied to a directory of its own, with a
/// HOME of its own for the ledger and the history, run through the testwalk this test run built.
/// </summary>
public sealed class SampleGround : IDisposable
{
    private readonly DirectoryInfo _root;

    public SampleGround(string sample)
    {
        _root = Directory.CreateTempSubdirectory($"testwalk-sample-{sample.Replace('/', '-')}-");
        Repo = Path.Combine(_root.FullName, "repo");
        Home = Path.Combine(_root.FullName, "home");
        Directory.CreateDirectory(Home);
        var prefix = $"samples/{sample}/";
        foreach (var file in RepoFiles.Files.Where(f => f.StartsWith(prefix, StringComparison.Ordinal)))
        {
            var target = Path.Combine(Repo, file[prefix.Length..]);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(RepoFiles.FullPath(file), target);
        }
    }

    public string Repo { get; }

    public string Home { get; }

    /// <summary>
    /// A named-only tier whose run node gives <paramref name="model"/> a driver, for a test about something else that only checks
    /// the model: without one the check's tier fails (<see cref="Testwalk.Models.ModelDuty"/>).
    /// </summary>
    public static string DrivenElsewhere(string model) => $"\ntier \"drive\" {{\n  named-only\n  statewalk \"run\" \"{model}\" \"features\" \"--driver\" \"python3 driver.py\"\n}}\n";

    public void Write(string relative, string text) => File.WriteAllText(Path.Combine(Repo, relative), text);

    /// <summary>Runs git in the sample with a fixed identity, failing the test when git fails.</summary>
    public string Git(params string[] args)
    {
        var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = Repo, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var (name, value) in new Dictionary<string, string>
        {
            ["GIT_AUTHOR_NAME"] = "testwalk-test", ["GIT_AUTHOR_EMAIL"] = "test@testwalk.local",
            ["GIT_COMMITTER_NAME"] = "testwalk-test", ["GIT_COMMITTER_EMAIL"] = "test@testwalk.local",
        }) start.Environment[name] = value;
        foreach (var arg in new[] { "-c", "commit.gpgsign=false", "-c", "init.defaultBranch=main" }.Concat(args)) start.ArgumentList.Add(arg);
        using var git = System.Diagnostics.Process.Start(start)!;
        var stdout = git.StandardOutput.ReadToEndAsync();
        var stderr = git.StandardError.ReadToEnd();
        git.WaitForExit();
        if (git.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} exited {git.ExitCode}: {stderr}");
        return stdout.Result;
    }

    /// <summary>Runs <c>testwalk <paramref name="args"/></c> in the sample, waiting at most <paramref name="minutes"/>.</summary>
    public async Task<SampleRun> RunAsync(string[] args, Dictionary<string, string>? env = null, int minutes = 8)
    {
        // Its slots are its own: never a hold on the host's tman, nor the tman run the suite may be in.
        var environment = new Dictionary<string, string> { ["TESTWALK_TMAN"] = "off" };
        foreach (var (name, value) in env ?? []) environment[name] = value;
        environment["HOME"] = Home;
        await using var process = WorktrackProcess.Start("testwalk", args, environment, Repo);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(minutes));
        var exit = await process.Exited(deadline.Token);
        return new SampleRun(exit, process.Lines);
    }

    public void Dispose()
    {
        try { _root.Delete(recursive: true); }
        catch (IOException) { }
    }
}

/// <summary>A sample run: its exit, its lines (stdout and stderr together), its event lines and its result line.</summary>
public sealed record SampleRun(int Exit, IReadOnlyList<string> Lines)
{
    public JsonElement[] Events => [.. Lines.Where(l => l.StartsWith("{\"event\"", StringComparison.Ordinal) || l.Contains("\"schema\":\"testwalk.event/1\"", StringComparison.Ordinal))
        .Select(l => JsonDocument.Parse(l).RootElement)];

    public JsonElement Result => JsonDocument.Parse(Lines.Last(l => l.StartsWith("{\"check\"", StringComparison.Ordinal))).RootElement;

    public JsonElement[] Of(string kind) => [.. Events.Where(e => e.GetProperty("event").GetString() == kind)];

    public override string ToString() => $"exit {Exit}\n{string.Join('\n', Lines)}";
}
