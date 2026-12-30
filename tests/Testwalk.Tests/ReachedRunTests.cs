using System.Text.Json;
using Testwalk.Engine;
using Testwalk.Reports;
using Testwalk.Runs;
using Testwalk.Scheduling;

namespace Testwalk.Tests;

/// <summary>
/// <c>testwalk --reached</c> through the built tool: a project of two modules, <c>billing</c> using <c>rates</c>, with a driver tier, a
/// tier run whole when its <c>watch</c> matches, and a models tier, whose history a full run has filled.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class ReachedRunTests
{
    private const string Plan = """
        module "rates" {
          paths "src/rates/**"
          tests "tests/rates/**"
          models "models/rates.kdl"
        }
        module "billing" {
          paths "src/billing/**"
          tests "tests/billing/**"
          uses "rates"
          models "models/billing.kdl"
        }
        tier "unit" {
          driver-command "python3" "driver.py"
        }
        tier "lint" {
          run "sh" "tests.sh" "{reports}"
          reports "junit"
          watch "src/billing/**"
        }
        tier "models" {
          statewalk "check" "models/rates.kdl"
          statewalk "run" "models/rates.kdl" "features" "--driver" "x"
          statewalk "check" "models/billing.kdl"
          statewalk "run" "models/billing.kdl" "features" "--driver" "x"
          statewalk "check" "models/shared.kdl"
          statewalk "run" "models/shared.kdl" "features" "--driver" "x"
        }
        tier "e2e" {
          named-only
          driver-command "python3" "driver.py"
        }
        """;

    private const string Driver = """
        import json, sys
        TESTS = {"rates.a": "tests/rates/a.py", "rates.b": "tests/rates/b.py", "billing.a": "tests/billing/a.py", "shared.a": "tests/shared/a.py"}
        def send(o):
            sys.stdout.write(json.dumps(o) + "\n"); sys.stdout.flush()
        for line in sys.stdin:
            req = json.loads(line)
            op, rid = req["op"], req["id"]
            if op == "hello":
                send({"id": rid, "op": "hello", "driver": "fake", "version": "1", "protocol": 1, "capabilities": ["list", "run"]})
            elif op == "list":
                send({"id": rid, "op": "list", "tests": [{"id": i, "file": f} for i, f in TESTS.items()]})
            elif op == "run":
                with open("ran.log", "a") as f: f.writelines(i + "\n" for i in req["ids"])
                for i in req["ids"]: send({"id": rid, "op": "event", "test": i, "outcome": "pass", "seconds": 0.01})
                send({"id": rid, "op": "done", "exitCode": 0})
            elif op == "bye":
                break
        """;

    private const string Statewalk = """
        #!/bin/sh
        if [ "$1" = --version ]; then echo "statewalk 1.10.0 (driver protocol 1)"; exit; fi
        echo "$1 $2" >> ran.log
        if [ "$1" = run ]; then echo '{"kind":"application","scenarios":[{"name":"one","outcome":"pass"}]}'
        else echo '{"ok":true,"kind":"application"}'; fi
        """;

    private static readonly string[] RatesTests = ["rates.a", "rates.b"], BillingTests = ["billing.a"], SharedTests = ["shared.a"];

    private static string[] Model(string name) => [$"check models/{name}.kdl", $"run models/{name}.kdl"];

    private static readonly string[] All = [.. RatesTests, .. BillingTests, .. SharedTests, .. Model("rates"), .. Model("billing"), .. Model("shared")];

    /// <summary>The project, committed, with a statewalk of its own that passes and notes what it was asked.</summary>
    private static RunnerGround Ground()
    {
        var ground = RunnerGround.Create(Plan);
        ground.Write("driver.py", Driver);
        foreach (var name in new[] { "rates", "billing", "shared" }) ground.Write($"models/{name}.kdl", "");
        ground.Write("src/rates/rate.txt", "1");
        ground.Write("src/billing/bill.txt", "1");
        ground.Write("notes.md", "1");
        ground.Write(".gitignore", "*.log\nargv-*\nenv-*\npid-*\nreports-*\nledger-*.json\n");
        ground.Cases("lint", "tidy passed 0.1");
        var tools = Path.Combine(ground.Root, "tools");
        Directory.CreateDirectory(tools);
        var statewalk = Path.Combine(tools, "statewalk");
        File.WriteAllText(statewalk, Statewalk);
        if (OperatingSystem.IsWindows()) File.WriteAllText(statewalk + ".cmd", "@sh \"%~dp0/statewalk\" %*\r\n");
        else File.SetUnixFileMode(statewalk, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        ground.CommitAll("reached");
        return ground;
    }

    private static async Task<SampleRun> Run(RunnerGround ground, params string[] args)
    {
        File.Delete(Path.Combine(ground.Repo, "ran.log"));
        await using var process = WorktrackProcess.Start("testwalk", args, new Dictionary<string, string>
        {
            ["HOME"] = ground.Home,
            ["TESTWALK_TMAN"] = "off",
            [TestRun.ReportsVariable] = ground.Caller,
            ["PATH"] = Path.Combine(ground.Root, "tools") + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
        }, ground.Repo);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var run = new SampleRun(await process.Exited(deadline.Token), process.Lines);
        Assert.True(run.Exit == CheckExitCodes.Pass, run.ToString());
        return run;
    }

    /// <summary>The project once a full run has given every test a history.</summary>
    private static async Task<RunnerGround> Known()
    {
        var ground = Ground();
        await Run(ground);
        Ran(ground, All);
        return ground;
    }

    private static void Ran(RunnerGround ground, params string[] expected) =>
        Assert.Equal(expected.Order(StringComparer.Ordinal), ground.Read("ran.log").Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));

    private static JsonElement Summary(RunnerGround ground) => JsonDocument.Parse(File.ReadAllText(Path.Combine(ground.Caller, TestRun.SummaryFile))).RootElement;

    private static int Int(JsonElement of, params string[] path) => path.Aggregate(of, (e, name) => e.GetProperty(name)).GetInt32();

    private static string[] Disclosed(SampleRun run) => [.. run.Result.GetProperty("disclosed").EnumerateArray().Select(f => $"{f.GetProperty("path").GetString()}: {f.GetProperty("message").GetString()}")];

    [Fact]
    public async Task A_change_in_a_used_module_runs_its_tests_and_models_and_its_dependent_s_and_says_what_it_left_out()
    {
        using var ground = await Known();
        ground.Write("src/rates/rate.txt", "2");

        var run = await Run(ground, "--reached");

        Ran(ground, [.. RatesTests, .. BillingTests, .. Model("rates"), .. Model("billing")]);
        Assert.Contains("testwalk --reached: the change (1 files) reaches rates, billing", run.Lines);
        Assert.Contains(run.Lines, l => l.StartsWith("unit  3 tests  1 test left out", StringComparison.Ordinal));
        Assert.Contains(run.Lines, l => l.StartsWith("models  4 tests  1 model left out", StringComparison.Ordinal));
        Assert.Contains("lint  not run  the change matches none of its `watch` globs", run.Lines);
        Assert.Contains("e2e  not run  named-only, and not named with --tier", run.Lines);
        Assert.Contains(run.Lines, l => l.StartsWith("run ", StringComparison.Ordinal) && l.Contains("reached only: 1 test and 1 model left out"));

        var tests = run.Result.GetProperty("tests");
        Assert.Equal((3, 1), (Int(tests, "tiers", "unit", "passed"), Int(tests, "tiers", "unit", "leftOutTests")));
        Assert.Equal((4, 1), (Int(tests, "tiers", "models", "passed"), Int(tests, "tiers", "models", "leftOutModels")));
        Assert.Equal("the change matches none of its `watch` globs", tests.GetProperty("tiers").GetProperty("lint").GetProperty("notRun").GetString());
        Assert.Equal((1, 1), (Int(tests, "leftOutTests"), Int(tests, "leftOutModels")));
        Assert.Equal(["rates", "billing"], tests.GetProperty("reached").GetProperty("modules").EnumerateArray().Select(m => m.GetString()));
        Assert.False(tests.GetProperty("reached").TryGetProperty("everything", out _));
        Assert.Contains("unit: 3 tests ran; 1 test left out, which the change does not reach", Disclosed(run));

        var summary = Summary(ground);
        Assert.Equal((1, 1), (Int(summary, "reached", "leftOutTests"), Int(summary, "reached", "leftOutModels")));
        Assert.Equal(["lint", "e2e"], summary.GetProperty("reached").GetProperty("notRun").EnumerateArray().Select(t => t.GetProperty("tier").GetString()));
        Assert.Equal(1, Int(summary.GetProperty("tiers")[0], "leftOutTests"));
    }

    [Fact]
    public async Task A_change_in_the_dependent_runs_only_its_own_tests_and_models()
    {
        using var ground = await Known();
        ground.Write("src/billing/bill.txt", "2");

        var run = await Run(ground, "--reached");

        Ran(ground, [.. BillingTests, .. Model("billing")]);
        Assert.Contains(run.Lines, l => l.StartsWith("unit  1 tests  3 tests left out", StringComparison.Ordinal));
        Assert.Contains(run.Lines, l => l.StartsWith("models  2 tests  2 models left out", StringComparison.Ordinal));
        Assert.Contains(run.Lines, l => l.StartsWith("lint  1 tests  0 tests left out", StringComparison.Ordinal));
        Assert.Equal((3, 2), (Int(run.Result, "tests", "leftOutTests"), Int(run.Result, "tests", "leftOutModels")));
    }

    [Fact]
    public async Task A_model_s_own_file_reaches_its_module()
    {
        using var ground = await Known();
        ground.Write("models/billing.kdl", "// changed");

        await Run(ground, "--reached", "--tier", "models");

        Ran(ground, Model("billing"));
    }

    [Theory]
    [InlineData("notes.md", "notes.md belongs to no module")]
    [InlineData("worktrack-test.kdl", "worktrack-test.kdl is the test file")]
    public async Task A_file_no_module_answers_for_runs_everything_and_is_named(string file, string why)
    {
        using var ground = await Known();
        ground.Write("src/billing/bill.txt", "2");
        File.AppendAllText(Path.Combine(ground.Repo, file), "\n// changed\n");

        var run = await Run(ground, "--reached");

        Ran(ground, All);
        RanEverything(ground, run, why);
        Assert.Contains($"testwalk --reached: everything runs: {why}", run.Lines);
    }

    [Theory]
    [InlineData("no-such-ref")]
    [InlineData(null)]
    public async Task A_change_git_cannot_tell_runs_everything_and_says_why(string? baseRef)
    {
        using var ground = await Known();
        // A remote whose default branch is not here: what is committed may be part of the change.
        if (baseRef is null) ground.Git("remote", "add", "origin", "gone.git");

        var run = await Run(ground, baseRef is null ? ["--reached"] : ["--reached", "--base", baseRef]);

        Ran(ground, All);
        RanEverything(ground, run, "what changed cannot be told: ");
    }

    private static void RanEverything(RunnerGround ground, SampleRun run, string why)
    {
        Assert.StartsWith(why, run.Result.GetProperty("tests").GetProperty("reached").GetProperty("everything").GetString());
        Assert.StartsWith(why, Summary(ground).GetProperty("reached").GetProperty("everything").GetString());
        Assert.Equal((0, 0), (Int(run.Result, "tests", "leftOutTests"), Int(run.Result, "tests", "leftOutModels")));
        Assert.Contains(Disclosed(run), d => d.StartsWith($"reached: no test of the tiers that ran was left out: {why}", StringComparison.Ordinal));
        Assert.Contains(run.Lines, l => l.StartsWith("run ", StringComparison.Ordinal) && l.Contains($"reached: everything ({why}"));
    }

    [Fact]
    public async Task No_change_passes_with_nothing_run_and_says_so_and_a_first_run_runs_the_tests_nobody_knows()
    {
        using var ground = Ground();

        var first = await Run(ground, "--reached", "--tier", "unit");

        Ran(ground, [.. RatesTests, .. BillingTests, .. SharedTests]);
        Assert.Contains(first.Lines, l => l.Contains("unknown 4"));

        var idle = await Run(ground, "--reached");

        Assert.False(ground.Exists("ran.log"));
        Assert.Contains("testwalk --reached: the change (0 files) reaches no module", idle.Lines);
        Assert.Contains(idle.Lines, l => l.StartsWith("unit  0 tests  4 tests left out", StringComparison.Ordinal));
        Assert.Contains("models: not run: the change reaches none of its models (3)", Disclosed(idle));
        Assert.Equal((4, 3), (Int(idle.Result, "tests", "leftOutTests"), Int(idle.Result, "tests", "leftOutModels")));
    }

    [Fact]
    public async Task Its_check_in_BeagleTerm_shows_the_option_so_that_it_is_not_taken_for_a_full_run()
    {
        using var ground = Ground();
        var beagleterm = FakeBeagleTerm.In(ground);

        var run = await ground.Run("--reached", "--base", "HEAD", "--tier", "unit");

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Equal("testwalk --reached --base HEAD --tier unit", beagleterm.Records[0].GetProperty("command").GetString());
    }

    [Theory]
    [InlineData("fast", "fast", "--reached")]
    [InlineData("--select", "--reached", "--select", "rates.a")]
    [InlineData("--no-schedule", "--reached", "--no-schedule")]
    [InlineData("--no-history", "--reached", "--no-history")]
    [InlineData("--resume", "--reached", "--resume")]
    public async Task What_picks_or_keeps_tests_another_way_is_refused_beside_it(string clash, params string[] args)
    {
        using var ground = Ground();

        var run = await ground.Run(args);

        Assert.Equal(CheckExitCodes.Usage, run.Exit);
        Assert.Contains($"--reached does not go with {clash}", run.Stderr);
    }
}

/// <summary>What a change reaches when the test file is not at the repository's root, and of a models tier's nodes.</summary>
[Trait("Tier", "Integration")]
public sealed class ReachedModeTests
{
    private const string Plan = """
        module "rates" { paths "app/src/rates/**"; models "app/models/rates.kdl"; }
        tier "models" {
          statewalk "gen" "models/base.kdl" "--out" "out/base"
          statewalk "check" "models/base.kdl"
          statewalk "run" "{repo}/models/rates.kdl" "out/base" "--driver" "x"
        }
        tier "lint" { run "true"; reports "none"; watch "src/rates/*.cs"; }
        """;

    private static (string[] Runs, Reach Reach) Select(params string[] changed)
    {
        var plan = TestPlanFile.Read(Plan);
        var (tiers, reach) = ReachedMode.Select(plan, plan.Tiers, new Change([.. changed], "app/", null), Path.Combine(Path.GetTempPath(), "repo", "app"), null);
        return ([.. tiers.SelectMany(t => t.Models.IsEmpty ? [t.Name] : t.Models.Select(m => m.Id))], reach);
    }

    [Fact]
    public void Models_and_watched_files_are_found_under_the_test_file_s_directory_and_a_run_brings_its_gen()
    {
        var (runs, reach) = Select("app/src/rates/Rate.cs");

        Assert.Equal(["gen models/base.kdl", "run {repo}/models/rates.kdl", "lint"], runs);
        Assert.Equal((null, "rates"), (reach.Everything, Assert.Single(reach.Modules)));
    }

    [Fact]
    public void Of_several_files_in_no_module_the_first_is_named_and_the_others_counted()
    {
        var (runs, reach) = Select("app/src/rates/Rate.cs", "docs/a.md", "docs/b.md");

        Assert.Equal(4, runs.Length);
        Assert.Equal("docs/a.md belongs to no module, and 1 more", reach.Everything);
    }

    [Fact]
    public async Task A_new_file_outside_the_test_file_s_directory_is_part_of_the_change()
    {
        using var ground = RunnerGround.Create("");
        ground.Write("app/testwalk.kdl", "");
        ground.CommitAll("reached-subfolder");
        ground.Write("other/new.txt", "");
        ground.Write("app/here.txt", "");

        var change = await ChangeContext.ChangeAsync(Path.Combine(ground.Repo, "app"), null, CancellationToken.None);

        Assert.Equal("app/here.txt other/new.txt", string.Join(" ", change.Files));
        Assert.Equal(("app/", null, "here.txt"), (change.Prefix, change.Untold, Assert.Single(change.Local)));
    }
}
