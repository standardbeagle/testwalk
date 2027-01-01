using System.IO.Compression;
using Microsoft.Extensions.Time.Testing;
using Testwalk.Config;
using Testwalk.Engine;
using Testwalk.Reports;

namespace Testwalk.Tests;

/// <summary>What a tier that failed wrote is still in the checkout after the teardown, and nothing that may not be there.</summary>
[Trait("Tier", "Integration")]
public sealed class KeptReportsTests
{
    private const string Value = "admin-0123456789abcdef";

    private static string[] Kept(RunnerGround ground, string tier = "unit")
    {
        var folder = Path.Combine(ground.Repo, ".testwalk", "failed", tier);
        return Directory.Exists(folder)
            ? [.. Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/')).Order(StringComparer.Ordinal)]
            : [];
    }

    private static RunnerGround Failing(string then)
    {
        var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        ground.Cases("unit", "a failed 0.01");
        ground.Write("then-unit.sh", then);
        return ground;
    }

    private static async Task<string> RunHolding(RunnerGround ground, string value)
    {
        var plan = TestPlanFile.Read(ground.Read(TestPlan.FileName));
        var lines = new StringWriter();
        await new TestRunner(new FakeTimeProvider(), lines, ScriptedPressure.Idle).RunAsync(
            new TestRunRequest(plan, plan.Tiers, [], ground.Repo, ground.Ledgers, null, [new RunSecret("admin.password", value)]), CancellationToken.None);
        return lines.ToString();
    }

    [Fact]
    public async Task A_failed_tier_s_reports_and_the_files_beside_them_outlive_the_teardown_and_its_line_names_them()
    {
        using var ground = Failing("""
            mkdir "$reports/shots"; echo pixels > "$reports/shots/a.png"
            echo '{"test":null,"method":"GET","path":"/","ms":1}' > "$TESTWALK_TEST_ROUTES"
            echo beside > "$reports/../server.log"; : > "$reports/../empty"
            ln -s "$PWD/tests.sh" "$reports/link"; ln -s "$PWD" "$reports/../linked"
            """);
        ground.CommitAll("kept-reports");

        var output = await ground.Run();

        Assert.Equal(1, output.Exit);
        Assert.False(Directory.Exists(ground.Read("reports-unit.txt").Trim()), "the run's own directory outlived it");
        Assert.Equal(["empty", "reports/results.xml", "reports/shots/a.png", "routes.jsonl", "server.log"], Kept(ground));
        Assert.Contains("<failure", ground.Read(".testwalk/failed/unit/reports/results.xml"));
        Assert.Contains(output.Stderr.Split('\n'), l => l.StartsWith("unit  ", StringComparison.Ordinal) && l.TrimEnd().EndsWith("fail  kept in .testwalk/failed/unit/", StringComparison.Ordinal));
        Assert.DoesNotContain(".testwalk", ground.Git("status", "--porcelain", "-uall"));
    }

    [Fact]
    public async Task A_passing_run_leaves_nothing_and_the_next_failed_run_replaces_the_folder()
    {
        using var ground = Failing("""echo one > "$reports/one.txt" """);
        ground.Cases("unit", "a passed 0.01");

        var passed = await ground.Run();
        Assert.Equal(0, passed.Exit);
        Assert.False(Directory.Exists(Path.Combine(ground.Repo, ".testwalk")));

        ground.Cases("unit", "a failed 0.01");
        await ground.Run();
        Assert.Equal(["reports/one.txt", "reports/results.xml"], Kept(ground));

        ground.Write("then-unit.sh", """echo two > "$reports/two.txt" """);
        await ground.Run();
        Assert.Equal(["reports/results.xml", "reports/two.txt"], Kept(ground));
        Assert.Equal(["unit"], Directory.GetDirectories(Path.Combine(ground.Repo, ".testwalk", "failed")).Select(Path.GetFileName));

        ground.Cases("unit", "a passed 0.01");
        Assert.DoesNotContain("kept in", (await ground.Run()).Stderr);
        Assert.Equal(["reports/results.xml", "reports/two.txt"], Kept(ground));
    }

    [Fact]
    public async Task A_file_that_holds_a_secret_or_cannot_be_searched_is_not_kept()
    {
        using var ground = Failing("""cp -r made/. "$reports/" """);
        ground.Write("made/deep/app.log", $"token {Value}");
        ground.Write("made/fine.txt", "fine");
        ground.Write("made/index.html", "<script>data:application/zip;base64,UEsDBA==</script>");
        ground.Write("made/broken.zip", "PK\u0003\u0004 and no more");
        Zip("trace.zip", new string('x', 100_000) + Value);
        Zip("clean.zip", "nothing");
        await using (var gzip = new GZipStream(File.Create(Path.Combine(ground.Repo, "made", "log.gz")), CompressionLevel.Optimal))
            await gzip.WriteAsync("x"u8.ToArray());

        var lines = await RunHolding(ground, Value);

        Assert.Equal(["reports/clean.zip", "reports/fine.txt", "reports/results.xml"], Kept(ground));
        Assert.Contains("kept in .testwalk/failed/unit/ (left out: 2 holding a secret, 3 that cannot be checked for secrets)", lines);
        Assert.DoesNotContain(Value, lines);

        void Zip(string name, string content)
        {
            using var zip = ZipFile.Open(Path.Combine(ground.Repo, "made", name), ZipArchiveMode.Create);
            using var entry = new StreamWriter(zip.CreateEntry("resources/a.json").Open());
            entry.Write(content);
        }
    }

    [Fact]
    public async Task A_file_over_the_limit_is_left_out_and_counted()
    {
        using var ground = Failing($"""dd if=/dev/null of="$reports/video.webm" bs=1 seek={KeptReports.MostBytes} 2>/dev/null; echo small > "$reports/small.txt" """);

        var output = await ground.Run();

        Assert.Equal(["reports/results.xml", "reports/small.txt"], Kept(ground));
        Assert.Contains("kept in .testwalk/failed/unit/ (left out: 1 over the limit of 100 MB)", output.Stderr);
    }

    [Fact]
    public void The_limit_is_the_folder_s_and_the_reports_come_first()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        ground.Write("out/reports/results.xml", new string('r', 600));
        ground.Write("out/a.txt", new string('a', 300));
        ground.Write("out/b.txt", new string('b', 301));
        var tier = Assert.Single(TestPlanFile.Read(ground.Read(TestPlan.FileName)).Tiers);

        var said = new KeptReports(new CredentialScan(new RunValues([])), ground.Repo, "run", 1000).Keep(tier, Path.Combine(ground.Repo, "out"), CancellationToken.None);

        Assert.Equal(["a.txt", "reports/results.xml"], Kept(ground));
        Assert.Equal("kept in .testwalk/failed/unit/ (left out: 1 over the limit of 0.001 MB)", said);
    }

    [Fact]
    public async Task A_stopped_run_keeps_nothing_of_the_tier_it_was_in()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        ground.Cases("unit", "a failed 0.01");
        ground.HoldTier("unit");
        using var stop = new CancellationTokenSource();
        var held = await ground.UntilHeld("unit", ground.RunUntil(stop.Token));

        await stop.CancelAsync();
        await held.Release();

        Assert.Empty(Kept(ground));
    }

    [Fact]
    public async Task A_batch_with_a_failure_keeps_its_own_reports_and_one_that_passed_does_not()
    {
        using var ground = RunnerGround.Create("tier \"unit\" {\n  driver-command \"python3\" \"driver.py\"\n}\n");
        ground.Write("driver.py", """
            import json, os, sys
            def send(o):
                sys.stdout.write(json.dumps(o) + "\n"); sys.stdout.flush()
            for line in sys.stdin:
                req = json.loads(line)
                op, rid = req["op"], req["id"]
                if op == "hello":
                    send({"id": rid, "op": "hello", "driver": "fake", "version": "1", "protocol": 1, "capabilities": ["list", "run", "parallel"]})
                elif op == "list":
                    send({"id": rid, "op": "list", "tests": [{"id": "good"}, {"id": "bad"}]})
                elif op == "run":
                    for i in req["ids"]:
                        with open(os.path.join(req["reports"], i + ".png"), "w") as f: f.write(i)
                        send({"id": rid, "op": "event", "test": i, "outcome": "fail" if i == "bad" else "pass", "seconds": 0.01, "message": i})
                    send({"id": rid, "op": "done", "exitCode": 0})
                elif op == "bye":
                    break
            """);

        var output = await ground.Run("--slots", "2");

        Assert.True(output.Exit == 1, output.ToString());
        var kept = Kept(ground);
        Assert.Contains("reports/testwalk-driver.xml", kept);
        // The batch's, and its retry's.
        Assert.Equal(2, kept.Count(f => f.EndsWith("/bad.png", StringComparison.Ordinal)));
        Assert.DoesNotContain(kept, f => f.EndsWith("/good.png", StringComparison.Ordinal));
        Assert.Equal(2, TestRun.TestsRun(TestReport.Junit, ground.Caller));
    }
}
