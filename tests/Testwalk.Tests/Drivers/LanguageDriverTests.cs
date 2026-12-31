using Testwalk.Drivers;
using Testwalk.Drivers.Builtin;

namespace Testwalk.Tests;

/// <summary>
/// The Go, cargo, GoogleTest, CTest and Vitest drivers end to end against their samples (samples/go, samples/cargo,
/// samples/gtest, samples/vitest), through the built tool: a failure told with the tool's own repro, a flake labelled, a skip
/// counted, the graph relating a changed source to the tests that reach it, and the second run ordering the
/// last failure first.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class LanguageDriverTests
{
    private static Dictionary<string, string> Env(SampleGround sample, string fail) => new()
    {
        ["SAMPLE_FAIL"] = fail,
        ["SAMPLE_FLAKY_FILE"] = Path.Combine(sample.Home, "flaky-ran"),
    };

    private static void AssertDriven(SampleRun run, string failed, string flake, string reproStart)
    {
        Assert.True(run.Exit == 1, run.ToString());
        Assert.Equal("fail", run.Result.GetProperty("result").GetString());
        var fail = run.Of("fail").FirstOrDefault(e => e.GetProperty("test").GetString() == failed);
        Assert.True(fail.ValueKind != System.Text.Json.JsonValueKind.Undefined, run.ToString());
        Assert.Contains("asked to fail", fail.GetProperty("message").GetString());
        Assert.StartsWith(reproStart, fail.GetProperty("repro").GetString());
        Assert.Equal([flake], run.Of("flake").Select(e => e.GetProperty("test").GetString()));
    }

    [Fact]
    public async Task Go()
    {
        using var sample = new SampleGround("go");
        sample.Write("testwalk.kdl", "tier \"unit\" {\n  driver \"go\" \"./...\"\n}\n");

        var run = await sample.RunAsync([], Env(sample, "TestSub"));

        AssertDriven(run, "example.com/sample/calc.TestSub", "example.com/sample/calc.TestFlaky", "go test -count=1 -run '^TestSub$'");
        Assert.Contains(run.Lines, l => l.Contains("driver go") && l.Contains("5 tests listed"));
    }

    [Fact]
    public async Task Go_relates_a_change_to_the_packages_that_depend_on_it()
    {
        using var sample = new SampleGround("go");
        sample.Write("testwalk.kdl", "tier \"unit\" {\n  driver \"go\" \"./...\"\n}\n");
        sample.Git("init", "-q");
        sample.Git("add", "-A");
        sample.Git("commit", "-qm", "sample");
        await sample.RunAsync([]);
        File.AppendAllText(Path.Combine(sample.Repo, "calc", "calc.go"), "\n// changed\n");
        sample.Git("commit", "-qam", "change calc");

        var run = await sample.RunAsync(["--base", "HEAD~1"]);

        Assert.True(run.Exit == 0, run.ToString());
        // calc's four tests sit beside the changed file (near); report's TestTotal is related, since report imports calc.
        Assert.Contains(run.Lines, l => l.Contains("driver go") && l.Contains("near 4, related 1"));
    }

    [Fact]
    public async Task Go_runs_a_packages_quick_tests_before_its_slow_ones()
    {
        using var sample = new SampleGround("go");
        sample.Write("testwalk.kdl", "tier \"unit\" {\n  driver \"go\" \"./...\"\n}\n");
        // Its file comes before calc_test.go, so go alone runs it first.
        sample.Write("calc/a_slow_test.go", """
            package calc

            import (
            	"os"
            	"testing"
            	"time"
            )

            func TestSlow(t *testing.T) {
            	time.Sleep(5200 * time.Millisecond)
            	if os.Getenv("SAMPLE_FAIL") != "" {
            		t.Fatal("asked to fail")
            	}
            }
            """);
        sample.Git("init", "-q");
        sample.Git("add", "-A");
        sample.Git("commit", "-qm", "sample");
        await sample.RunAsync([]);
        File.AppendAllText(Path.Combine(sample.Repo, "calc", "calc.go"), "\n// changed\n");

        var run = await sample.RunAsync([], new() { ["SAMPLE_FAIL"] = "TestSub" });

        Assert.True(run.Exit == 1, run.ToString());
        Assert.Equal(["example.com/sample/calc.TestSub", "example.com/sample/calc.TestSlow"], run.Of("fail").Select(e => e.GetProperty("test").GetString()));
        Assert.Contains(run.Lines, l => l.Contains("6 tests listed, 6 to run"));
    }

    // The run's HOME is the sample's, so rustup and cargo are told where the real toolchain lives.
    private static Dictionary<string, string> RustEnv(Dictionary<string, string>? env = null)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var result = new Dictionary<string, string>(env ?? [])
        {
            ["RUSTUP_HOME"] = Environment.GetEnvironmentVariable("RUSTUP_HOME") ?? Path.Combine(home, ".rustup"),
            ["CARGO_HOME"] = Environment.GetEnvironmentVariable("CARGO_HOME") ?? Path.Combine(home, ".cargo"),
        };
        return result;
    }

    [Fact]
    public async Task Cargo()
    {
        using var sample = new SampleGround("cargo");
        sample.Write("testwalk.kdl", "tier \"unit\" {\n  driver \"cargo\"\n}\n");

        var run = await sample.RunAsync([], RustEnv(Env(sample, "subs")), minutes: 10);

        AssertDriven(run, "calc/lib::tests::subs", "calc/lib::tests::flaky", "cargo test -p calc --lib -- --exact tests::subs");
        Assert.Contains(run.Lines, l => l.Contains("driver cargo") && l.Contains("6 tests listed"));
        // A #[should_panic] test that panics passes; its line is `test tests::refuses - should panic ... ok`.
        Assert.DoesNotContain(run.Of("fail"), e => e.GetProperty("test").GetString() == "calc/lib::tests::refuses");
    }

    [Fact]
    public async Task Cargo_relates_a_change_to_the_packages_that_depend_on_it()
    {
        using var sample = new SampleGround("cargo");
        sample.Write("testwalk.kdl", "tier \"unit\" {\n  driver \"cargo\"\n}\n");
        sample.Write(".gitignore", "target/\n");
        sample.Git("init", "-q");
        sample.Git("add", "-A");
        sample.Git("commit", "-qm", "sample");
        await sample.RunAsync([], RustEnv(), minutes: 10);
        File.AppendAllText(Path.Combine(sample.Repo, "calc", "src", "lib.rs"), "\n// changed\n");
        sample.Git("commit", "-qam", "change calc");

        var run = await sample.RunAsync(["--base", "HEAD~1"], RustEnv(), minutes: 10);

        Assert.True(run.Exit == 0, run.ToString());
        // calc's five unit tests live in the changed file, so they run as new code does (unknown); report's totals
        // is related, because report depends on calc.
        Assert.True(run.Lines.Any(l => l.Contains("driver cargo") && l.Contains("unknown 5, related 1")), run.ToString());
    }

    [Fact]
    public async Task Gtest()
    {
        using var sample = new SampleGround("gtest");
        sample.Write("testwalk.kdl", """
            build "cmake" "-S" "." "-B" "build" "-DCMAKE_BUILD_TYPE=Debug"
            build "cmake" "--build" "build" "--parallel"
            tier "unit" {
              driver "gtest" "build/calc_test" "build/report_test"
            }
            """);

        var run = await sample.RunAsync([], Env(sample, "Subtracts"), minutes: 15);

        AssertDriven(run, "CalcTest.Subtracts", "CalcTest.Flaky", "build/calc_test --gtest_filter=CalcTest.Subtracts");
        Assert.Contains(run.Lines, l => l.Contains("driver gtest") && l.Contains("5 tests listed"));
    }

    [Fact]
    public async Task Ctest()
    {
        using var sample = new SampleGround("gtest");
        sample.Write("testwalk.kdl", """
            build "cmake" "-S" "." "-B" "build" "-DCMAKE_BUILD_TYPE=Debug"
            build "cmake" "--build" "build" "--parallel"
            tier "unit" {
              driver "ctest" "build"
            }
            """);

        var run = await sample.RunAsync([], Env(sample, "Subtracts"), minutes: 15);

        AssertDriven(run, "CalcTest.Subtracts", "CalcTest.Flaky", "ctest --test-dir build -R");
        // One name with spaces, declared twice (samples/gtest/CMakeLists.txt): listed once, and its passes read.
        Assert.DoesNotContain(run.Of("fail"), e => e.GetProperty("test").GetString() == "calc adds (spaced)");
        Assert.Contains(run.Lines, l => l.Contains("driver ctest") && l.Contains("6 tests listed"));
    }

    private static string Failed(SampleRun run, string test)
    {
        var told = run.Of("fail").Where(e => e.GetProperty("test").GetString() == test).ToArray();
        Assert.True(told.Length > 0, run.ToString());
        return told[^1].GetProperty("message").GetString()!;
    }

    [Fact]
    public async Task Go_tells_a_race_as_the_failure_of_its_test_and_one_of_no_test_by_itself()
    {
        using var sample = new SampleGround("go");
        sample.Write("testwalk.kdl", "tier \"unit\" {\n  driver \"go\" \"./...\" \"--\" \"-race\"\n}\n");
        sample.Write("calc/race_test.go", """
            package calc

            import "testing"

            func bump(n *int) {
            	done := make(chan bool)
            	go func() { *n++; done <- true }()
            	*n++
            	<-done
            }

            func TestRaces(t *testing.T) { t.Parallel(); n := 0; bump(&n) }

            func TestBeside(t *testing.T) { t.Parallel() }

            func TestNested(t *testing.T) {
            	t.Run("inner", func(t *testing.T) {
            		n, done := 0, make(chan bool)
            		go func() { n++; done <- true }()
            		n++
            		<-done
            	})
            }
            """);
        sample.Write("report/race_test.go", """
            package report

            import (
            	"os"
            	"testing"
            )

            func TestMain(m *testing.M) {
            	code := m.Run()
            	n, done := 0, make(chan bool)
            	go func() { n++; done <- true }()
            	n++
            	<-done
            	os.Exit(code)
            }
            """);

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 1, run.ToString());
        Assert.Contains("race_test.go:7 in example.com/sample/calc.bump.func1", Failed(run, "example.com/sample/calc.TestRaces"));
        Assert.Contains("data race: ", Failed(run, "example.com/sample/calc.TestNested"));
        Assert.Contains("race_test.go:11 in example.com/sample/report.TestMain", Failed(run, "example.com/sample/report: data race at race_test.go:11 and race_test.go:12"));
        Assert.Equal(3, run.Of("fail").Select(e => e.GetProperty("test").GetString()).Distinct().Count());
    }

    // GoogleTest calls a test with a race passed; ThreadSanitizer says otherwise on stderr and in the exit.
    [Fact]
    public async Task Gtest_and_Ctest_tell_a_ThreadSanitizer_race_as_the_failure_of_its_test()
    {
        using var sample = new SampleGround("gtest");
        File.AppendAllText(Path.Combine(sample.Repo, "tests", "calc_test.cpp"), """

            #include <thread>

            static int shared = 0;
            static void bump() { ++shared; }

            TEST(CalcTest, Races) {
              std::thread other(bump);
              bump();
              other.join();
            }

            // Before any test: nobody's.
            static int early = 0;
            struct Early : ::testing::Environment {
              void SetUp() override {
                std::thread other([] { ++early; });
                ++early;
                other.join();
              }
            };
            static auto* const registered = ::testing::AddGlobalTestEnvironment(new Early);
            """);
        sample.Write("testwalk.kdl", """
            build "cmake" "-S" "." "-B" "build" "-DCMAKE_BUILD_TYPE=Debug" "-DCMAKE_CXX_FLAGS=-fsanitize=thread"
            build "cmake" "--build" "build" "--parallel"
            tier "unit" {
              driver "gtest" "build/calc_test"
            }
            tier "ctest" {
              driver "ctest" "build"
            }
            """);

        var run = await sample.RunAsync(["--tier", "unit"], minutes: 15);

        Assert.True(run.Exit == 1, run.ToString());
        Assert.Contains("in bump", Failed(run, "CalcTest.Races"));
        var alone = Assert.Single(run.Of("fail").Select(e => e.GetProperty("test").GetString()!).Distinct(), t => t != "CalcTest.Races");
        Assert.StartsWith("build/calc_test: data race at calc_test.cpp:", alone);

        var ctest = await sample.RunAsync(["--tier", "ctest"], minutes: 15);

        Assert.True(ctest.Exit == 1, ctest.ToString());
        Assert.Contains("data race: ", Failed(ctest, "CalcTest.Races"));
    }

    [Fact]
    public async Task Vitest()
    {
        using var sample = new SampleGround("vitest");
        sample.Write("testwalk.kdl", """
            build "npm" "install" "--no-audit" "--no-fund"
            tier "web" {
              driver "vitest"
            }
            """);

        var run = await sample.RunAsync([], Env(sample, "subtracts"), minutes: 10);

        AssertDriven(run, "test/calc.test.ts > calc > subtracts", "test/calc.test.ts > calc > flaky", "npx vitest run");
        Assert.Contains(run.Lines, l => l.Contains("driver vitest") && l.Contains("tests listed"));
    }
}

/// <summary>
/// The Playwright driver against a stand-in for Playwright's CLI (its list JSON and testwalk's reporter lines), so
/// its listing, ids and results are checked on a host with no browser.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class PlaywrightDriverTests
{
    private const string FakePlaywright = """
        #!/bin/sh
        # Stands in for playwright: `test --list --reporter=json` lists; `test --reporter=...` reports as testwalk's reporter does.
        case " $* " in
          *" --list "*)
            printf '{"config":{"rootDir":"%s/e2e"},"suites":[{"title":"a.spec.ts","file":"a.spec.ts","specs":[],"suites":[{"title":"group","file":"a.spec.ts","specs":[{"title":"works","file":"a.spec.ts"},{"title":"breaks","file":"a.spec.ts"}]}]}]}\n' "$PWD"
            ;;
          *)
            echo "Running 2 tests"
            printf '@@testwalk {"file":"%s/e2e/a.spec.ts","titles":["group","works"],"status":"passed","expected":"passed","retry":0,"duration":0.2}\n' "$PWD"
            printf '@@testwalk {"file":"%s/e2e/a.spec.ts","titles":["group","breaks"],"status":"failed","expected":"passed","retry":0,"duration":0.1,"message":"expected visible"}\n' "$PWD"
            exit 1
            ;;
        esac
        """;

    [Fact]
    public async Task Playwright_s_listing_and_reporter_lines_become_tests_and_events()
    {
        using var ground = RunnerGround.Create("tier \"e2e\" {\n  driver \"playwright\"\n  flake-retries 0\n}\n");
        ground.Write("node_modules/.bin/playwright", FakePlaywright);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(ground.Repo, "node_modules/.bin/playwright"),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var output = await ground.Run();

        Assert.Equal("fail", output.Result);
        Assert.Contains("driver playwright", output.Stderr);
        Assert.Contains("2 tests listed", output.Stderr);
        var e = Assert.Single(output.Events);
        Assert.Equal("e2e/a.spec.ts > group > breaks", e.GetProperty("test").GetString());
        Assert.Equal("expected visible", e.GetProperty("message").GetString());
        Assert.Equal("npx playwright test e2e/a.spec.ts --grep breaks", e.GetProperty("repro").GetString());
    }

    [Fact]
    public async Task A_test_in_several_projects_is_one_that_may_come_again()
    {
        using var ground = RunnerGround.Create("");
        // Two projects as two entries of one spec, as one spec listed twice, and a test of one project only.
        Tool(ground, "node_modules/.bin/playwright", """
            #!/bin/sh
            printf '{"config":{"rootDir":"%s"},"suites":[{"title":"a.spec.ts","file":"a.spec.ts","specs":[' "$PWD"
            printf '{"title":"both","file":"a.spec.ts","tests":[{"projectName":"chromium"},{"projectName":"firefox"}]},'
            printf '{"title":"twice","file":"a.spec.ts","tests":[{"projectName":"chromium"}]},{"title":"twice","file":"a.spec.ts","tests":[{"projectName":"firefox"}]},'
            printf '{"title":"once","file":"a.spec.ts","tests":[{"projectName":"chromium"}]}]}]}'
            """);
        var driver = new PlaywrightDriver();
        await driver.StartAsync(ground.Repo, [], default);

        var tests = await driver.ListAsync(default);

        Assert.Equal([("both", true), ("twice", true), ("once", false)], tests.Select(t => (t.Name!, t.Repeats)));
    }

    [Fact]
    public async Task A_try_Playwright_runs_again_is_not_the_test_s_result()
    {
        using var ground = RunnerGround.Create("");
        // heals: fails, then passes. breaks: fails twice. cut: fails, and the run ends before its next try.
        // half: runs twice in one project (repeatEach); one heals, and the other's failure has no next try either.
        Tool(ground, "node_modules/.bin/playwright", """
            #!/bin/sh
            try() { printf '@@testwalk {"file":"%s/a.spec.ts","titles":["%s"],"project":"chromium","case":"%s","status":"%s","expected":"passed","again":%s,"message":"%s"}\n' "$PWD" "$@"; }
            case " $* " in
              *" --list "*)
                printf '{"config":{"rootDir":"%s"},"suites":[{"title":"a.spec.ts","file":"a.spec.ts","specs":[' "$PWD"
                printf '{"title":"heals","file":"a.spec.ts"},{"title":"breaks","file":"a.spec.ts"},{"title":"cut","file":"a.spec.ts"},{"title":"half","file":"a.spec.ts"}]}]}'
                ;;
              *)
                try heals one failed true "first try"
                try heals one passed false ""
                try breaks one failed true "first try"
                try breaks one failed false "second try"
                try cut one failed true "only try"
                try cut one skipped false ""
                try half one failed true "first try"
                try half two failed true "other repeat"
                try half one passed false ""
                exit 1
                ;;
            esac
            """);
        var driver = new PlaywrightDriver();
        await driver.StartAsync(ground.Repo, [], default);
        var tests = await driver.ListAsync(default);
        var events = new List<DriverEvent>();

        await driver.RunAsync([.. tests.Select(t => t.Id)], Path.Combine(ground.Repo, "reports"), e =>
        {
            events.Add(e);
            return Task.CompletedTask;
        }, default);

        string[] Of(string name) => [.. events.Where(e => e.Test == $"a.spec.ts > {name}").Select(e => $"{e.Outcome} {e.Message}".TrimEnd())];
        Assert.Equal(["Pass"], Of("heals"));
        Assert.Equal(["Fail second try"], Of("breaks"));
        Assert.Equal(["Skip", "Fail only try"], Of("cut"));
        Assert.Equal(["Pass", "Fail other repeat"], Of("half"));
    }

    private static void Tool(RunnerGround ground, string path, string script)
    {
        ground.Write(path, script);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(ground.Repo, path), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}

/// <summary>What the CTest driver makes of ctest's listing.</summary>
[Trait("Tier", "Unit")]
public sealed class CtestListTests
{
    [Fact]
    public void A_name_two_directories_share_is_one_test_that_may_come_again()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""{"tests":[{"name":"a"},{"name":"b"},{"name":"a"},{"name":"a"}]}""");

        var tests = CtestDriver.Listed(doc.RootElement, "/repo");

        Assert.Equal([("a", true), ("b", false)], tests.Select(t => (t.Id, t.Repeats)));
    }
}
