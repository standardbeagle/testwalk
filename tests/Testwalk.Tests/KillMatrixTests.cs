using System.Text.Json;
using Testwalk.Ranking;
using Testwalk.Reports;

namespace Testwalk.Tests;

[Trait("Tier", "Unit")]
public sealed class KillMatrixTests
{
    // "a:0.5 b! c?" is a run where a passed in half a second, b failed and c was skipped.
    private static Dictionary<string, SeenTest> Run(string tests) => tests.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t =>
    {
        var parts = t.Split(':');
        double? seconds = parts.Length > 1 ? double.Parse(parts[1]) : null;
        return (Name: parts[0].TrimEnd('!', '?'), Test: new SeenTest(parts[0][^1] switch { '!' => Seen.Failed, '?' => Seen.Unknown, _ => Seen.Passed }, seconds));
    }).ToDictionary(t => t.Name, t => t.Test);

    private static KillMatrix Matrix(string without, params (string Fault, string Tests)[] with) =>
        new([Run(without)], with.Select(w => new FaultRun(w.Fault, Run(w.Tests))));

    private static string[] Order(KillMatrix matrix) => [.. matrix.Rank().Select(r => $"{r.Name} {r.Standing}")];

    [Fact]
    public void Tests_that_alone_catch_a_fault_come_first_then_the_most_new_faults_per_second()
    {
        // slow and quick both catch f2 and f3; quick does it in less time, so slow has nothing left to add.
        var matrix = Matrix("only:9 slow:2 quick:0.1 idle:0.1",
            ("f1", "only! slow quick idle"), ("f2", "only slow! quick! idle"), ("f3", "only slow! quick! idle"));

        Assert.Equal(["only Alone", "quick Adds", "slow Covered", "idle Nothing"], Order(matrix));
        var quick = matrix.Rank()[1];
        Assert.Equal(["f2", "f3"], quick.Added.ToArray());
        Assert.Empty(quick.Alone);
        Assert.Equal(["f1"], matrix.Rank()[0].Alone.ToArray());
    }

    [Fact]
    public void What_a_test_adds_is_counted_against_the_tests_already_taken()
    {
        // At first near adds three faults a second and far two and a half. Once wide is taken, both have only f4 left, and far is quicker.
        var matrix = Matrix("wide:0.5 near:1 far:0.8",
            ("f1", "wide! near! far"), ("f2", "wide! near! far"), ("f3", "wide! near far!"), ("f4", "wide near! far!"));

        Assert.Equal(["wide Adds", "far Adds", "near Covered"], Order(matrix));
        Assert.Equal(["f4"], matrix.Rank()[1].Added.ToArray());
    }

    [Fact]
    public void A_test_a_run_does_not_show_is_not_judged_rather_than_called_idle()
    {
        var matrix = Matrix("a b c", ("f1", "a! b"), ("f2", "a! b c?"));

        var c = matrix.Rank().Single(r => r.Name == "c");
        Assert.Equal(Standing.NotJudged, c.Standing);
        Assert.Equal("not seen with f1, f2", c.Why);
        Assert.Equal(Standing.Nothing, matrix.Rank().Single(r => r.Name == "b").Standing);
    }

    [Fact]
    public void A_failure_counts_only_for_a_test_that_passes_every_time_without_a_fault()
    {
        var matrix = new KillMatrix([Run("good flaky red! off?"), Run("good flaky! red! off?")], [new("f", Run("good! flaky! red! off!"))]);

        Assert.Equal(1, matrix.Judged);
        Assert.Equal(["good"], matrix.KillersOf("f").ToArray());
        Assert.Equal(
            [("flaky", "passes in only some of the runs without a fault"), ("off", "did not run"), ("red", "fails without a fault")],
            matrix.Rank().Where(r => r.Standing == Standing.NotJudged).Select(r => (r.Name, r.Why!)));
    }

    [Fact]
    public void Leaving_out_a_fault_shows_whether_the_ranking_would_have_kept_a_test_that_catches_it()
    {
        // Without f1, a is kept for f2 and catches f1 too. Without f3, nothing is known of b, and f3 is lost.
        var matrix = Matrix("a b", ("f1", "a! b"), ("f2", "a! b"), ("f3", "a b!"), ("f4", "a b"));

        var (held, unsure, lost) = matrix.HeldOut();

        Assert.Equal(2, held);
        Assert.Empty(unsure);
        Assert.Equal(["f3"], lost.ToArray());
    }

    [Fact]
    public void A_fault_caught_only_by_a_test_the_other_runs_do_not_judge_is_not_held()
    {
        // Without f2, b stays only because the run with f3 does not show it.
        var (held, unsure, lost) = Matrix("a b", ("f1", "a! b"), ("f2", "a b!"), ("f3", "a")).HeldOut();

        Assert.Equal(0, held);
        Assert.Equal(["f2"], unsure.ToArray());
        Assert.Equal(["f1"], lost.ToArray());
    }

    [Fact]
    public void A_test_is_alone_only_when_the_run_shows_every_other_test()
    {
        var matrix = Matrix("a b", ("f1", "a! b?"));

        Assert.Equal(["a Adds", "b NotJudged"], Order(matrix));
        Assert.Equal(1, matrix.UnseenWith("f1"));
    }

    [Fact]
    public void A_pass_that_lacks_one_of_its_reports_says_nothing()
    {
        static Dictionary<string, SeenTest> Reported(Seen outcome, int reports) => new() { ["a"] = new(outcome, null, reports) };
        var matrix = new KillMatrix([Reported(Seen.Passed, 2)],
            [new("caught", Reported(Seen.Failed, 1)), new("lost", Reported(Seen.Passed, 1)), new("passed", Reported(Seen.Passed, 2))]);

        Assert.Equal(["caught", "passed"], matrix.Faults.ToArray());
        Assert.Equal(["a"], matrix.KillersOf("caught").ToArray());
        Assert.NotNull(matrix.WhyNotJudged("lost"));
    }

    [Fact]
    public void A_fault_whose_run_judged_nothing_is_no_fault_the_tests_missed()
    {
        var matrix = new KillMatrix([Run("a")], [new("f1", Run("a!")), new("f2", Run(""), "its build failed")]);

        Assert.Equal(["f1"], matrix.Faults.ToArray());
        Assert.Equal(Standing.Alone, Assert.Single(matrix.Rank()).Standing);
    }
}

/// <summary><c>testwalk kills</c> over real folders of TRX, JUnit and <c>statewalk explain</c> files.</summary>
[Trait("Tier", "Integration")]
public sealed class KillsCommandTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("kills-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private void Write(string path, string text)
    {
        var file = Path.Combine(_folder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private void Trx(string run, params (string Name, string Outcome)[] tests) => Write($"{run}/t.trx",
        "<TestRun><Results>" + string.Concat(tests.Select(t => $"<UnitTestResult testName=\"{t.Name}\" outcome=\"{t.Outcome}\" duration=\"00:00:00.5\"/>"))
        + "</Results><ResultSummary><Counters/></ResultSummary></TestRun>");

    private void Traces(string run, params (string Name, string Outcome, bool GaveUp)[] traces) => Write($"{run}/explain.json", JsonSerializer.Serialize(new
    {
        schema = "statewalk.explain/1",
        traces = traces.Select(t => new { name = t.Name, outcome = t.Outcome, groups = new[] { new { gaveUp = t.GaveUp } } }),
    }));

    private async Task<(int Exit, string Out, string Err)> Run(params string[] args)
    {
        var (o, e) = (new StringWriter(), new StringWriter());
        return (await KillsCommand.RunAsync(args, _folder, o, e), o.ToString(), e.ToString());
    }

    [Fact]
    public async Task It_reads_both_kinds_of_report_and_what_the_traces_said()
    {
        Trx("none", ("A", "Passed"), ("B", "Passed"));
        Write("none/web.xml", "<testsuite><testcase name=\"C\" time=\"0.2\"/></testsuite>");
        Traces("none", ("A", "explained", false), ("B", "explained", false), ("C", "not_explained", false));
        Trx("drops-guard", ("A", "Failed"), ("B", "Passed"));
        Write("drops-guard/web.xml", "<testsuite><testcase name=\"C\" time=\"0.2\"/></testsuite>");
        Traces("drops-guard", ("A", "explained", false), ("B", "broken", false), ("C", "not_explained", false));
        Trx("unseen", ("A", "Passed"), ("B", "Passed"));
        Write("unseen/web.xml", "<testsuite><testcase name=\"C\" time=\"0.2\"/></testsuite>");
        Traces("unseen", ("A", "not_explained", false), ("B", "not_explained", true));

        var (exit, text, _) = await Run(".", "--json");

        Assert.Equal(CheckExitCodes.Pass, exit);
        var json = JsonDocument.Parse(text).RootElement;
        Assert.Equal(3, json.GetProperty("judged").GetInt32());
        string Fault(int i, string of) => json.GetProperty("faults")[i].GetProperty(of).ToString();
        Assert.Equal(("drops-guard", """["A"]""", """["B"]"""), (Fault(0, "name"), Fault(0, "tests"), Fault(0, "traces")));
        // C was not explained without a fault either, and the search for B gave up: neither says anything.
        Assert.Equal(("unseen", "[]", """["A"]"""), (Fault(1, "name"), Fault(1, "tests"), Fault(1, "traces")));
        Assert.Equal(["A alone", "B nothing", "C nothing"],
            json.GetProperty("tests").EnumerateArray().Select(t => $"{t.GetProperty("name").GetString()} {t.GetProperty("standing").GetString()}"));
    }

    [Fact]
    public async Task A_fault_without_a_report_that_reads_is_named_and_not_counted_as_missed()
    {
        Trx("none", ("A", "Passed"), ("B", "Passed"));
        Trx("f1", ("A", "Failed"), ("B", "Passed"));
        Write("f2/t.trx", "<TestRun><Results/></TestRun>");
        Directory.CreateDirectory(Path.Combine(_folder, "f3"));

        var (exit, text, _) = await Run(".");

        Assert.Equal(CheckExitCodes.Pass, exit);
        Assert.Contains("1 of 1 faults are caught by a test", text);
        Assert.Contains("f2: not judged (the TRX report t.trx has no Counters", text);
        Assert.Contains("f3: not judged (its reports show no test that ran)", text);
        Assert.Contains("still catch 0 of 1; lost: f1", text);
    }

    [Fact]
    public async Task Tests_a_run_does_not_show_leave_open_whether_its_fault_is_caught()
    {
        Trx("none", ("A", "Passed"), ("B", "Passed"));
        Trx("renamed", ("Z", "Failed"));
        Trx("crashed", ("A", "Passed"), ("B", "NotExecuted"));

        var (exit, text, _) = await Run(".");

        Assert.Equal(CheckExitCodes.Pass, exit);
        Assert.Contains("0 of 1 faults are caught by a test; 1 may be, by tests their runs do not show", text);
        Assert.Contains("crashed: caught by 0 tests (1 not seen)", text);
        Assert.Contains("renamed: not judged (its reports show no test that passes without a fault)", text);
    }

    [Fact]
    public async Task Every_run_without_a_fault_and_every_report_of_a_test_counts()
    {
        Trx("none", ("A", "Passed"), ("Flaky", "Passed"), ("Twice", "Passed"), ("Twice", "Passed"));
        Trx("none-2", ("A", "Passed"), ("Flaky", "Failed"), ("Twice", "Passed"), ("Twice", "Passed"));
        Trx("f1", ("A", "Passed"), ("Flaky", "Failed"), ("Twice", "Passed"), ("Twice", "Failed"));
        Trx("f2", ("A", "Failed"), ("Flaky", "Passed"), ("Twice", "Passed"));

        var json = JsonDocument.Parse((await Run(".", "--json")).Out).RootElement;

        Assert.Equal(2, json.GetProperty("judged").GetInt32());
        Assert.Equal(["""f1 ["Twice"] 0""", """f2 ["A"] 1"""], json.GetProperty("faults").EnumerateArray()
            .Select(f => $"{f.GetProperty("name").GetString()} {f.GetProperty("tests")} {f.GetProperty("notSeen")}"));
    }

    [Fact]
    public async Task A_run_without_a_fault_that_has_no_results_or_does_not_read_is_refused_by_name()
    {
        Trx("none", ("A", "Passed"));
        Trx("f1", ("A", "Failed"));
        Directory.CreateDirectory(Path.Combine(_folder, "none-2"));
        async Task Refused(string says)
        {
            var (exit, _, err) = await Run(".");
            Assert.Equal(CheckExitCodes.Unreadable, exit);
            Assert.Contains(says, err);
        }

        await Refused("none-2 has no results");
        Write("none-2/t.trx", "<TestRun><Results/></TestRun>");
        await Refused("t.trx");
        Trx("none-2", ("A", "Passed"));
        Assert.Equal(CheckExitCodes.Pass, (await Run(".")).Exit);
        Write("f1/explain.json", """{"schema":"statewalk.explain/1","traces":[{"name":null,"outcome":"explained"}]}""");
        await Refused("a trace without a name");
        Write("f1/explain.json", """{"schema":"statewalk.explain/1"}""");
        await Refused("does not read");
    }

    [Fact]
    public async Task Traces_that_say_nothing_are_no_answer()
    {
        Trx("none", ("A", "Failed"));
        Traces("none", ("T", "explained", false), ("U", "not_explained", false));
        Traces("f1", ("T", "not_explained", true), ("U", "broken", false));

        var (exit, text, _) = await Run(".");
        Assert.Equal(CheckExitCodes.Vacuous, exit);
        Assert.Contains("its traces say nothing", text);

        Traces("f1", ("T", "broken", false), ("U", "broken", false));
        (exit, text, _) = await Run(".");
        Assert.Equal(CheckExitCodes.Pass, exit);
        Assert.Contains("by 1 of 1 traces", text);
    }

    [Fact]
    public async Task Nothing_judged_is_never_a_pass()
    {
        Trx("none", ("A", "Failed"));
        Trx("f1", ("A", "Failed"));

        Assert.Equal(CheckExitCodes.Vacuous, (await Run(".")).Exit);
        Assert.Equal(CheckExitCodes.Unreadable, (await Run("f1")).Exit);
        Assert.Equal(CheckExitCodes.Usage, (await Run("absent")).Exit);
        Assert.Equal(CheckExitCodes.Usage, (await Run()).Exit);
    }
}
