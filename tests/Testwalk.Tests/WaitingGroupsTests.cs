using System.Diagnostics;
using System.Globalization;
using Testwalk.Scheduling;

namespace Testwalk.Tests;

/// <summary>
/// Groups that mostly wait run beside others, by what their last run used: a Go module of six packages that sleep and three that
/// compute, on two cores. Its processor time and memory are only measured on Linux.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class WaitingGroupsTests
{
    private const int Sleep = 20, Cores = 2;

    // Each test notes when it began and ended.
    private const string Package = """
        package {0}

        import (
        	"fmt"
        	"os"
        	"testing"
        	"time"
        )

        func TestWork(t *testing.T) {{
        	from := time.Now()
        	{1}
        	line := fmt.Sprintf("{0} %d %d\n", from.UnixMilli(), time.Now().UnixMilli())
        	if err := os.WriteFile(os.Getenv("NOTES")+"/{0}", []byte(line), 0o600); err != nil {{
        		t.Fatal(err)
        	}}
        }}
        """;

    [Fact]
    public async Task Sleeping_packages_overlap_and_computing_ones_stay_within_the_cores()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var sample = new SampleGround("a-module-of-its-own");
        Directory.CreateDirectory(sample.Repo);
        sample.Write("go.mod", "module example.com/waits\n\ngo 1.24\n");
        string[] sleeping = [.. Enumerable.Range(1, 6).Select(i => $"sleeps{i}")], computing = [.. Enumerable.Range(1, 3).Select(i => $"computes{i}")];
        foreach (var name in sleeping) Add(name, $"time.Sleep({Sleep} * time.Second)");
        foreach (var name in computing) Add(name, "for time.Since(from) < 3*time.Second {\n\t}");
        sample.Write("testwalk.kdl", "tier \"unit\" {\n  driver \"go\" \"./...\"\n}\n");
        var notes = Directory.CreateDirectory(Path.Combine(sample.Home, "notes")).FullName;
        var env = new Dictionary<string, string> { ["NOTES"] = notes, ["DOTNET_PROCESSOR_COUNT"] = $"{Cores}", ["TESTWALK_TMAN"] = "off", ["TMAN_RUN_ID"] = "" };

        // Nothing is measured yet, so this run is told how many to run at once.
        var first = await sample.RunAsync(["--slots", "9"], env);
        Assert.True(first.Exit == 0, first.ToString());
        Assert.Contains(first.Lines, l => l.Contains("mostly waits  example.com/waits/sleeps") && l.Contains("% processor"));

        var clock = Stopwatch.StartNew();
        var second = await sample.RunAsync([], env);
        clock.Stop();

        Assert.True(second.Exit == 0, second.ToString());
        Assert.Contains(second.Lines, l => l.Contains("booked by measured use within 2 cores"));
        Assert.Contains(second.Lines, l => l.Contains($"of {Cores} cores"));
        var ran = Directory.GetFiles(notes).Select(f => File.ReadAllText(f).Split(' ', 3)).ToDictionary(p => p[0],
            p => (From: long.Parse(p[1], CultureInfo.InvariantCulture), To: long.Parse(p[2], CultureInfo.InvariantCulture)));
        // In turn it is 129 s of tests. Its longest group is 20 s and its processor time about 9 s on 2 cores: the rest is listing and starting go.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2.5 * Sleep), $"{clock.Elapsed.TotalSeconds:0} s\n{second}");
        Assert.True(AtOnce(sleeping) >= 4, second.ToString());
        Assert.True(AtOnce(computing) <= Cores, second.ToString());

        void Add(string name, string work)
        {
            Directory.CreateDirectory(Path.Combine(sample.Repo, name));
            sample.Write($"{name}/{name}_test.go", string.Format(CultureInfo.InvariantCulture, Package, name, work));
        }

        int AtOnce(string[] names) => names.Max(n => names.Count(o => ran[o].From <= ran[n].From && ran[n].From < ran[o].To));
    }

    [Fact]
    public void What_a_group_is_booked_with_rises_at_once_and_falls_by_half()
    {
        var history = TestHistory.Empty;
        double? After(double processorSeconds, double stall = 0)
        {
            history.Observe(new TestObservation("unit", "a", null, 'P', 1) { Cost = new(["a"], 10, processorSeconds, 200, stall) }, DateTimeOffset.UnixEpoch);
            return history.Find("unit", "a")!.Cores;
        }

        Assert.Equal(1, After(10));
        Assert.Equal(0.6, After(2)!.Value, 3);
        Assert.Equal(3, After(30));
        // On a host that was short of processors half the time, it would have used twice as many.
        Assert.Equal(4, After(20, stall: 0.5));
        // A run that measured nothing takes nothing back.
        history.Observe(new TestObservation("unit", "a", null, 'P', 1), DateTimeOffset.UnixEpoch);
        Assert.Equal(4, history.Find("unit", "a")!.Cores);
        Assert.Equal(200, history.Find("unit", "a")!.MemMb);
    }
}
