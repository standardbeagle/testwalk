namespace Testwalk.Tests;

/// <summary>
/// samples/cancel-race, the race example: the unit tests (the pause-point absence check among them) pass, every
/// interleaving the model names is forced through the real code and the stale saves fail, the documented one-line
/// fix passes, the unprotected model fails both checkers, and the docs quote the runs as they are. Needs docker and
/// statewalk's DriverKit and Seams packages (STATEWALK_FEED, until they are on nuget.org).
/// </summary>
[Trait("Tier", "Integration")]
public sealed class CancelRaceSampleTests
{
    private const string Tlc = "models  tlc tla/cancel_race.tla: 1 passed, 0 failed, 0 not checked (10 distinct states, no error)";
    private const string Red = "statewalk run race.kdl: 18 passed, 6 failed, 0 not checked";
    private const string Green = "statewalk run race.kdl: 24 passed, 0 failed, 0 not checked";
    private const string Path = "read on worker as sys → read on canceller as sys → save on canceller as sys → save on worker as sys";
    private const string Unprotected = "shortest path: init → read on worker → read on canceller → save on canceller → save on worker";

    /// <summary>
    /// statewalk's DriverKit and Seams packages are not on nuget.org yet, so the sample restores them from
    /// STATEWALK_FEED (CI's "statewalk's driver packages" step makes it). Without it the sample's build fails NU1101
    /// within seconds; this says so, rather than failing on a missing line of output.
    /// </summary>
    private static Dictionary<string, string> WithDriverPackages()
    {
        var env = ExampleSamples.Caches();
        Assert.True(env.TryGetValue("STATEWALK_FEED", out var feed) && Directory.Exists(feed),
            "STATEWALK_FEED names no folder of statewalk's DriverKit and Seams packages, which the sample needs until they are on " +
            "nuget.org: pack them from statewalk (dotnet pack src/Statewalk.DriverKit and src/Statewalk.Seams -o <folder>) and set it");
        return env;
    }

    [Fact]
    public async Task Each_stale_save_forced_through_the_real_code_writes_over_the_other_side()
    {
        using var sample = new SampleGround("cancel-race");
        ExampleSamples.ShareTlaTools(sample);

        var run = await sample.RunAsync([], WithDriverPackages(), minutes: 12);

        Assert.True(run.Exit == 1, run.ToString());
        Assert.Contains(run.Lines, l => l.StartsWith("unit  5 tests", StringComparison.Ordinal) && l.EndsWith("ok", StringComparison.Ordinal));
        Assert.Equal(Tlc, ExampleSamples.Line(run, "tlc tla/cancel_race.tla:"));
        Assert.Contains(run.Lines, l => l.Contains(Red, StringComparison.Ordinal));
        Assert.Equal(6, run.Of("fail").Length);
        Assert.All(run.Of("fail"), e => Assert.Matches(@"^state-mismatch: j1 expected (Cancelled, observed Completed|Completed, observed Cancelled)",
            e.GetProperty("message").GetString()));
        Assert.Contains(run.Of("fail"), e => e.GetProperty("test").GetString() == "run race.kdl > save worker: Stale -> Lost"
            && e.GetProperty("message").GetString()!.Contains(Path, StringComparison.Ordinal));
        foreach (var line in new[] { Tlc, Red, "FAIL models run race.kdl > save worker: Stale -> Lost" }) ExampleSamples.Quoted("cancel-race", line);
    }

    // The pause points make each interleaving exact, so how fast the machine is must change no verdict. Each side's
    // call starts a second late here, longer than any window a driver might wait on; the run is the same as above.
    [Fact]
    public async Task A_slow_machine_changes_no_verdict()
    {
        using var sample = new SampleGround("cancel-race");
        ExampleSamples.ShareTlaTools(sample);
        var env = WithDriverPackages();
        env["STATEWALK_SLOW_START_MS"] = "1000";

        var run = await sample.RunAsync([], env, minutes: 15);

        Assert.True(run.Exit == 1, run.ToString());
        Assert.Contains(run.Lines, l => l.Contains(Red, StringComparison.Ordinal));
        Assert.Equal(6, run.Of("fail").Length);
    }

    [Fact]
    public async Task The_documented_one_line_fix_makes_every_interleaving_pass()
    {
        using var sample = new SampleGround("cancel-race");
        ExampleSamples.ShareTlaTools(sample);
        ExampleSamples.Fix(sample, "Jobs/JobStore.cs", "            var stored = _rows[changed.Id];\n",
            "            var stored = _rows[changed.Id];\n            if (stored.Version != changed.Version) return false;\n");

        var run = await sample.RunAsync([], WithDriverPackages(), minutes: 12);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Contains(run.Lines, l => l.Contains(Green, StringComparison.Ordinal));
        ExampleSamples.Quoted("cancel-race", Green);
    }

    [Fact]
    public async Task Both_checkers_find_the_lost_write_in_the_unprotected_model()
    {
        using var sample = new SampleGround("cancel-race/unprotected");
        ExampleSamples.ShareTlaTools(sample);

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 1, run.ToString());
        Assert.Contains(run.Lines, l => l.Contains("statewalk check race.kdl: 0 passed, 1 failed", StringComparison.Ordinal));
        Assert.Contains(run.Of("fail"), e => e.GetProperty("test").GetString() == "tlc tla/cancel_race_unprotected.tla"
            && e.GetProperty("message").GetString()!.Contains("is violated, shortest trace of 5 states", StringComparison.Ordinal));
        ExampleSamples.Quoted("cancel-race", Unprotected);
    }

    [Fact]
    public async Task The_committed_diagrams_and_exports_are_the_ones_the_models_make()
    {
        using var sample = new SampleGround("cancel-race");
        sample.Write("testwalk.kdl", """
            tier "models" {
              statewalk "check" "race.kdl" "--out" "drawn"
              statewalk "check" "race-unprotected.kdl" "--out" "drawn-unprotected"
            }
            """);
        File.Copy(System.IO.Path.Combine(sample.Repo, "unprotected", "race.kdl"), System.IO.Path.Combine(sample.Repo, "race-unprotected.kdl"));

        var run = await sample.RunAsync([]);

        // The unprotected model fails its check; what matters here is what both checks wrote.
        Assert.Contains(run.Lines, l => l.Contains("statewalk check race.kdl: 1 passed", StringComparison.Ordinal));
        foreach (var (drawn, committed) in new[]
        {
            ("drawn/cancel_race.mmd", "race.mmd"), ("drawn/cancel_race.tla", "tla/cancel_race.tla"), ("drawn/cancel_race.cfg", "tla/cancel_race.cfg"),
            ("drawn-unprotected/cancel_race_unprotected.mmd", "unprotected/race.mmd"),
            ("drawn-unprotected/cancel_race_unprotected.tla", "unprotected/tla/cancel_race_unprotected.tla"),
            ("drawn-unprotected/cancel_race_unprotected.cfg", "unprotected/tla/cancel_race_unprotected.cfg"),
        })
        {
            var made = File.ReadAllText(System.IO.Path.Combine(sample.Repo, drawn));
            // The export names the model file it came from; the committed one came from unprotected/race.kdl.
            Assert.Equal(File.ReadAllText(System.IO.Path.Combine(sample.Repo, committed)), made.Replace("race-unprotected.kdl", "race.kdl", StringComparison.Ordinal));
        }
    }
}
