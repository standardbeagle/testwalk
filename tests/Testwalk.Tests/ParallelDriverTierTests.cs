using System.Text.Json;
using Testwalk.Config;
using Testwalk.Engine;
using Testwalk.Reports;

namespace Testwalk.Tests;

/// <summary>
/// A driver that announces <c>parallel</c>: each batch in a driver process of its own, in slots, each with its own
/// temporary directory and name; a batch whose driver dies, is killed or goes silent is voided and its tests requeued,
/// never failed; voids close together end the run as the infrastructure's.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class ParallelDriverTierTests
{
    // tests.json names each test's outcome: pass, fail, flaky (fails in the first process that runs it, passes in any other),
    // crash-once (the first driver to reach it exits mid-run), crash (every driver that reaches it exits), killed (the
    // driver says its tool was SIGKILLed before it got there), hang (it never answers); or, in `says`, everything it reports
    // of the test in its first run, its second and so on (`dies`: the driver exits there). Every run request appends a line to
    // runs.jsonl: its pid, its batch name, its TMPDIR, and the ids.
    private const string Driver = """
        import json, os, sys, time
        spec = json.load(open("tests.json"))
        def send(o):
            sys.stdout.write(json.dumps(o) + "\n"); sys.stdout.flush()
        def once(mark):
            if os.path.exists(mark): return False
            open(mark, "w").close(); return True
        for line in sys.stdin:
            req = json.loads(line)
            op, rid = req["op"], req["id"]
            if op == "hello":
                send({"id": rid, "op": "hello", "driver": "fake", "version": "1", "protocol": 1, "capabilities": ["list", "run", "parallel"]})
            elif op == "list":
                send({"id": rid, "op": "list", "tests": [{"id": t["id"], "group": t.get("group"), "repeats": t.get("repeats")} for t in spec["tests"]]})
            elif op == "run":
                tmp = os.environ.get("TMPDIR", "")
                open(os.path.join(tmp, "scratch"), "w").close()
                with open("runs.jsonl", "a") as f:
                    f.write(json.dumps({"pid": os.getpid(), "batch": os.environ.get("TESTWALK_BATCH"), "tmp": tmp, "ids": req["ids"]}) + "\n")
                void = None
                for i in req["ids"]:
                    t = next(t for t in spec["tests"] if t["id"] == i)
                    if "says" in t:
                        n = 0
                        while not once(f"said-{i}-{n}"): n += 1
                        for out in t["says"][min(n, len(t["says"]) - 1)]:
                            if out == "dies": sys.exit(9)
                            send({"id": rid, "op": "event", "test": i, "outcome": out, "seconds": 0.01, "message": out})
                        continue
                    out = t["outcome"]
                    if out == "flaky":
                        out = "fail" if once("flaky-" + i) else "pass"
                    if out == "crash-once":
                        if once("crashed-" + i): sys.exit(9)
                        out = "pass"
                    if out == "crash": sys.exit(9)
                    if out == "hang": time.sleep(3600)
                    if out == "killed":
                        void = "its tool was killed (exit 137)"; break
                    ev = {"id": rid, "op": "event", "test": i, "outcome": out, "seconds": t.get("seconds", 0.01)}
                    if out == "fail": ev["message"] = i + " broke"
                    send(ev)
                    if "also" in t: send({"id": rid, "op": "event", "test": t["also"], "outcome": "pass", "seconds": 0.01})
                if "cost" in spec: send({"id": rid, "op": "cost", "tests": req["ids"], **spec["cost"]})
                done = {"id": rid, "op": "done", "exitCode": 0}
                if void: done["void"] = void
                send(done)
            elif op == "bye":
                break
        """;

    private static RunnerGround Ground(string tests, string tierBody = "")
    {
        var ground = RunnerGround.Create($"tier \"unit\" {{\n  driver-command \"python3\" \"driver.py\"\n{tierBody}}}\n");
        ground.Write("driver.py", Driver);
        ground.Write("tests.json", tests);
        return ground;
    }

    private static JsonElement[] Runs(RunnerGround ground) =>
        [.. ground.Read("runs.jsonl").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement)];

    private static string Tests(params string[] outcomes) =>
        JsonSerializer.Serialize(new { tests = outcomes.Select((o, i) => new { id = $"t{i}", outcome = o }) });

    [Fact]
    public async Task Each_batch_runs_in_its_own_driver_with_its_own_temporary_directory_and_name_removed_after()
    {
        using var ground = Ground(Tests("pass", "pass", "pass", "pass"));

        var output = await ground.Run("--slots", "2");

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Contains("4 batches of about 20 s, 2 slots (2 configured)", output.Stderr);
        var runs = Runs(ground);
        Assert.Equal(4, runs.Length);
        Assert.Equal(4, runs.Select(r => r.GetProperty("pid").GetInt32()).Distinct().Count());
        Assert.Equal(4, runs.Select(r => r.GetProperty("batch").GetString()).Distinct().Count());
        Assert.All(runs, r => Assert.False(Directory.Exists(r.GetProperty("tmp").GetString()), "a batch's directory outlived it"));
        Assert.Equal(4, TestRun.TestsRun(TestReport.Junit, ground.Caller));
    }

    [Fact]
    public async Task A_busy_wait_for_tman_does_not_loosen_the_tier_s_time_lines()
    {
        using var ground = Ground(Tests("pass", "pass"), "  budget \"60s\"\n");
        ground.Tman = Path.Combine(ground.Root, "bin");
        Directory.CreateDirectory(ground.Tman);
        var (tman, admitted) = (Path.Combine(ground.Tman, "tman"), Path.Combine(ground.Root, "admitted"));
        File.WriteAllText(tman, $"#!/bin/sh\n[ \"$1\" = hold ] || exit 0\nsleep 2\n: > '{admitted}'\necho '{{\"event\":\"admitted\",\"id\":\"h1\"}}'\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tman, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // The host stalls while the run is in tman's line, and never after.
        var output = await ground.Run(TimeProvider.System, new LivePressure(() => TimeSpan.FromSeconds(File.Exists(admitted) ? 2 : 0)), "--slots", "2");

        Assert.True(output.Exit == 0, output.ToString());
        Assert.True(File.Exists(admitted), output.ToString());
        Assert.Contains("load 1.00 (stall 0%)", output.Stderr);
    }

    [Fact]
    public async Task The_terminal_counts_a_test_once_however_often_it_runs()
    {
        // b passes when it runs again; c's driver dies between its two reports, so c has not
        // finished until it ran again; and with a the driver reports a test nobody asked for.
        using var ground = Ground("""{"tests":[{"id":"a","outcome":"pass","also":"x"},{"id":"b","outcome":"flaky"},{"id":"c","repeats":true,"says":[["pass","dies"],["pass","pass"]]},{"id":"d","outcome":"pass"}]}""");
        var told = new ToldStatus();
        ground.Terminal = told;

        var output = await ground.Run("--slots", "1", "--no-schedule");

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Contains("VOID", output.Stderr);
        Assert.Equal(["0/4", "1/4", "2/4", "3/4", "4/4"], told.Counts("unit"));
    }

    [Fact]
    public async Task What_a_driver_says_a_batch_took_names_the_tests_that_wait_and_books_the_next_run()
    {
        using var ground = Ground("""{"cost":{"seconds":30,"processorSeconds":0.9,"memMb":200},"tests":[{"id":"a","group":"x/slow","outcome":"pass"},{"id":"b","group":"x/slow","outcome":"pass"}]}""",
            "  alone \"x/nobody\"\n");

        var first = await ground.Run("--slots", "2");
        var second = await ground.Run();

        Assert.True(first.Exit == 0, first.ToString());
        Assert.Contains("mostly waits  x/slow: 30 s, 3 % processor", first.Stderr);
        Assert.Contains("x/nobody", first.Stderr);
        Assert.True(second.Exit == 0, second.ToString());
        Assert.Contains("booked by measured use", second.Stderr);
        var history = (await ground.Run("history", "--json")).Json.GetProperty("tests").EnumerateArray().ToArray();
        Assert.Equal(2, history.Length);
        Assert.All(history, r => Assert.Equal((0.03, 200), (r.GetProperty("cores").GetDouble(), r.GetProperty("memMb").GetInt32())));
    }

    [Fact]
    public async Task A_flake_retry_runs_in_another_process_and_the_test_is_labelled_a_flake()
    {
        using var ground = Ground(Tests("pass", "flaky"));

        var output = await ground.Run("--slots", "2");

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal(["fail", "flake"], output.Events.Select(e => e.GetProperty("event").GetString()));
        var t1 = Runs(ground).Where(r => r.GetProperty("ids").EnumerateArray().Any(i => i.GetString() == "t1")).ToArray();
        Assert.Equal(2, t1.Length);
        Assert.NotEqual(t1[0].GetProperty("pid").GetInt32(), t1[1].GetProperty("pid").GetInt32());
    }

    [Fact]
    public async Task A_driver_that_dies_mid_batch_voids_it_and_its_unreported_tests_run_again_never_failed()
    {
        using var ground = Ground("""{"tests":[{"id":"a","outcome":"pass","group":"g"},{"id":"b","outcome":"crash-once","group":"g"},{"id":"c","outcome":"pass","group":"g"}]}""");

        var output = await ground.Run("--slots", "2");

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Empty(output.Events);
        Assert.Contains("VOID ", output.Stderr);
        Assert.Contains("2 tests requeued", output.Stderr);
        var runs = Runs(ground);
        Assert.Equal(["a b c", "b c"], runs.Select(r => string.Join(' ', r.GetProperty("ids").EnumerateArray().Select(i => i.GetString()))));
        Assert.Equal(3, TestRun.TestsRun(TestReport.Junit, ground.Caller));
    }

    [Fact]
    public async Task A_tool_killed_from_outside_voids_the_batch_rather_than_failing_its_tests()
    {
        using var ground = Ground(Tests("killed"));

        var output = await ground.Run("--slots", "1");

        Assert.Equal(CheckExitCodes.Unreadable, output.Exit);
        Assert.Empty(output.Events);
        Assert.Contains("its tool was killed (exit 137)", output.Stderr);
        Assert.Contains("given up", output.Json.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Batches_that_keep_dying_drain_the_box_and_end_the_run_as_the_infrastructure_s()
    {
        using var ground = Ground(Tests("crash", "crash", "crash", "pass", "pass", "pass"));

        var output = await ground.Run("--slots", "1");

        Assert.Equal(CheckExitCodes.Unreadable, output.Exit);
        Assert.Empty(output.Events);
        var reason = output.Json.GetProperty("reason").GetString()!;
        Assert.Contains("the infrastructure ended the run, not a test", reason);
        Assert.Contains("the box stopped taking batches", reason);
        Assert.Contains("the box takes no more batches", output.Stderr);
    }

    [Fact]
    public async Task A_real_failure_still_fails_the_run_when_the_infrastructure_also_broke()
    {
        using var ground = Ground(Tests("fail", "crash"), "  flake-retries 0\n");

        var output = await ground.Run("--slots", "1");

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        Assert.Equal("t0", Assert.Single(output.Events).GetProperty("test").GetString());
    }

    [Fact]
    public async Task A_batch_that_goes_silent_past_its_bound_is_voided()
    {
        using var ground = Ground(Tests("hang"), "  batch-stall \"3s\"\n");

        var output = await ground.Run("--slots", "1");

        Assert.Equal(CheckExitCodes.Unreadable, output.Exit);
        Assert.Contains("no test reported for 3 s (batch-stall)", output.Stderr);
        Assert.Empty(output.Events);
    }

    // One id reported more than once in a run, as a test built for two frameworks is: any failure wins, in any order.
    [Theory]
    [InlineData("""[["pass","fail"],["pass","fail"]]""", 1, CheckExitCodes.Fail, 2)]
    [InlineData("""[["fail","pass"],["fail","pass"]]""", 1, CheckExitCodes.Fail, 2)]
    [InlineData("""[["fail","pass"]]""", 0, CheckExitCodes.Fail, 1)]
    [InlineData("""[["pass","fail"],["pass","pass"]]""", 1, 0, 2)]
    // Its driver dies between the two: the first pass proves nothing, so it runs again, and what it says then counts.
    [InlineData("""[["pass","dies"],["pass","fail"]]""", 0, CheckExitCodes.Fail, 2)]
    [InlineData("""[["pass","dies"],["pass","pass"]]""", 0, 0, 2)]
    // A retry that dies half way is no retry yet.
    [InlineData("""[["fail"],["pass","dies"],["pass","fail"]]""", 1, CheckExitCodes.Fail, 3)]
    public async Task A_test_reported_twice_passes_only_when_every_report_does(string says, int retries, int exit, int runs)
    {
        using var ground = Ground($$"""{"tests":[{"id":"a","repeats":true,"says":{{says}}},{"id":"b","outcome":"pass"}]}""", $"  flake-retries {retries}\n");

        var output = await ground.Run("--slots", "2");

        Assert.True(output.Exit == exit, output.ToString());
        Assert.Equal(runs, Runs(ground).Count(r => r.GetProperty("ids").EnumerateArray().Any(i => i.GetString() == "a")));
    }

    [Fact]
    public async Task A_failure_before_its_driver_died_still_has_its_retry()
    {
        using var ground = Ground("""{"tests":[{"id":"a","says":[["fail"],["pass"]],"group":"g"},{"id":"b","outcome":"crash-once","group":"g"}]}""");

        var output = await ground.Run("--slots", "2");

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal(["fail", "flake"], output.Events.Select(e => e.GetProperty("event").GetString()));
    }

    [Fact]
    public async Task The_batch_placeholders_reach_the_driver_s_arguments_and_env()
    {
        using var ground = RunnerGround.Create("tier \"unit\" {\n  driver-command \"python3\" \"driver.py\" \"{batch}\"\n  env \"WHERE\" \"{batch.dir}/x\"\n}\n");
        ground.Write("driver.py", Driver.Replace("for line in sys.stdin:", "open('args.txt', 'a').write(sys.argv[1] + ' ' + os.environ['WHERE'] + ' ' + os.environ['TESTWALK_BATCH_DIR'] + '\\n')\nfor line in sys.stdin:"));
        ground.Write("tests.json", Tests("pass"));

        var output = await ground.Run("--slots", "1");

        Assert.True(output.Exit == 0, output.ToString());
        var lines = ground.Read("args.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);   // the lister, then the batch
        var batch = lines[1].Split(' ');
        Assert.EndsWith("-unit-b0", batch[0]);
        Assert.Equal(batch[2] + "/x", batch[1]);
    }

    private static void RecordScratch(RunnerGround ground) => ground.Write("driver.py", Driver.Replace("for line in sys.stdin:",
        """
        with open("seen.jsonl", "a") as _f:
            _f.write(json.dumps({"tmp": os.environ.get("TMPDIR", ""), "dir": os.environ.get("TESTWALK_BATCH_DIR", ""), "scratch": os.environ.get("NUGET_SCRATCH", "")}) + "\n")
        for line in sys.stdin:
        """));

    private static JsonElement[] Seen(RunnerGround ground) =>
        [.. ground.Read("seen.jsonl").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement)];

    [Fact]
    public async Task Parallel_batches_restoring_into_an_empty_package_folder_share_a_NuGet_lock()
    {
        var feed = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } p
            ? p : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        using var ground = RunnerGround.Create("tier \"unit\" {\n  driver-command \"python3\" \"driver.py\"\n  flake-retries 0\n}\n");
        var packages = Path.Combine(ground.Root, "packages");
        for (var r = 0; r < 2; r++) Directory.CreateDirectory(Path.Combine(packages, $"{r}"));
        ground.Write("NuGet.Config", $"<configuration><packageSources><clear /><add key=\"local\" value=\"{System.Security.SecurityElement.Escape(feed)}\" /></packageSources></configuration>\n");
        ground.Write("p.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
                <PackageReference Include="xunit" Version="2.9.3" />
                <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
              </ItemGroup>
            </Project>
            """);
        ground.Write("driver.py", $$"""
            import json, os, shutil, subprocess, sys, time
            pkgs = {{JsonSerializer.Serialize(packages)}}
            def send(o):
                sys.stdout.write(json.dumps(o) + "\n"); sys.stdout.flush()
            for line in sys.stdin:
                req = json.loads(line)
                op, rid = req["op"], req["id"]
                if op == "hello":
                    send({"id": rid, "op": "hello", "driver": "restore", "version": "1", "protocol": 1, "capabilities": ["list", "run", "parallel"]})
                elif op == "list":
                    send({"id": rid, "op": "list", "tests": [{"id": f"t{n}"} for n in range(4)]})
                elif op == "run":
                    for i in req["ids"]:
                        out, msg = "pass", ""
                        for r in range(2):
                            d = f"work/{r}/{i}"
                            os.makedirs(d, exist_ok=True)
                            shutil.copy("p.csproj", f"{d}/p.csproj")
                            open(f"ready-{r}-{i}", "w").close()
                            end = time.monotonic() + 15
                            while time.monotonic() < end and not os.path.exists("failed") and len([f for f in os.listdir(".") if f.startswith(f"ready-{r}-")]) < 4:
                                time.sleep(0.01)
                            if os.path.exists("failed"): break
                            res = subprocess.run(["dotnet", "restore", f"{d}/p.csproj", "--configfile", "NuGet.Config", "--nologo"],
                                capture_output=True, text=True, env=dict(os.environ, NUGET_PACKAGES=os.path.join(pkgs, str(r))))
                            if res.returncode != 0:
                                open("failed", "w").close()
                                out, msg = "fail", (res.stdout + res.stderr).strip()
                                break
                        ev = {"id": rid, "op": "event", "test": i, "outcome": out, "seconds": 0.1}
                        if msg: ev["message"] = msg
                        send(ev)
                    send({"id": rid, "op": "done", "exitCode": 0})
                elif op == "bye":
                    break
            """);

        var output = await ground.Run("--slots", "4");

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Empty(output.Events);
    }

    [Fact]
    public async Task Listing_and_batches_share_NuGet_s_default_scratch_directory()
    {
        using var ground = Ground(Tests("pass", "pass"));
        RecordScratch(ground);
        var hostTemp = Path.Combine(ground.Root, "host-tmp");
        Directory.CreateDirectory(hostTemp);
        var expected = Path.Combine(hostTemp, OperatingSystem.IsLinux() ? "NuGetScratch" + Environment.UserName : "NuGetScratch");

        await using var process = WorktrackProcess.Start("testwalk", ["--slots", "2"],
            new Dictionary<string, string>
            {
                ["HOME"] = ground.Home, ["TESTWALK_TMAN"] = "off", ["NUGET_SCRATCH"] = "",
                ["TMPDIR"] = hostTemp, ["TMP"] = hostTemp, ["TEMP"] = hostTemp,
            }, ground.Repo);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var exit = await process.Exited(deadline.Token);

        Assert.True(exit == 0, process.Tail());
        var seen = Seen(ground);
        Assert.Equal(3, seen.Length);   // the lister, then the two batches
        Assert.All(seen, s =>
        {
            var scratch = s.GetProperty("scratch").GetString()!;
            Assert.Equal(expected, scratch);
            Assert.False(scratch.StartsWith(s.GetProperty("tmp").GetString()!, StringComparison.Ordinal));
        });
        if (OperatingSystem.IsLinux())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(expected));
    }

    [Fact]
    public async Task A_tier_s_own_NUGET_SCRATCH_is_kept()
    {
        using var ground = Ground(Tests("pass"), "  env \"NUGET_SCRATCH\" \"{batch.dir}/own\"\n");
        RecordScratch(ground);

        var output = await ground.Run("--slots", "1");

        Assert.True(output.Exit == 0, output.ToString());
        var seen = Seen(ground);
        Assert.Equal(2, seen.Length);
        Assert.All(seen, s => Assert.Equal(s.GetProperty("dir").GetString() + "/own", s.GetProperty("scratch").GetString()));
    }

    [Fact]
    public async Task The_caller_s_NUGET_SCRATCH_is_kept()
    {
        using var ground = Ground(Tests("pass"));
        RecordScratch(ground);
        var callerScratch = Path.Combine(ground.Root, "caller-scratch");

        await using var process = WorktrackProcess.Start("testwalk", ["--slots", "1"],
            new Dictionary<string, string> { ["HOME"] = ground.Home, ["TESTWALK_TMAN"] = "off", ["NUGET_SCRATCH"] = callerScratch },
            ground.Repo);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var exit = await process.Exited(deadline.Token);

        Assert.True(exit == 0, process.Tail());
        var seen = Seen(ground);
        Assert.Equal(2, seen.Length);
        Assert.All(seen, s => Assert.Equal(callerScratch, s.GetProperty("scratch").GetString()));
    }
}
