using System.Text.Json;
using Testwalk.Engine;
using Testwalk.Models;
using Testwalk.Reports;

namespace Testwalk.Tests;

/// <summary>What one model says about the application, from what its nodes showed.</summary>
[Trait("Tier", "Unit")]
public sealed class ModelDutyTests
{
    private static ModelVerdict? Judge(string plan, string model, string tool = ModelCheck.Statewalk, params (string Command, string Report)[] reports)
    {
        var tiers = TestPlanFile.Read(plan).Tiers;
        var evidence = new ModelEvidence();
        foreach (var (command, report) in reports)
            evidence.Read(tiers.SelectMany(t => t.Models).First(m => m.Command == command), JsonDocument.Parse(report).RootElement);
        return new ModelDuty(tiers, KnownUndriven.None, "/repo").Judge(model, tool, evidence);
    }

    private const string CheckOnly = "tier \"models\" { statewalk \"check\" \"m.kdl\"; }";
    private const string Run = "tier \"models\" { statewalk \"check\" \"m.kdl\"; statewalk \"run\" \"m.kdl\" \"f\" \"--driver\" \"d\"; }";

    private static string Scenarios(params string[] scenarios) => $$"""{"kind":"application","scenarios":[{{string.Join(',', scenarios)}}]}""";

    private const string Pass = """{"name":"a","outcome":"pass"}""";
    private const string Unbound = """{"name":"b","outcome":"not_checked","failure":{"kind":"unsupported","message":"the driver cannot perform archive on o1","action":{"machine":"Order","action":"archive"}}}""";

    [Fact]
    public void An_application_model_no_node_drives_fails_even_when_it_is_sound()
    {
        var verdict = Judge(CheckOnly, "m.kdl", reports: ("check", """{"ok":true,"kind":"application"}"""))!;

        Assert.Equal(ModelStanding.Undriven, verdict.Standing);
        Assert.Contains("no `statewalk \"run\"` node drives it", verdict.Failure);
    }

    [Fact]
    public void A_report_without_a_kind_is_an_application_model_and_the_failure_says_which_statewalk_tells()
    {
        var verdict = Judge(CheckOnly, "m.kdl", reports: ("check", """{"ok":true}"""))!;

        Assert.Equal(ModelStanding.Undriven, verdict.Standing);
        Assert.Contains("1.9.0 does", verdict.Failure);
    }

    [Fact]
    public void A_concept_model_never_fails_for_its_driver_and_never_counts_as_driven()
    {
        var alone = Judge(CheckOnly, "m.kdl", reports: ("check", """{"kind":"concept"}"""));
        var withAnAbstractDriver = Judge(Run, "m.kdl", reports: ("run", """{"kind":"concept","scenarios":[{"name":"a","outcome":"pass"}]}"""));

        Assert.Equal((ModelStanding.Concept, null), (alone!.Standing, alone.Failure));
        Assert.Equal((ModelStanding.Concept, null), (withAnAbstractDriver!.Standing, withAnAbstractDriver.Failure));
    }

    [Fact]
    public void A_scenario_that_passes_or_fails_drove_the_application_and_the_unbound_action_is_named()
    {
        var driven = Judge(Run, "m.kdl", reports: ("run", Scenarios(Pass, Unbound, Unbound)))!;

        Assert.Equal((ModelStanding.Driven, null), (driven.Standing, driven.Failure));
        Assert.Equal(["Order.archive"], driven.Unbound);
        Assert.Equal(ModelStanding.Driven, Judge(Run, "m.kdl", reports: ("run", Scenarios("""{"name":"a","outcome":"fail"}""")))!.Standing);
    }

    [Fact]
    public void A_driver_that_judged_nothing_fails_with_its_first_reason()
    {
        var verdict = Judge(Run, "m.kdl", reports: ("run", Scenarios(Unbound)))!;

        Assert.Equal(ModelStanding.Undriven, verdict.Standing);
        Assert.Contains("judged none of its scenarios (the driver cannot perform archive on o1)", verdict.Failure);
        Assert.Contains("Order.archive", ModelVerdict.Json([verdict])!.ToJsonString());
    }

    [Fact]
    public void A_model_another_tier_drives_is_undriven_here_and_does_not_fail()
    {
        var verdict = Judge(CheckOnly + "\ntier \"e2e\" { named-only; statewalk \"run\" \"./m.kdl\" \"f\" \"--driver\" \"d\"; }", "{repo}/m.kdl")!;

        Assert.Equal((ModelStanding.Undriven, null, "m.kdl"), (verdict.Standing, verdict.Failure, verdict.Model));
        Assert.Contains("tier 'e2e'", verdict.Why);
    }

    [Fact]
    public void A_driver_fault_is_not_held_against_the_model()
    {
        var verdict = Judge(Run, "m.kdl", reports: ("run", Scenarios("""{"name":"a","outcome":"error"}""")))!;

        Assert.Equal((ModelStanding.Undriven, null), (verdict.Standing, verdict.Failure));
    }

    private const string EveryLevel = "tier \"models\" { statewalk \"check\" \"m.kdl\"; statewalk \"run\" \"m.kdl\" \"--binders\" \"b.kdl\"; }";
    private const string Named = """{"kind":"application","levels":["classes","ui"]}""";

    private static string Ran(string ui, string scenarios, string? firstFailed = null) => $$"""
        {"kind":"application","firstFailedLevel":{{(firstFailed is null ? "null" : $"\"{firstFailed}\"")}},
         "levels":[{"level":"classes","outcome":"pass","rows":[]},{"level":"ui",{{ui}}}],
         "scenarios":[{"name":"a","outcome":"pass","level":"classes"}{{scenarios}}]}
        """;

    [Fact]
    public void A_model_is_driven_when_every_level_it_names_is_and_the_first_that_differs_is_named()
    {
        var verdict = Judge(EveryLevel, "m.kdl", reports: [("check", Named), ("run", Ran("\"outcome\":\"fail\"", """,{"name":"a","outcome":"fail","level":"ui"}""", "ui"))])!;

        Assert.Equal((ModelStanding.Driven, null, "ui"), (verdict.Standing, verdict.Failure, verdict.FirstFailedLevel));
        Assert.Equal([("classes", 1), ("ui", 1)], verdict.Levels.Select(l => (l.Level, l.Judged)));
        Assert.Contains("\"firstFailedLevel\":\"ui\"", ModelVerdict.Json([verdict])!.ToJsonString());
    }

    [Fact]
    public void A_level_with_nothing_judged_fails_the_model_though_another_level_was_driven_and_what_was_left_says_why()
    {
        const string Rows = """
            "outcome":"incomplete","message":"nothing could be checked here","rows":[
              {"status":"not_bindable","obligation":"Lamp.on by user","note":"the page has no button"},
              {"status":"not_checked","obligation":"Lamp.off by user","note":"the page has no button"},
              {"status":"checked","obligation":"x","note":null},{"status":"not_checked","obligation":"y","note":"the product disagreed here"}]
            """;
        var verdict = Judge(EveryLevel, "m.kdl", reports: ("run", Ran(Rows, """,{"name":"a","outcome":"not_checked","level":"ui"}""")))!;

        Assert.Equal(ModelStanding.Undriven, verdict.Standing);
        Assert.Contains("no application code ran for this application model at level ui", verdict.Failure);
        Assert.DoesNotContain("level classes", verdict.Failure);
        Assert.Equal(["Lamp.on by user and 1 more: the page has no button"], verdict.Levels[1].NotChecked.AsEnumerable());
    }

    [Fact]
    public void A_level_statewalk_calls_incomplete_fails_even_when_some_of_it_was_judged()
    {
        var verdict = Judge(EveryLevel, "m.kdl", reports: ("run", Ran("\"outcome\":\"incomplete\",\"message\":\"no run did 2 of what can be done here\"", """,{"name":"a","outcome":"pass","level":"ui"}""")))!;

        Assert.Equal((ModelStanding.Undriven, "level ui was not run through: no run did 2 of what can be done here"), (verdict.Standing, verdict.Failure));
    }

    [Fact]
    public void A_driver_fault_at_one_level_is_not_held_against_the_model()
    {
        var verdict = Judge(EveryLevel, "m.kdl", reports: ("run", Ran("\"outcome\":\"error\"", """,{"name":"level ui","outcome":"error","level":"ui"}""")))!;

        Assert.Equal((ModelStanding.Undriven, null), (verdict.Standing, verdict.Failure));
        Assert.Equal([ModelStanding.Driven, ModelStanding.Undriven], verdict.Levels.Select(l => l.Standing));
    }

    [Fact]
    public void A_level_no_node_runs_fails_and_one_another_tier_runs_does_not()
    {
        const string Classes = "tier \"models\" { statewalk \"check\" \"m.kdl\"; statewalk \"run\" \"m.kdl\" \"--binders\" \"b.kdl\" \"--binder\" \"classes\"; }";
        const string One = """{"levels":[{"level":"classes","outcome":"pass"}],"scenarios":[{"name":"a","outcome":"pass"}]}""";

        var alone = Judge(Classes, "m.kdl", reports: [("check", Named), ("run", One)])!;
        var elsewhere = Judge(Classes + "\ntier \"e2e\" { statewalk \"run\" \"m.kdl\" \"--binders\" \"b.kdl\" \"--binder\" \"ui\"; }", "m.kdl", reports: [("check", Named), ("run", One)])!;

        Assert.Contains("at level ui: no `statewalk \"run\"` node runs it there", alone.Failure);
        Assert.Null(elsewhere.Failure);
        Assert.Contains("level ui: what drives it, in tier 'e2e'", elsewhere.Why);
        Assert.Equal(ModelStanding.Driven, elsewhere.Levels[0].Standing);

        // The two tiers together drive the model.
        var other = ModelVerdict.AtLevels("m.kdl", [new("ui", ModelStanding.Driven, 3)]);
        var merged = ModelVerdict.Merge([elsewhere, other]).Single();
        Assert.Equal((ModelStanding.Driven, null, null), (merged.Standing, merged.Failure, merged.Why));
        Assert.Equal(["classes", "ui"], merged.Levels.Select(l => l.Level));
    }

    [Fact]
    public void A_run_of_one_page_drives_no_level()
    {
        const string Page = "tier \"models\" { statewalk \"run\" \"m.kdl\" \"--binders\" \"b.kdl\" \"--page\" \"mine\"; }";
        const string Report = """{"kind":"application","page":{"level":"ui","outcome":"pass"},"scenarios":[{"name":"a","outcome":"pass"}]}""";

        Assert.Contains("a run of one page counts for no level", Judge(Page, "m.kdl", reports: ("run", Report))!.Failure);
        var beside = Judge(Page + "\n" + EveryLevel.Replace("models", "all"), "m.kdl", reports: ("run", Report))!;
        Assert.Equal((ModelStanding.Undriven, null), (beside.Standing, beside.Failure));
        Assert.Contains("tier 'all'", beside.Why);
    }

    [Fact]
    public void A_hand_written_module_and_a_model_kept_broken_are_concepts_and_a_kw_app_is_no_model()
    {
        Assert.Equal(ModelStanding.Concept, Judge("tier \"m\" { tlc \"P.tla\"; }", "P.tla", ModelCheck.Tlc)!.Standing);
        Assert.Equal(ModelStanding.Concept, Judge("tier \"m\" { statewalk \"check\" \"m.kdl\" \"--expect-violation\"; }", "m.kdl")!.Standing);
        Assert.Equal(ModelStanding.Undriven, Judge("tier \"m\" { statewalk \"check\" \"m.kdl\" \"--expect-violation\"; statewalk \"tlc\" \"m.kdl\"; }", "m.kdl")!.Standing);
        Assert.Null(Judge("tier \"m\" { kw \"check\" \"a.kw\"; }", "a.kw", ModelCheck.Kw));
    }

    [Fact]
    public void A_run_counts_each_model_once_driven_when_any_tier_drove_it()
    {
        static ModelVerdict Of(string model, ModelStanding standing, params string[] unbound) =>
            new ModelVerdict(model, standing) { Unbound = [.. unbound] };

        var merged = ModelVerdict.Merge([
            Of("a", ModelStanding.Undriven), Of("a", ModelStanding.Driven, "O.x", "O.y"), Of("a", ModelStanding.Driven, "O.y"),
            Of("b", ModelStanding.Undriven), Of("c", ModelStanding.Concept),
        ]);

        Assert.Equal("1 driven, 1 undriven, 1 concept", ModelVerdict.Counts(merged));
        Assert.Equal(["O.y"], merged[0].Unbound);
    }

    [Theory]
    [InlineData("known-undriven \"*.kdl\"", "a glob would list models nobody has written yet")]
    [InlineData("known-undriven \"m.kdl\" \"./m.kdl\"", "given twice")]
    [InlineData("known-undriven \"gone.kdl\"", "take it off the list")]
    [InlineData("known-undriven", "needs a value")]
    public void A_list_entry_that_names_no_one_model_is_refused(string node, string why)
    {
        var refused = Assert.Throws<TestPlanRefusedException>(() => TestPlanFile.Read($"{node}\n{CheckOnly}\n"));
        Assert.Contains(why, refused.Message);
    }
}

/// <summary>The rule through the built tool, on samples/models: a new model fails, a listed one passes marked, the list only shrinks.</summary>
[Trait("Tier", "Integration")]
public sealed class UndrivenModelTests
{
    private const string CheckOnly = "tier \"models\" {\n  statewalk \"check\" \"*.kdl\"\n}\n";
    private const string Listed = "known-undriven \"lamp.kdl\"\n";

    private static SampleGround Committed(string plan)
    {
        var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", plan);
        sample.Git("init", "-q");
        Commit(sample);
        return sample;
    }

    private static void Commit(SampleGround sample)
    {
        sample.Git("add", "-A");
        sample.Git("commit", "-q", "-m", "x");
    }

    private static void AddModel(SampleGround sample, string name) =>
        sample.Write(name, File.ReadAllText(Path.Combine(sample.Repo, "lamp.kdl")));

    private static (int Driven, int Undriven, int Concept) Models(SampleRun run)
    {
        var models = run.Result.GetProperty("models");
        return (models.GetProperty("driven").GetInt32(), models.GetProperty("undriven").GetInt32(), models.GetProperty("concept").GetInt32());
    }

    [Theory]
    [InlineData]
    [InlineData("fast", "--all")]
    public async Task A_new_application_model_without_a_driver_fails_at_once(params string[] args)
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", CheckOnly);

        var run = await sample.RunAsync(args);

        Assert.True(run.Exit == 1, run.ToString());
        Assert.Contains(run.Lines, l => l.Contains("statewalk check lamp.kdl: 1 passed"));
        var fail = run.Of("fail").Single();
        Assert.Equal("driven lamp.kdl", fail.GetProperty("test").GetString());
        Assert.Contains("no application code ran", fail.GetProperty("message").GetString());
        Assert.Equal((0, 1, 0), Models(run));
    }

    [Fact]
    public async Task A_model_on_the_list_passes_with_its_mark()
    {
        using var sample = Committed(CheckOnly);
        // The first list: the model is from before it.
        sample.Write("testwalk.kdl", Listed + CheckOnly);

        var first = await sample.RunAsync([]);
        Commit(sample);
        var later = await sample.RunAsync([]);

        foreach (var run in new[] { first, later })
        {
            Assert.True(run.Exit == 0, run.ToString());
            Assert.Contains(run.Lines, l => l.StartsWith("UNDRIVEN models lamp.kdl: on known-undriven", StringComparison.Ordinal));
            Assert.Equal((0, 1, 0), Models(run));
            Assert.True(run.Result.GetProperty("models").GetProperty("list")[0].GetProperty("known").GetBoolean());
            Assert.Equal(1, run.Result.GetProperty("tests").GetProperty("skipped").GetInt32());
        }
    }

    [Fact]
    public async Task An_addition_to_the_list_fails()
    {
        using var sample = Committed(Listed + CheckOnly);
        sample.Git("update-ref", "refs/remotes/origin/main", "HEAD");
        AddModel(sample, "lamp2.kdl");
        sample.Write("testwalk.kdl", Listed + "known-undriven \"lamp2.kdl\"\n" + CheckOnly);
        Commit(sample); // committed on the branch: the comparison is with where it left main

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 1, run.ToString());
        var fail = run.Of("fail").Single();
        Assert.Equal("driven lamp2.kdl", fail.GetProperty("test").GetString());
        Assert.Contains("may only get shorter", fail.GetProperty("message").GetString());
    }

    [Fact]
    public async Task The_first_list_takes_no_new_model_and_an_emptied_list_does_not_start_again()
    {
        using var sample = Committed(CheckOnly);
        AddModel(sample, "lamp2.kdl");
        sample.Write("testwalk.kdl", Listed + "known-undriven \"lamp2.kdl\"\n" + CheckOnly);

        var first = await sample.RunAsync([]);
        Assert.True(first.Exit == 1, first.ToString());
        Assert.Equal("driven lamp2.kdl", first.Of("fail").Single().GetProperty("test").GetString());
        Assert.Contains("it is new", first.Of("fail").Single().GetProperty("message").GetString());

        File.Delete(Path.Combine(sample.Repo, "lamp2.kdl"));
        sample.Write("testwalk.kdl", Listed + CheckOnly);
        Commit(sample);
        sample.Write("testwalk.kdl", CheckOnly);
        Commit(sample);
        sample.Write("testwalk.kdl", Listed + CheckOnly);
        var again = await sample.RunAsync([]);
        Assert.True(again.Exit == 1, again.ToString());
        Assert.Contains("already emptied", again.Of("fail").Single().GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_listed_model_keeps_its_place_when_it_is_renamed()
    {
        using var sample = Committed(Listed + CheckOnly);
        sample.Git("mv", "lamp.kdl", "light.kdl");
        sample.Write("testwalk.kdl", "known-undriven \"light.kdl\"\n" + CheckOnly);

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 0, run.ToString());
    }

    [Fact]
    public async Task A_listed_model_that_is_driven_comes_off_the_list()
    {
        const string Driven = "tier \"models\" {\n  statewalk \"run\" \"lamp.kdl\" \"features\" \"--driver\" \"python3 driver.py\"\n}\n";
        using var sample = Committed(Listed + Driven);

        var run = await sample.RunAsync([]);
        Assert.True(run.Exit == 1, run.ToString());
        Assert.Contains("take it off known-undriven", run.Of("fail").Single().GetProperty("message").GetString());

        sample.Write("testwalk.kdl", Driven);
        var off = await sample.RunAsync([]);
        Assert.True(off.Exit == 0, off.ToString());
        Assert.Equal((1, 0, 0), Models(off));
    }

    [Fact]
    public async Task A_list_git_cannot_compare_is_unreadable_never_passed()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", Listed + CheckOnly);

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == CheckExitCodes.Unreadable, run.ToString());
        Assert.Contains("only got shorter cannot be told", run.Result.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_shallow_clone_without_its_base_says_what_to_fetch()
    {
        using var sample = Committed(Listed + CheckOnly);
        File.WriteAllText(Path.Combine(sample.Repo, ".git", "shallow"), sample.Git("rev-parse", "HEAD"));

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == CheckExitCodes.Unreadable, run.ToString());
        Assert.Contains("fetch-depth: 0", run.Result.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_run_counts_driven_undriven_and_concept_models_apart()
    {
        if (OperatingSystem.IsWindows()) return; // the stand-in is a shell script
        using var sample = Committed(CheckOnly);
        // A statewalk that says each model's kind, as 1.9.0 does; the pinned one may be older.
        var bin = Path.Combine(sample.Home, "bin");
        Directory.CreateDirectory(bin);
        var statewalk = Path.Combine(bin, "statewalk");
        File.WriteAllText(statewalk, """
            #!/bin/sh
            kind=application
            case "$2" in idea*) kind=concept;; esac
            scenarios='{"name":"on","outcome":"pass"},{"name":"dim","outcome":"not_checked","failure":{"kind":"unsupported","message":"no dimmer","action":{"machine":"Lamp","action":"dim"}}}'
            echo "{\"ok\":true,\"kind\":\"$kind\",\"violations\":[],\"scenarios\":[$scenarios]}"
            """.Replace("\r", ""));
        File.SetUnixFileMode(statewalk, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        AddModel(sample, "idea.kdl");
        AddModel(sample, "old.kdl");
        Commit(sample);
        sample.Write("testwalk.kdl", "known-undriven \"old.kdl\"\n" + CheckOnly
            + "tier \"drive\" {\n  statewalk \"run\" \"lamp.kdl\" \"features\" \"--driver\" \"d\"\n}\n");

        var run = await sample.RunAsync([], new() { ["PATH"] = bin + ":" + Environment.GetEnvironmentVariable("PATH") });

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Contains("models: 1 driven, 1 undriven, 1 concept", run.Lines);
        Assert.Equal((1, 1, 1), Models(run));
        Assert.Contains("UNBOUND drive lamp.kdl: its driver has no binding for Lamp.dim", run.Lines);
        var lamp = run.Result.GetProperty("models").GetProperty("list").EnumerateArray().Single(m => m.GetProperty("model").GetString() == "lamp.kdl");
        Assert.Equal("Lamp.dim", lamp.GetProperty("unbound")[0].GetString());
    }
}
