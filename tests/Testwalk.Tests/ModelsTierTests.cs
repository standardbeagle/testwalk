using Testwalk.Engine;
using Testwalk.Models;

namespace Testwalk.Tests;

[Trait("Tier", "Unit")]
public sealed class ModelsPlanTests
{
    [Fact]
    public void A_models_tier_reads_its_statewalk_commands_in_order()
    {
        var plan = TestPlanFile.Read("""
            tier "models" {
              statewalk "check" "lamp.kdl"
              statewalk "tlc" "lamp.kdl"
              statewalk "run" "lamp.kdl" "features" "--driver" "python3 driver.py"
            }
            """);

        var tier = plan.Tiers.Single();
        Assert.Equal(["check", "tlc", "run"], tier.Models.Select(m => m.Command));
        Assert.Equal("lamp.kdl", tier.Models[2].Model);
        Assert.Equal(Testwalk.Config.TestReport.Junit, tier.Reports);
    }

    [Fact]
    public void A_models_tier_takes_slots_and_names_its_batch_in_its_nodes()
    {
        var plan = TestPlanFile.Read("""
            tier "models" {
              slots 3
              env "DB" "lamp-{batch}"
              statewalk "gen" "lamp.kdl" "--out" "{batch.dir}/features"
              statewalk "run" "lamp.kdl" "{batch.dir}/features" "--driver" "python3 driver.py"
            }
            """);

        var tier = plan.Tiers.Single();
        Assert.Equal(3, tier.Slots);
        Assert.Equal("{batch.dir}/features", tier.Models[1].Args[1]);
    }

    [Fact]
    public void Two_runs_of_one_model_on_two_adapters_are_two_tests()
    {
        var models = TestPlanFile.Read("""
            tier "models" {
              statewalk "run" "chat.kdl" "features" "--driver" "node driver.mjs" "--adapter" "claude"
              statewalk "run" "chat.kdl" "features" "--driver" "node driver.mjs" "--adapter" "acp"
            }
            """).Tiers.Single().Models;

        Assert.Equal(["run chat.kdl (adapter claude)", "run chat.kdl (adapter acp)"], models.Select(m => m.Id));
        Assert.Equal([models[1]], ModelsTier.Picked(models, ["run chat.kdl (adapter acp) > open: Shut -> Open"]));
    }

    [Fact]
    public void A_run_node_drives_every_level_one_binder_or_one_page()
    {
        var models = TestPlanFile.Read("""
            tier "models" {
              statewalk "run" "lamp.kdl" "--binders" "b.kdl"
              statewalk "run" "lamp.kdl" "--binders" "b.kdl" "--binder" "api"
              statewalk "run" "lamp.kdl" "--binders" "b.kdl" "--page" "wall" "--checkpoint" "c.json" "--build" "out"
            }
            """).Tiers.Single().Models;

        Assert.Equal([true, false, false], models.Select(m => m.EveryLevel));
        Assert.Equal([null, null, "wall"], models.Select(m => m.Page));
        Assert.Equal(["run lamp.kdl", "run lamp.kdl", "run lamp.kdl (page wall)"], models.Select(m => m.Id));
        Assert.Equal([true, false, false], models.Select(m => m.MayDrive("ui")));
        Assert.Equal([true, true, false], models.Select(m => m.MayDrive("api")));
        Assert.Equal([models[0]], ModelsTier.Picked(models[..1].Add(models[2]), ["run lamp.kdl > ui > turn_off l1: On -> Off"]));
    }

    [Theory]
    [InlineData("statewalk \"run\" \"lamp.kdl\" \"--driver\" \"x\" \"--page\" \"wall\"", "without --binder or --driver")]
    [InlineData("statewalk \"run\" \"lamp.kdl\" \"--binders\" \"b.kdl\" \"--binder\" \"ui\" \"--page\" \"wall\"", "without --binder or --driver")]
    [InlineData("statewalk \"run\" \"lamp.kdl\" \"--binders\" \"b.kdl\" \"--page\"", "needs the name of a page")]
    [InlineData("statewalk \"run\" \"lamp.kdl\" \"--binders\" \"b.kdl\" \"--checkpoint\" \"c.json\"", "is for one page")]
    [InlineData("statewalk \"check\" \"lamp.kdl\"\n  batch-target \"20s\"", "takes no `batch-target`")]
    [InlineData("statewalk \"lint\" \"lamp.kdl\"", "not a command a models tier runs")]
    [InlineData("statewalk \"run\" \"lamp.kdl\" \"features\"", "--driver")]
    [InlineData("statewalk \"run\" \"lamp.kdl\" \"features\" \"--binder\" \"api\"", "--binders")]
    [InlineData("statewalk \"run\" \"lamp.kdl\" \"features\" \"--binders\" \"b.kdl\" \"--binder\" \"api\" \"--driver\" \"x\"", "not both")]
    [InlineData("statewalk \"check\" \"lamp.kdl\"\n  run \"x\"", "takes no `run`")]
    public void A_models_tier_refuses_what_it_cannot_run(string body, string why)
    {
        var refused = Assert.Throws<TestPlanRefusedException>(() => TestPlanFile.Read($"tier \"models\" {{\n  {body}\n}}\n"));
        Assert.Contains(why, refused.Message);
    }
}

/// <summary>What `init models` writes is run as its last lines say, in a Python project: the way a new user goes.</summary>
[Trait("Tier", "Integration")]
public sealed class FirstModelTests
{
    [Fact]
    public async Task The_written_files_fail_until_the_driver_reaches_the_product()
    {
        using var sample = new SampleGround("models");
        File.Delete(Path.Combine(sample.Repo, "testwalk.kdl"));
        sample.Write("pyproject.toml", "");
        _ = ModelsInit.Init(sample.Repo, ["--name", "order"], docker: false).ToList();

        var unbound = await sample.RunAsync([]);
        Assert.True(unbound.Exit == Testwalk.Reports.CheckExitCodes.Fail, unbound.ToString());
        Assert.Contains(unbound.Lines, l => l.Contains("statewalk check models/order.kdl: 1 passed"));
        var undriven = unbound.Of("fail").Single();
        Assert.Equal("driven models/order.kdl", undriven.GetProperty("test").GetString());
        Assert.Contains("no application code ran", undriven.GetProperty("message").GetString());
        Assert.Contains("reset is not bound yet", undriven.GetProperty("message").GetString());

        // The bindings a user would write, against a product that is a dictionary.
        var driver = Path.Combine(sample.Repo, "models/driver/driver.py");
        var text = File.ReadAllText(driver);
        text = Bound(text, "return unsupported(\"reset is not bound yet", "return ok()");
        text = Bound(text, "return unsupported(\"observe is not bound yet", "return ok(ids[request[\"instance\"]])");
        text = Bound(text, "# \"create\": create,", "**dict.fromkeys([\"create\", \"publish\", \"unpublish\", \"archive\"], act),");
        text = text.Replace("ACTIONS = {", """
            MOVES = {("None", "create"): "Draft", ("Draft", "publish"): "Active", ("Active", "unpublish"): "Draft",
                     ("Draft", "archive"): "Archived", ("Active", "archive"): "Archived"}

            def act(request):
                to = MOVES.get((ids.get(request["instance"], "None"), request["action"])) if request["role"] == "owner" else None
                if to is None:
                    return refused("no")
                ids[request["instance"]] = to
                return done()

            ACTIONS = {
            """);
        File.WriteAllText(driver, text);

        var bound = await sample.RunAsync([]);
        Assert.True(bound.Exit == 0, bound.ToString());
        Assert.Contains(bound.Lines, l => l.Contains("statewalk run models/order.kdl: 88 passed, 0 failed, 0 not checked"));

        // The whole line that starts with what the skeleton has there.
        static string Bound(string text, string starts, string line)
        {
            var lines = text.Split('\n');
            var at = Array.FindIndex(lines, l => l.TrimStart().StartsWith(starts, StringComparison.Ordinal));
            Assert.True(at >= 0, $"the skeleton has no line that starts with: {starts}");
            lines[at] = lines[at][..^lines[at].TrimStart().Length] + line;
            return string.Join('\n', lines);
        }
    }

    [Fact]
    public async Task A_tlc_node_without_docker_says_so_and_how_to_go_on()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", "tier \"models\" {\n  statewalk \"tlc\" \"lamp.kdl\"\n  env \"PATH\" \"{repo}/no-tools\"\n}\n");

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == Testwalk.Reports.CheckExitCodes.Missing, run.ToString());
        var reason = run.Result.GetProperty("reason").GetString();
        Assert.Contains("'docker' is not on this host's PATH; https://docs.docker.com/get-docker/", reason);
        Assert.Contains("`statewalk check` explores the same states", reason);
    }
}

/// <summary>A statewalk node whose model is a glob over one directory: one node per model, as if each were written out.</summary>
[Trait("Tier", "Unit")]
public sealed class ModelGlobPlanTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("testwalk-glob-");

    public void Dispose() => _dir.Delete(recursive: true);

    private void Model(string relative)
    {
        var path = Path.Combine(_dir.FullName, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
    }

    private TestPlan Read(string body) => TestPlanFile.Read($"tier \"models\" {{\n{body}\n}}\n", _dir.FullName);

    [Fact]
    public void A_glob_stands_for_each_model_it_matches_in_ordinal_order_with_the_ids_of_written_out_nodes()
    {
        Model("models/b-lease.kdl");
        Model("models/a-mailbox.kdl");
        Model("models/README.md");
        Model("models/unprotected/a-mailbox.kdl");

        var tier = Read("""
              statewalk "check" "models/*.kdl"
              statewalk "gen" "models/*.kdl" "--out" "{reports}/features/{model}"
              statewalk "run" "models/*.kdl" "{reports}/features/{model}" "--driver" "dotnet Driver.dll"
            """).Tiers.Single();

        Assert.Equal(
            ["check models/a-mailbox.kdl", "check models/b-lease.kdl", "gen models/a-mailbox.kdl", "gen models/b-lease.kdl",
             "run models/a-mailbox.kdl", "run models/b-lease.kdl"],
            tier.Models.Select(m => m.Id));
        Assert.Equal(["models/a-mailbox.kdl", "--out", "{reports}/features/a-mailbox"], tier.Models[2].Args.AsEnumerable());
        Assert.Equal(["models/b-lease.kdl", "{reports}/features/b-lease", "--driver", "dotnet Driver.dll"], tier.Models[5].Args.AsEnumerable());
    }

    [Fact]
    public void Each_model_a_glob_matched_has_its_own_slot_for_its_files_beside_the_reports()
    {
        Model("models/a.kdl");
        Model("models/b.kdl");

        var tier = Read("""
              statewalk "check" "models/a.kdl"
              statewalk "check" "models/*.kdl"
            """).Tiers.Single();

        // Line 2 is the written-out node, line 3 the glob.
        Assert.Equal(["2", "3-a", "3-b"], tier.Models.Select(m => m.Slot));
    }

    [Fact]
    public void A_model_added_to_the_directory_is_run_without_an_edit_to_the_file()
    {
        Model("models/a.kdl");
        const string Body = """
              statewalk "check" "models/*.kdl"
            """;
        Assert.Single(Read(Body).Tiers.Single().Models);

        Model("models/b.kdl");
        Assert.Equal(["check models/a.kdl", "check models/b.kdl"], Read(Body).Tiers.Single().Models.Select(m => m.Id));
    }

    [Fact]
    public void A_selected_run_from_a_glob_brings_the_gen_that_writes_its_scenarios()
    {
        Model("models/a.kdl");
        Model("models/b.kdl");
        var tier = Read("""
              statewalk "gen" "models/*.kdl" "--out" "features/{model}"
              statewalk "run" "models/*.kdl" "features/{model}" "--driver" "d"
            """).Tiers.Single();

        var picked = Testwalk.Models.ModelsTier.Picked(tier.Models, ["run models/b.kdl"]);

        Assert.Equal(["gen models/b.kdl", "run models/b.kdl"], picked.Select(m => m.Id).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_model_placeholder_also_stands_in_a_node_with_one_model()
    {
        var check = Read("""
              statewalk "gen" "models/lamp.kdl" "--out" "features/{model}"
            """).Tiers.Single().Models.Single();

        Assert.Equal(["models/lamp.kdl", "--out", "features/lamp"], check.Args.AsEnumerable());
        Assert.Equal("2", check.Slot);
    }

    [Theory]
    [InlineData("statewalk \"check\" \"models/*.kdl\"", "matches no file in models")]
    [InlineData("statewalk \"check\" \"*/a.kdl\"", "in the file name only")]
    [InlineData("statewalk \"check\" \"models/{model}.kdl\"", "not in the model")]
    public void A_glob_that_cannot_stand_for_models_is_refused(string body, string why)
    {
        var refused = Assert.Throws<TestPlanRefusedException>(() => Read(body));
        Assert.Contains(why, refused.Message);
    }
}

/// <summary>A models tier end to end against samples/models (a lamp model and a Python statewalk driver), through the built tool.</summary>
[Trait("Tier", "Integration")]
public sealed class ModelsTierTests
{
    private const string Plan = """
        tier "models" {
          statewalk "check" "lamp.kdl"
          statewalk "run" "lamp.kdl" "features" "--driver" "python3 driver.py"
        }
        """;

    [Fact]
    public async Task A_sound_model_and_a_driver_that_agrees_pass_with_each_scenario_counted()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", Plan);

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Contains(run.Lines, l => l.Contains("statewalk check lamp.kdl: 1 passed"));
        Assert.Contains(run.Lines, l => l.Contains("statewalk run lamp.kdl: 6 passed, 0 failed"));
        Assert.Empty(run.Events);
    }

    [Fact]
    public async Task The_terminal_is_told_how_many_of_the_checks_have_ended()
    {
        using var ground = RunnerGround.Create("tier \"models\" {\n  kw \"check\" \"a.kw\"\n  kw \"check\" \"b.kw\"\n  kw \"check\" \"c.kw\"\n  slots 2\n  build \"chmod\" \"+x\" \"built-kw\"\n  env \"TESTWALK_KW\" \"{repo}/built-kw\"\n}\n");
        foreach (var model in new[] { "a", "b", "c" }) ground.Write($"{model}.kw", "");
        ground.Write("built-kw", "#!/bin/sh\nexit 0\n");
        var told = new ToldStatus();
        ground.Terminal = told;

        var output = await ground.Run();

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal(["0/3", "1/3", "2/3", "3/3"], told.Counts("models"));
    }

    [Fact]
    public async Task A_tiers_own_env_names_the_kw_it_runs()
    {
        using var sample = new SampleGround("models");
        sample.Write("app.kw", "");
        sample.Write("built-kw", "#!/bin/sh\nexit 0\n");
        sample.Write("testwalk.kdl", """
            tier "models" {
              build "chmod" "+x" "built-kw"
              env "TESTWALK_KW" "{repo}/built-kw"
              kw "check" "app.kw"
            }
            """);

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Contains(run.Lines, l => l.Contains("kw check app.kw: 1 passed"));
    }

    [Fact]
    public async Task A_product_that_disagrees_with_its_model_fails_each_scenario_as_it_is_found()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", Plan);

        var run = await sample.RunAsync([], new() { ["LAMP_BUG"] = "stuck" });

        Assert.True(run.Exit == 1, run.ToString());
        Assert.Equal("fail", run.Result.GetProperty("result").GetString());
        var failed = run.Of("fail");
        Assert.Equal(3, failed.Length);
        Assert.All(failed, e => Assert.StartsWith("run lamp.kdl > ", e.GetProperty("test").GetString()));
        Assert.All(failed, e => Assert.StartsWith("testwalk --tier models --select 'run lamp.kdl > ", e.GetProperty("repro").GetString()));
        Assert.Contains("state-mismatch", failed[0].GetProperty("message").GetString());
        // The failure line says what differed and how to get there, not only where it was noticed.
        Assert.All(failed, e => Assert.Contains("l1 expected Off, observed On", e.GetProperty("message").GetString()));
        Assert.All(failed, e => Assert.Contains("; path: turn_on on l1 as ann → turn_off on l1 as ann (", e.GetProperty("message").GetString()));
        Assert.Contains(run.Lines, l => l.StartsWith("FAIL models ", StringComparison.Ordinal) && l.Contains("l1 expected Off, observed On"));
    }

    [Fact]
    public async Task A_glob_runs_every_model_in_the_directory_as_written_out_nodes_would()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", """
            tier "models" {
              statewalk "check" "*.kdl"
              statewalk "run" "*.kdl" "features" "--driver" "python3 driver.py"
            }
            """);

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Contains(run.Lines, l => l.Contains("statewalk check lamp.kdl: 1 passed"));
        Assert.Contains(run.Lines, l => l.Contains("statewalk run lamp.kdl: 6 passed, 0 failed"));
        // The test file beside the models matches *.kdl, and is never taken for one.
        Assert.DoesNotContain(run.Lines, l => l.Contains("testwalk.kdl"));
    }

    [Fact]
    public async Task A_model_that_does_not_load_fails_the_tier_naming_why()
    {
        using var sample = new SampleGround("models");
        sample.Write("broken.kdl", "model \"broken\"\nmachine \"M\" {\n  state \"A\" initial=#true\n  action \"go\" { move from=\"A\" to=\"Nowhere\" }\n}\n");
        sample.Write("testwalk.kdl", "tier \"models\" {\n  statewalk \"check\" \"broken.kdl\"\n}\n");

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 1, run.ToString());
        Assert.Contains("statewalk refused the input", run.Of("fail").Single().GetProperty("message").GetString());
    }

    [Fact]
    public async Task Each_model_runs_as_a_batch_of_its_own_side_by_side_with_its_own_directory_and_name()
    {
        using var sample = new SampleGround("models");
        sample.Write("lamp2.kdl", File.ReadAllText(Path.Combine(sample.Repo, "lamp.kdl")));
        // The driver as statewalk starts it: what batch it ran in, then the sample's own driver.
        sample.Write("wrap.sh", "echo \"$TESTWALK_BATCH $TMPDIR $1\" >> batches.txt\nexec python3 driver.py\n");
        sample.Write("testwalk.kdl", """
            tier "models" {
              slots 2
              statewalk "run" "lamp.kdl" "features" "--driver" "sh wrap.sh {batch}"
              statewalk "run" "lamp2.kdl" "features" "--driver" "sh wrap.sh {batch}"
            }
            """);

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Contains(run.Lines, l => l.Contains("models  2 models, 2 slots (2 configured)"));
        Assert.Contains(run.Lines, l => l.Contains("statewalk run lamp.kdl: 6 passed, 0 failed"));
        Assert.Contains(run.Lines, l => l.Contains("statewalk run lamp2.kdl: 6 passed, 0 failed"));
        var batches = File.ReadAllLines(Path.Combine(sample.Repo, "batches.txt")).Distinct().Select(l => l.Split(' ')).ToArray();
        Assert.Equal(2, batches.Length);
        Assert.Equal(["m0", "m1"], batches.Select(b => b[0][^2..]).Order());
        Assert.All(batches, b => Assert.Equal(b[0], b[2]));
        Assert.All(batches, b => Assert.False(Directory.Exists(b[1]), "a batch's directory outlived it"));
    }

    /// <summary>The lamp model with an invariant that turning the lamp on breaks.</summary>
    private static void WriteBreakable(SampleGround sample) =>
        sample.Write("breakable.kdl", File.ReadAllText(Path.Combine(sample.Repo, "lamp.kdl")).Replace("\"lamp\"", "\"breakable\"")
            + "\ninvariant \"stays-dark\" \"count(Lamp, On) == 0\"\n");

    [Fact]
    public async Task A_check_that_expects_a_violation_passes_while_the_model_breaks_its_invariant()
    {
        using var sample = new SampleGround("models");
        WriteBreakable(sample);
        sample.Write("testwalk.kdl", """
            tier "any" {
              statewalk "check" "breakable.kdl" "--expect-violation"
            }
            tier "named" {
              statewalk "check" "breakable.kdl" "--expect-violation" "stays-dark"
            }
            """);

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Equal(2, run.Lines.Count(l => l.Contains("statewalk check breakable.kdl: 1 passed") && l.Contains("found as expected: invariant stays-dark is broken")));
        Assert.Empty(run.Events);
    }

    [Fact]
    public async Task A_check_that_expects_a_violation_fails_once_the_model_holds_or_breaks_another_invariant()
    {
        using var sample = new SampleGround("models");
        WriteBreakable(sample);
        sample.Write("testwalk.kdl", """
            tier "models" {
              statewalk "check" "lamp.kdl" "--expect-violation"
              statewalk "check" "breakable.kdl" "--expect-violation" "stays-lit"
            }
            """);

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 1, run.ToString());
        var failed = run.Of("fail").ToDictionary(e => e.GetProperty("test").GetString()!, e => e.GetProperty("message").GetString());
        Assert.Equal(2, failed.Count);
        Assert.Contains("no invariant is broken in lamp.kdl; the model holds", failed["check lamp.kdl"]);
        Assert.Contains("invariant stays-lit is not broken in breakable.kdl; found instead: invariant stays-dark", failed["check breakable.kdl"]);
        // statewalk alone passes a model that holds: only testwalk's line shows the failure again.
        Assert.Contains("testwalk --tier models --select 'check lamp.kdl'", run.Of("fail").Select(e => e.GetProperty("repro").GetString()));
    }

    /// <summary>What statewalk reports, by a stand-in that prints it: which reports count as the expected violation.</summary>
    [Theory]
    [InlineData("check", "", 1, """{"ok":false,"truncated":false,"violations":[{"kind":"deadlock","rule":"no-deadlock","path":[]}]}""", 1, "no invariant is broken")]
    [InlineData("check", "", 1, """{"ok":false,"truncated":true,"violations":[]}""", 1, "the exploration was truncated")]
    [InlineData("check", "", 2, """{"ok":false,"message":"no such state"}""", 1, "statewalk refused the input")]
    [InlineData("check", "", 3, """{"ok":false,"message":"broke"}""", 2, "faulted (exit 3)")]
    [InlineData("tlc", "day-cap", 1, """{"ok":false,"completed":true,"findings":[{"kind":"invariant","rule":"Inv_day_cap","trace":[]}]}""", 0, "found as expected: invariant Inv_day_cap is broken")]
    [InlineData("tlc", "day-cap", 1, """{"ok":false,"completed":true,"findings":[{"kind":"invariant","rule":"Inv_day_cap_2","trace":[]}]}""", 1, "invariant day-cap is not broken")]
    [InlineData("tlc", "", 1, """{"ok":false,"completed":true,"findings":[{"kind":"invariant","rule":"TypeOK","trace":[]}]}""", 1, "no invariant is broken")]
    [InlineData("tlc", "", 1, """{"ok":false,"completed":true,"findings":[{"kind":"deadlock","rule":"NoDeadlock","trace":[]}]}""", 1, "no invariant is broken")]
    [InlineData("tlc", "", 0, """{"ok":true,"completed":true,"findings":[]}""", 1, "the model holds")]
    public async Task Only_a_broken_invariant_is_the_expected_violation(string command, string invariant, int statewalkExit, string report, int exit, string says)
    {
        if (OperatingSystem.IsWindows()) return; // the stand-in is a shell script
        using var sample = new SampleGround("models");
        var bin = Path.Combine(sample.Home, "bin");
        Directory.CreateDirectory(bin);
        var statewalk = Path.Combine(bin, "statewalk");
        File.WriteAllText(statewalk, $"#!/bin/sh\ncase \"$*\" in *--expect-violation*) exit 2;; esac\necho '{report}'\nexit {statewalkExit}\n");
        File.SetUnixFileMode(statewalk, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.Copy(statewalk, Path.Combine(bin, "docker")); // looked for before TLC is started, and never run here
        sample.Write("testwalk.kdl", $"tier \"models\" {{\n  statewalk \"{command}\" \"lamp.kdl\" \"--expect-violation\"{(invariant.Length > 0 ? $" \"{invariant}\"" : "")}\n}}\n");

        var run = await sample.RunAsync([], new() { ["PATH"] = bin + ":" + Environment.GetEnvironmentVariable("PATH") });

        Assert.True(run.Exit == exit, run.ToString());
        Assert.Contains(run.Lines, l => l.Contains(says));
    }
}

/// <summary>One model at each level of an application, through the built tool: samples/models' lamp with a driver for each level.</summary>
[Trait("Tier", "Integration")]
public sealed class LevelledModelTests
{
    private const string Plan = "tier \"models\" {\n  statewalk \"check\" \"lamp.kdl\"\n  statewalk \"run\" \"lamp.kdl\" \"--binders\" \"binders.kdl\"\n}\n";
    private const string PagePlan = "tier \"page\" {\n  statewalk \"run\" \"lamp.kdl\" \"--binders\" \"binders.kdl\" \"--page\" \"wall\"\n}\n";

    /// <summary>The lamp at three levels; <paramref name="ui"/> is the driver of the topmost, null for none.</summary>
    private static SampleGround Lamp(string? ui, string plan = Plan)
    {
        var sample = new SampleGround("models");
        var model = File.ReadAllText(Path.Combine(sample.Repo, "lamp.kdl"));
        sample.Write("lamp.kdl", model.Replace("fixture \"dark-room\"", "fixture \"dark-room\"\nlevels \"classes\" \"api\" \"ui\"")
            + "\npage \"wall\" {\n  starts \"Lamp.Off\"\n  actions \"Lamp.*\"\n}\n");
        sample.Write("binders.kdl", string.Concat(new[] { ("classes", "python3 driver.py"), ("api", "python3 driver.py"), ("ui", ui) }.Where(b => b.Item2 is not null)
            .Select(b => $"binder \"{b.Item1}\" driver=\"{b.Item2}\" {{\n  performs \"Lamp.*\"\n  observes \"Lamp\"\n}}\n")));
        // The ui's lamp whose off button does nothing.
        sample.Write("stuck.py", "import os\nos.environ[\"LAMP_BUG\"] = \"stuck\"\nexec(open(\"driver.py\").read())\n");
        sample.Write("testwalk.kdl", plan);
        return sample;
    }

    private static System.Text.Json.JsonElement Model(SampleRun run) => run.Result.GetProperty("models").GetProperty("list")[0];

    [Fact]
    public async Task One_node_runs_every_level_and_counts_each()
    {
        using var sample = Lamp("python3 driver.py");

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Contains(run.Lines, l => l.Contains("statewalk run lamp.kdl: 16 passed, 0 failed, 0 not checked"));
        Assert.Contains("LEVELS models lamp.kdl: classes driven (6 judged), api driven (6 judged), ui driven (4 judged)", run.Lines);
        Assert.Equal(["classes", "api", "ui"], Model(run).GetProperty("levels").EnumerateArray().Select(l => l.GetProperty("level").GetString()));
        Assert.False(Model(run).TryGetProperty("firstFailedLevel", out _));
    }

    [Fact]
    public async Task A_fault_only_the_ui_has_fails_there_and_the_level_is_in_the_event_the_junit_and_the_repro()
    {
        using var sample = Lamp("python3 stuck.py");
        var reports = Path.Combine(sample.Home, "reports");
        Directory.CreateDirectory(reports);
        const string Id = "run lamp.kdl > ui > turn_off l1: On -> Off";

        var run = await sample.RunAsync([], new() { ["TESTWALK_TEST_REPORTS"] = reports });

        Assert.True(run.Exit == 1, run.ToString());
        var fail = run.Of("fail").Single();
        Assert.Equal(Id, fail.GetProperty("test").GetString());
        Assert.Equal($"testwalk --tier models --select '{Id}'", fail.GetProperty("repro").GetString());
        Assert.Contains("; path: turn_on on l1 as ann → turn_off on l1 as ann (", fail.GetProperty("message").GetString());
        Assert.Contains(run.Lines, l => l.StartsWith("LEVELS models lamp.kdl: ", StringComparison.Ordinal) && l.EndsWith("; the product first differs at ui", StringComparison.Ordinal));
        Assert.Equal("ui", Model(run).GetProperty("firstFailedLevel").GetString());
        var junit = System.Xml.Linq.XDocument.Load(Path.Combine(reports, "models-testwalk-models.xml"));
        Assert.Equal(Id, junit.Descendants("testcase").Single(c => c.Element("failure") is not null).Attribute("name")!.Value);

        // The repro finds its scenario again.
        var again = await sample.RunAsync(["--tier", "models", "--select", Id]);
        Assert.True(again.Exit == 1, again.ToString());
        Assert.Equal(Id, again.Of("fail").Single().GetProperty("test").GetString());
    }

    [Fact]
    public async Task A_level_without_a_driver_fails_and_a_driver_that_breaks_ends_only_its_level()
    {
        using var none = Lamp(null);
        using var broken = Lamp("python3 gone.py");

        var refused = await none.RunAsync([]);
        var faulted = await broken.RunAsync([]);

        Assert.True(refused.Exit == 1, refused.ToString());
        Assert.Contains("the model has to run at level 'ui', and no binder is at it", refused.Of("fail").Single().GetProperty("message").GetString());
        Assert.True(faulted.Exit == Testwalk.Reports.CheckExitCodes.Unreadable, faulted.ToString());
        Assert.Contains(faulted.Lines, l => l.StartsWith("NOT RUN models run lamp.kdl > ui > ", StringComparison.Ordinal));
        Assert.Contains(faulted.Lines, l => l.Contains("statewalk run lamp.kdl: 12 passed, 0 failed, 0 not checked, 1 not run"));
    }

    [Fact]
    public async Task One_page_is_walked_alone_and_the_model_still_owes_its_levels()
    {
        // The API and the page share one lamp, in a file. The page alone runs; the tier with every level is beside it.
        using var sample = Lamp("python3 shared.py", Plan + PagePlan);
        sample.Write("shared.py", File.ReadAllText(Path.Combine(sample.Repo, "driver.py"))
            .Replace("    rid, op = ", "    state = json.load(open(\"lamp.json\")) if os.path.exists(\"lamp.json\") else {}\n    rid, op = ")
            .Replace("def reply(o):\n", "def reply(o):\n    json.dump(state, open(\"lamp.json\", \"w\"))\n"));
        sample.Write("binders.kdl", File.ReadAllText(Path.Combine(sample.Repo, "binders.kdl")).Replace("driver.py", "shared.py"));

        var run = await sample.RunAsync(["--tier", "page"]);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Contains(run.Lines, l => l.Contains("statewalk run lamp.kdl: 4 passed, 0 failed"));
        Assert.Contains(run.Lines, l => l.StartsWith("UNDRIVEN page lamp.kdl: what drives it, in tier 'models'", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Lines, l => l.Contains("coverage: "));
    }

    /// <summary>statewalk by a stand-in that writes down its words and prints a report.</summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static async Task<(SampleRun Run, string Words)> StandIn(string version, int exit, string report, string node)
    {
        using var sample = new SampleGround("models");
        var bin = Path.Combine(sample.Home, "bin");
        Directory.CreateDirectory(bin);
        var statewalk = Path.Combine(bin, "statewalk");
        File.WriteAllText(statewalk, $"#!/bin/sh\n[ \"$1\" = --version ] && echo 'statewalk {version} (driver protocol 1)' && exit 0\necho \"$*\" >> \"$HOME/words\"\necho '{report}'\nexit {exit}\n");
        File.SetUnixFileMode(statewalk, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        sample.Write("testwalk.kdl", $"tier \"models\" {{\n  {node}\n}}\n");
        var run = await sample.RunAsync([], new() { ["PATH"] = bin + ":" + Environment.GetEnvironmentVariable("PATH") });
        return (run, File.ReadAllText(Path.Combine(sample.Home, "words")));
    }

    [Theory]
    [InlineData("\"--binders\" \"b.kdl\"")]
    [InlineData("\"--binders\" \"b.kdl\" \"--page\" \"wall\"")]
    public async Task An_older_statewalk_is_told_which_version_is_needed(string words)
    {
        if (OperatingSystem.IsWindows()) return; // the stand-in is a shell script
        const string Refusal = """{"schema":"statewalk.error/1","exitCode":2,"kind":"usage","message":"--binder NAME and --binders FILE go together"}""";
        var node = $"statewalk \"run\" \"lamp.kdl\" {words}";

        var (old, _) = await StandIn("1.9.0", 2, Refusal, node);
        var (current, _) = await StandIn("1.10.0", 2, Refusal, node);

        Assert.True(old.Exit == Testwalk.Reports.CheckExitCodes.Missing, old.ToString());
        Assert.Contains("this needs statewalk 1.10.0 or later", old.Result.GetProperty("reason").GetString());
        Assert.Contains("the one on PATH is 1.9.0", old.Result.GetProperty("reason").GetString());
        Assert.True(current.Exit == 1, current.ToString());
        Assert.Contains("statewalk refused the input", current.Of("fail")[0].GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_page_and_its_checkpoint_reach_statewalk_as_written_and_an_unfinished_page_fails()
    {
        if (OperatingSystem.IsWindows()) return; // the stand-in is a shell script
        const string Report = """{"kind":"application","scenarios":[],"page":{"name":"wall","level":"ui","outcome":"incomplete","message":"nothing could be checked on the page","rows":[{"status":"not_bindable","obligation":"Lamp.turn_on l1","note":"no start leads to it"}]}}""";

        var (run, words) = await StandIn("1.10.0", 1, Report, "statewalk \"run\" \"lamp.kdl\" \"--binders\" \"b.kdl\" \"--page\" \"wall\" \"--checkpoint\" \"wall.json\" \"--build\" \"out\"");

        Assert.Equal("run lamp.kdl --binders b.kdl --page wall --checkpoint wall.json --build out --json", words.Trim());
        Assert.True(run.Exit == 1, run.ToString());
        var fail = run.Of("fail").Single(e => e.GetProperty("test").GetString() == "run lamp.kdl (page wall)");
        Assert.Contains("the page was not walked through: nothing could be checked on the page", fail.GetProperty("message").GetString());
        Assert.Contains("NOT CHECKED models run lamp.kdl (page wall): Lamp.turn_on l1: no start leads to it", run.Lines);
    }
}
