using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using Testwalk.Engine;
using Testwalk.Models;

namespace Testwalk.Tests;

[Trait("Tier", "Unit")]
public sealed class ModelKindsPlanTests
{
    [Fact]
    public void A_models_tier_reads_kw_and_tlc_nodes_beside_statewalk_ones()
    {
        var plan = TestPlanFile.Read("""
            tier "models" {
              statewalk "check" "models/order.kdl"
              kw "check" "app.kw"
              kw "verify" "app.kw" "--bound" "Room=1"
              kw "diff" "app.kw" "--against" "gen/runtime/manifest.json" "--fail-on" "destructive-gated"
              tlc "models/tla/Proto.tla"
              tlc "models/tla/Proto.tla" "--config" "models/tla/Proto_bug.cfg" "--expect-violation"
              watch "src/**/*.go"
            }
            """);

        var tier = plan.Tiers.Single();
        Assert.Equal(["check models/order.kdl", "kw check app.kw", "kw verify app.kw", "kw diff app.kw", "tlc models/tla/Proto.tla",
            "tlc models/tla/Proto.tla (Proto_bug.cfg)"], tier.Models.Select(m => m.Id));
        Assert.Equal([true, true, true, false, true, true], tier.Models.Select(m => m.Fast));
        Assert.Equal("src/**/*.go", tier.Watch.Single().Pattern);
    }

    [Theory]
    [InlineData("kw \"build\" \"app.kw\"", "not a command a models tier runs")]
    [InlineData("kw \"check\" \"app.kdl\"", ".kw source first")]
    [InlineData("kw \"diff\" \"app.kw\"", "--against")]
    [InlineData("kw \"diff\" \"app.kw\" \"--against\" \"m.json\" \"--fail-on\" \"anything\"", "not one testwalk reads")]
    [InlineData("kw \"check\" \"app.kw\" \"--fail-on\" \"exposure\"", "kw diff's")]
    [InlineData("tlc \"Proto.cfg\"", "TLA+ module first")]
    [InlineData("tlc \"Proto.tla\" \"--config\"", "needs a value")]
    [InlineData("tlc \"Proto.tla\"\n  fast #true", "leave `fast` out")]
    public void A_models_tier_refuses_kw_and_tlc_nodes_it_cannot_run(string body, string why)
    {
        var refused = Assert.Throws<TestPlanRefusedException>(() => TestPlanFile.Read($"tier \"models\" {{\n  {body}\n}}\n"));
        Assert.Contains(why, refused.Message);
    }

    [Fact]
    public void Fast_mode_runs_the_static_nodes_whose_model_directory_the_change_touches()
    {
        var plan = TestPlanFile.Read("""
            tier "unit" {
              run "dotnet" "test"
              reports "trx"
            }
            tier "lint" {
              run "make" "lint"
              reports "none"
              fast #true
              watch "src/**"
            }
            tier "models" {
              statewalk "check" "models/order.kdl"
              statewalk "run" "models/order.kdl" "models/features" "--driver" "x"
              tlc "models/tla/Proto.tla"
              kw "verify" "app/app.kw"
            }
            """);
        var root = Path.Combine(Path.GetTempPath(), "fast-root");
        string[] Ids(params string[] changed) =>
            [.. FastMode.Select(plan.Tiers, root, root, [.. changed]).SelectMany(t => t.Models.IsEmpty ? [t.Name] : t.Models.Select(m => m.Id))];

        Assert.Equal(["check models/order.kdl"], Ids("models/order.kdl"));
        Assert.Equal(["tlc models/tla/Proto.tla"], Ids("models/tla/Proto.cfg"));
        Assert.Equal(["kw verify app/app.kw"], Ids("app/app.kw"));
        Assert.Equal(["lint"], Ids("src/Order.cs"));
        Assert.Empty(Ids("README.md"));
        // The test file reaches every fast check; so does an unknown change.
        Assert.Equal(["lint", "check models/order.kdl", "tlc models/tla/Proto.tla", "kw verify app/app.kw"], Ids("testwalk.kdl"));
        Assert.Equal(4, FastMode.Select(plan.Tiers, root, root, null).Sum(t => Math.Max(1, t.Models.Length)));
    }
}

[Trait("Tier", "Unit")]
public sealed class TlcOutputTests
{
    private const string Violation = """
        TLC2 Version 2.19 of 08 August 2024 (rev: 5a47802)
        Starting... (2026-12-16 10:00:00)
        Error: Invariant MutualExclusion is violated.
        Error: The behavior up to this point is:
        State 1: <Initial predicate>
        /\ pc = <<"idle", "idle">>
        /\ lock = 0

        State 2: <Take(1) line 12, col 13 to line 12, col 89 of module Mutex>
        /\ pc = <<"critical", "idle">>
        /\ lock = 1

        State 3: <Take(2) line 12, col 13 to line 12, col 89 of module Mutex>
        /\ pc = <<"critical", "critical">>
        /\ lock = 2

        7 states generated, 6 distinct states found, 1 states left on queue.
        """;

    [Fact]
    public void A_violation_is_named_with_its_shortest_trace()
    {
        var verdict = TlcOutput.Read(Violation, 12);
        var finding = Assert.Single(verdict.Findings);
        Assert.StartsWith("invariant MutualExclusion is violated, shortest trace of 3 states: 1. Initial:", finding);
        Assert.Contains("3. Take: pc=<<\"critical\", \"critical\">> lock=2", finding);
        Assert.Null(verdict.Fault);
    }

    [Fact]
    public void A_clean_run_passes_with_its_state_count()
    {
        var verdict = TlcOutput.Read("TLC2 Version 2.19\nModel checking completed. No error has been found.\n9 states generated, 5 distinct states found, 0 states left on queue.\n", 0);
        Assert.Empty(verdict.Findings);
        Assert.Equal("5 distinct states, no error", verdict.Summary);
    }

    [Fact]
    public void A_deadlock_is_a_finding()
    {
        var verdict = TlcOutput.Read("TLC2 Version 2.19\nError: Deadlock reached.\nError: The behavior up to this point is:\nState 1: <Initial predicate>\n/\\ x = 0\n\n1 states generated, 1 distinct states found\n", 11);
        Assert.StartsWith("deadlock reached", Assert.Single(verdict.Findings));
    }

    // tla2tools 1.8 names the property in the singular; agnt's DaemonProtocol_no-reap.cfg pins one such violation.
    [Theory]
    [InlineData("Error: Temporal property NoOrphanListener was violated.", "temporal property NoOrphanListener was violated")]
    [InlineData("Error: Temporal properties were violated.", "temporal properties were violated")]
    public void A_violated_temporal_property_is_a_finding(string error, string finding)
    {
        var verdict = TlcOutput.Read($"TLC2 Version 2.19\n{error}\nError: The following behavior constitutes a counter-example:\nState 1: <Initial predicate>\n/\\ x = 0\n\n2 states generated, 2 distinct states found\n", 13);
        Assert.StartsWith(finding, Assert.Single(verdict.Findings));
        Assert.Null(verdict.Refused);
    }

    [Fact]
    public void A_parse_error_is_the_specs_and_a_container_that_never_ran_is_a_fault()
    {
        Assert.Contains("Parse Error", TlcOutput.Read("TLC2 Version 2.19\n***Parse Error***\nEncountered \"==\" at line 3\n", 255).Refused);
        Assert.NotNull(TlcOutput.Read("docker: Cannot connect to the Docker daemon at unix:///var/run/docker.sock.\n", 125).Fault);
        Assert.NotNull(TlcOutput.Read("Unable to find image 'x' locally\n", 125).Fault);
    }

    [Fact]
    public void TLCs_own_exit_comes_back_on_its_line_so_75_is_never_read_as_tmans()
    {
        var reported = TlcContainer.Reported("TLC2 Version 2.19\nError: Successor state is not completely specified by action Read\n@@testwalk-tlc-exit 75\n");
        Assert.Equal(75, reported!.Value.Exit);
        Assert.DoesNotContain("@@testwalk", reported.Value.Output);
        Assert.StartsWith("Error: Successor state", TlcOutput.Read(reported.Value.Output, 75).Refused);
        Assert.Null(TlcContainer.Reported("docker: killed\n"));
    }

    [Fact]
    public void The_container_mounts_the_modules_directory_read_only_and_writes_no_trace_spec()
    {
        var check = new ModelCheck("tlc", ["models/tla/Proto.tla", "--config", "models/tla/Proto_bug.cfg", "-deadlock"], 3) { Tool = ModelCheck.Tlc };
        var argv = TlcContainer.Plan(check, Path.GetFullPath("/repo"), "/home/u/.cache/statewalk/tla2tools-1.8.0.jar").DockerArgv("run-7");

        Assert.Equal(["docker", "run", "--label", "tman.run=run-7"], argv[..4].ToArray());
        Assert.Contains("--rm", argv);
        Assert.Equal("none", argv[argv.IndexOf("--network") + 1]);
        Assert.Contains($"{Path.GetFullPath("/repo/models/tla")}:/spec:ro", argv);
        // As the caller, so a container never leaves the caller anything it cannot remove.
        Assert.Equal(TlcContainer.CallerUser(), argv.IndexOf("--user") is >= 0 and var user ? argv[user + 1] : null);
        Assert.Contains("-noGenerateSpecTE", argv);
        Assert.Equal(["-config", "Proto_bug.cfg", "-deadlock", "Proto.tla"], argv[^4..].ToArray());
    }

    [Theory]
    [InlineData(null, "1024m", "-Xmx512m")]
    [InlineData("3g", "3072m", "-Xmx1536m")]
    public void The_containers_memory_is_limited_and_Javas_heap_is_half_of_it(string? size, string limit, string heap)
    {
        var check = new ModelCheck("tlc", size is null ? ["Proto.tla"] : ["Proto.tla", "--memory", size], 3) { Tool = ModelCheck.Tlc };
        var argv = TlcContainer.Plan(check, Path.GetFullPath("/repo"), "/jar").DockerArgv("run-7");

        Assert.Equal((limit, limit), (argv[argv.IndexOf("--memory") + 1], argv[argv.IndexOf("--memory-swap") + 1]));
        Assert.Equal(heap, argv[argv.IndexOf("java") + 1]);
        Assert.Equal("Proto.tla", argv[^1]);
        Assert.DoesNotContain(size ?? "-", argv);
    }

    [Theory]
    [InlineData("1536m", 1536)]
    [InlineData("2G", 2048)]
    [InlineData("255m", null)]
    [InlineData("2", null)]
    [InlineData("-2g", null)]
    [InlineData("4000000g", null)]
    [InlineData("", null)]
    public void A_size_is_a_number_of_megabytes_or_gigabytes(string text, int? mb) => Assert.Equal(mb, TlcContainer.ReadMemory(text));

    [Theory]
    [InlineData("TLC2 Version 2.19\nError: Java ran out of memory.  Running Java with a larger memory allocation pool\n", 1)]
    [InlineData("TLC2 Version 2.19\nProgress(9): 1,000 states generated\n", 137)]
    [InlineData("TLC2 Version 2.19\nException in thread \"main\" java.lang.OutOfMemoryError: Java heap space\n", 1)]
    public void A_run_that_was_short_of_memory_is_a_fault_and_never_the_specs(string output, int exit)
    {
        var verdict = TlcOutput.Read(output, exit);
        Assert.Contains("--memory", verdict.Fault);
        Assert.Null(verdict.Refused);
    }
}

[Trait("Tier", "Unit")]
public sealed class KwReportTests
{
    [Fact]
    public void A_broken_claim_reads_as_the_op_sequence_that_breaks_it()
    {
        using var report = JsonDocument.Parse("""
            {"holds":false,"states":48912,"distinct":9216,"deadlock_checked":true,"deadlock":false,
             "claims":[{"name":"floorHolderIsSeatedPresenter","checked":true,"holds":false,"assumed":false,"detail":null}],
             "refutes":"floorHolderIsSeatedPresenter",
             "bug_path":[{"op":null,"actor":null,"record":null,"writes":[],"abstracted":[],"state":{}},
                         {"op":"takeFloor","actor":"Member#2","record":"MeetingEvent#1","writes":[],"abstracted":[],"state":{}}]}
            """);
        Assert.Equal("claim floorHolderIsSeatedPresenter is broken: 0. <init>; 1. takeFloor by Member#2 on MeetingEvent#1",
            KwVerify.Failure(report.RootElement));
    }

    [Fact]
    public void A_diff_fails_only_on_what_its_node_names()
    {
        using var report = JsonDocument.Parse("""
            {"entities_added":[],"field_changes":[{"x":1}],"exposure_changes":[{"view":"members","change":"changed"}],
             "authorization_risks":[],"mcp_surface_changes":[],"deploy_window":{"classification":"requires-drain"}}
            """);
        var root = report.RootElement;
        Assert.Equal("deploy window requires-drain, 1 field changes, 1 exposure changes", KwDiff.Summary(root));
        Assert.Null(KwDiff.Breach(root, ["--against", "m.json", "--fail-on", "destructive-gated"]));
        Assert.Contains("requires-drain", KwDiff.Breach(root, ["--fail-on", "requires-drain"]));
        Assert.Contains("members changed", KwDiff.Breach(root, ["--fail-on", "exposure"]));
        Assert.Equal(["--against", "m.json"], KwDiff.WithoutTestwalkFlags(["--against", "m.json", "--fail-on", "exposure"]).ToArray());
    }
}

[Trait("Tier", "Unit")]
public sealed class ModelsInitTests : IDisposable
{
    private readonly DirectoryInfo _repo = Directory.CreateTempSubdirectory("testwalk-init-models-");

    public void Dispose() => _repo.Delete(recursive: true);

    [Theory]
    [InlineData("dotnet", "models/driver/Program.cs", "dotnet run --project models/driver")]
    [InlineData("ts", "models/driver/driver.mjs", "node models/driver/driver.mjs")]
    [InlineData("go", "models/driver/main.go", "go run ./models/driver")]
    [InlineData("cpp", "models/driver/driver.py", "python3 models/driver/driver.py")]
    [InlineData("python", "models/driver/driver.py", "python3 models/driver/driver.py")]
    [InlineData("rust", "models/driver/src/main.rs", "cargo run -q --manifest-path models/driver/Cargo.toml")]
    public void Init_models_writes_a_model_a_driver_and_tiers_the_plan_reads(string stack, string driver, string command)
    {
        var lines = ModelsInit.Init(_repo.FullName, [stack, "--name", "invoice"]).ToList();

        Assert.True(File.Exists(Path.Combine(_repo.FullName, "models/invoice.kdl")));
        Assert.Contains("machine \"Invoice\"", File.ReadAllText(Path.Combine(_repo.FullName, "models/invoice.kdl")));
        Assert.True(File.Exists(Path.Combine(_repo.FullName, driver)), string.Join('\n', lines));
        var plan = TestPlanFile.Read(File.ReadAllText(Path.Combine(_repo.FullName, "testwalk.kdl")));
        var models = plan.Tiers.Single().Models;
        Assert.Equal(["check models/invoice.kdl", "tlc models/invoice.kdl", "gen models/invoice.kdl", "run models/invoice.kdl"], models.Select(m => m.Id));
        Assert.Contains(command, models[^1].Args);
    }

    [Fact]
    public void Init_models_keeps_what_exists_and_detects_the_stack()
    {
        File.WriteAllText(Path.Combine(_repo.FullName, "go.mod"), "module x\n");
        File.WriteAllText(Path.Combine(_repo.FullName, "testwalk.kdl"), "tier \"models\" {\n  statewalk \"check\" \"m.kdl\"\n}\n");

        var lines = ModelsInit.Init(_repo.FullName, []).ToList();

        Assert.True(File.Exists(Path.Combine(_repo.FullName, "models/driver/main.go")));
        Assert.Contains(lines, l => l.Contains("merge these lines"));
        Assert.Contains(lines, l => l.Contains("kept models/item.kdl") || l.Contains("wrote models/item.kdl"));
    }

    [Theory]
    [InlineData("pyproject.toml", "models/driver/driver.py", false)]
    [InlineData("manage.py", "models/driver/driver.py", false)]
    [InlineData("requirements.txt", "models/driver/driver.py", false)]
    [InlineData("package.json", "models/driver/driver.mjs", false)]
    [InlineData("pom.xml", "models/driver/driver.py", true)]
    [InlineData("Gemfile", "models/driver/driver.py", true)]
    public void Init_models_finds_a_driver_for_any_project(string file, string driver, bool saysWhy)
    {
        File.WriteAllText(Path.Combine(_repo.FullName, file), "");

        var lines = ModelsInit.Init(_repo.FullName, []).ToList();

        Assert.True(File.Exists(Path.Combine(_repo.FullName, driver)), string.Join('\n', lines));
        Assert.Equal(saysWhy, lines.Any(l => l.StartsWith(file, StringComparison.Ordinal) && l.Contains("uses your product from outside")));
    }

    [Fact]
    public void Init_models_in_an_empty_folder_names_the_choices()
    {
        var refused = Assert.Throws<AdapterInitRefusedException>(() => ModelsInit.Init(_repo.FullName, []));
        Assert.Contains("python suits a product in any language", refused.Message);
        Assert.Empty(_repo.EnumerateFileSystemInfos());
    }

    [Fact]
    public void Without_docker_the_first_run_needs_none()
    {
        var lines = ModelsInit.Init(_repo.FullName, ["python"], docker: false).ToList();

        var text = File.ReadAllText(Path.Combine(_repo.FullName, "testwalk.kdl"));
        Assert.Equal(["check models/item.kdl", "gen models/item.kdl", "run models/item.kdl"], TestPlanFile.Read(text).Tiers.Single(t => t.Name == "models").Models.Select(m => m.Id));
        Assert.Contains("it needs docker: statewalk \"tlc\" \"models/item.kdl\"", text);
        Assert.Contains(lines, l => l.Contains("docker is not on this host's PATH"));
    }

    [Fact]
    public void Init_models_writes_go_pause_points_only_when_asked()
    {
        ModelsInit.Init(_repo.FullName, ["go"]).ToList();
        Assert.False(Directory.Exists(Path.Combine(_repo.FullName, "internal")));

        ModelsInit.Init(_repo.FullName, ["go", "--seams"]).ToList();
        Assert.Equal(["absence_test.go", "seams.go", "seams_off.go", "seams_on.go", "seams_on_test.go"],
            Directory.EnumerateFiles(Path.Combine(_repo.FullName, "internal/seams")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        var refused = Assert.Throws<AdapterInitRefusedException>(() => ModelsInit.Init(_repo.FullName, ["dotnet", "--seams"]));
        Assert.Contains("Statewalk.Seams", refused.Message);
    }

    [Fact]
    public void Init_models_for_a_kw_app_writes_its_check_and_verify_lines()
    {
        File.WriteAllText(Path.Combine(_repo.FullName, "teams.app.kw"), "(app teams)\n");
        ModelsInit.Init(_repo.FullName, []).ToList();
        var plan = TestPlanFile.Read(File.ReadAllText(Path.Combine(_repo.FullName, "testwalk.kdl")));
        Assert.Equal(["kw check teams.app.kw", "kw verify teams.app.kw"], plan.Tiers.Single(t => t.Name == "models").Models.Select(m => m.Id));
        Assert.False(Directory.Exists(Path.Combine(_repo.FullName, "models")));
    }
}

/// <summary><c>init models go --seams</c> in a Go module, judged by the go command itself: the pause points work with the tag and are absent without it.</summary>
[Trait("Tier", "Integration")]
public sealed class GoSeamsTests : IDisposable
{
    private const string Guarded = "\tif seams.Enabled {\n\t\tseams.At(\"shop.pay.read\")\n\t}\n";

    private readonly DirectoryInfo _repo = Directory.CreateTempSubdirectory("testwalk-go-seams-");

    public GoSeamsTests()
    {
        File.WriteAllText(Path.Combine(_repo.FullName, "go.mod"), "module example.com/shop\n\ngo 1.22\n");
        ModelsInit.Init(_repo.FullName, ["--seams"]).ToList();
    }

    public void Dispose() => _repo.Delete(recursive: true);

    private void Program(string point) => File.WriteAllText(Path.Combine(_repo.FullName, "main.go"),
        "package main\n\nimport \"example.com/shop/internal/seams\"\n\nfunc main() {\n" + point + "\tprintln(\"paid\")\n}\n");

    private async Task<(int Exit, string Output)> Go(params string[] args)
    {
        var start = new ProcessStartInfo("go") { WorkingDirectory = _repo.FullName, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var go = Process.Start(start)!;
        var (stdout, stderr) = (go.StandardOutput.ReadToEndAsync(), go.StandardError.ReadToEndAsync());
        await go.WaitForExitAsync();
        return (go.ExitCode, await stdout + await stderr);
    }

    [Fact]
    public async Task A_step_parks_with_the_tag_and_a_normal_program_holds_no_point()
    {
        Program(Guarded);

        foreach (var args in new string[][] { ["vet", "./..."], ["vet", "-tags", "statewalk", "./..."] })
        {
            var (exit, output) = await Go(args);
            Assert.True(exit == 0, output);
        }
        var tagged = await Go("test", "-race", "-count=1", "-v", "-tags", "statewalk", "./internal/seams");
        Assert.True(tagged.Exit == 0, tagged.Output);
        Assert.Equal(3, tagged.Output.Split("--- PASS").Length - 1);
        var normal = await Go("test", "-count=1", "-v", "./internal/seams");
        Assert.True(normal.Exit == 0, normal.Output);
        Assert.Contains("--- PASS: TestNoPausePointIsInANormalBuild", normal.Output);
    }

    [Fact]
    public async Task A_point_without_its_guard_and_one_that_no_program_holds_fail_the_absence_check()
    {
        Program("\tseams.At(\"shop.pay.read\")\n");
        var unguarded = await Go("test", "-count=1", "./internal/seams");
        Assert.True(unguarded.Exit != 0, unguarded.Output);
        Assert.Contains("build: holds \"example.com/shop/internal/seams.\"", unguarded.Output);

        Program(Guarded);
        Directory.CreateDirectory(Path.Combine(_repo.FullName, "unused"));
        File.WriteAllText(Path.Combine(_repo.FullName, "unused", "unused.go"),
            "package unused\n\nimport \"example.com/shop/internal/seams\"\n\nfunc F() {\n" + Guarded.Replace("pay", "ship") + "}\n");
        var unlinked = await Go("test", "-count=1", "./internal/seams");
        Assert.True(unlinked.Exit != 0, unlinked.Output);
        Assert.Contains("\"shop.ship.read\" is in no program", unlinked.Output);
        Assert.DoesNotContain("build: holds", unlinked.Output);
    }

    [Fact]
    public async Task A_point_named_by_a_variable_and_one_in_another_system_s_file_are_told_apart()
    {
        Program("\tpoint := \"shop.pay.read\"\n\tseams.At(point)\n");
        var hidden = await Go("test", "-count=1", "./internal/seams");
        Assert.True(hidden.Exit != 0, hidden.Output);
        Assert.Contains("write the point's name as a literal", hidden.Output);
        Assert.Contains("build: holds \"example.com/shop/internal/seams.\"", hidden.Output);

        Program(Guarded);
        // Compiled on no system the tests run on, and a call that is only a comment: neither is a point of this build.
        File.WriteAllText(Path.Combine(_repo.FullName, "other_plan9.go"),
            "package main\n\nimport \"example.com/shop/internal/seams\"\n\nfunc other() {\n" + Guarded.Replace("pay", "plan9") + "}\n");
        File.WriteAllText(Path.Combine(_repo.FullName, "old.go"), "package main\n\n// seams.At(\"shop.old.read\")\n");
        var (exit, output) = await Go("test", "-count=1", "./internal/seams");
        Assert.True(exit == 0, output);
    }

    [Fact]
    public async Task A_module_with_no_point_yet_skips_the_absence_check()
    {
        var (exit, output) = await Go("test", "-count=1", "-v", "./internal/seams");

        Assert.True(exit == 0, output);
        Assert.Contains("--- SKIP: TestNoPausePointIsInANormalBuild", output);
    }
}

/// <summary>The tlc node, fast mode and the hook through the built tool, on samples/tla and samples/models (docker and statewalk on the host).</summary>
[Trait("Tier", "Integration")]
public sealed class ModelKindsRunTests
{
    private static void ShareTlaTools(SampleGround sample)
    {
        var real = TlcContainer.JarPath(Environment.GetEnvironmentVariable("HOME")!);
        if (!File.Exists(real)) return;
        var copy = TlcContainer.JarPath(sample.Home);
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(real, copy);
    }

    [Fact]
    public async Task A_tlc_node_passes_a_sound_spec_and_fails_a_broken_one_with_its_trace()
    {
        using var sample = new SampleGround("tla");
        ShareTlaTools(sample);
        sample.Write("testwalk.kdl", """
            tier "models" {
              tlc "Mutex.tla"
              tlc "Mutex.tla" "--config" "Mutex_unguarded.cfg"
              tlc "Mutex.tla" "--config" "Mutex_unguarded.cfg" "--expect-violation"
            }
            """);

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 1, run.ToString());
        var failed = Assert.Single(run.Of("fail"));
        Assert.Equal("tlc Mutex.tla (Mutex_unguarded.cfg)", failed.GetProperty("test").GetString());
        Assert.Contains("invariant MutualExclusion is violated, shortest trace of 3 states", failed.GetProperty("message").GetString());
        Assert.Contains(run.Lines, l => l.Contains("tlc Mutex.tla: 1 passed") && l.Contains("distinct states, no error"));
        Assert.Contains(run.Lines, l => l.Contains("found as expected"));
        Assert.True(Directory.Exists(Path.Combine(sample.Repo, "states")) is false, "TLC wrote into the spec's directory");
    }

    [Fact]
    public async Task Fast_mode_runs_only_the_checks_the_staged_change_reaches_in_a_few_seconds()
    {
        using var sample = new SampleGround("models");
        sample.Write("other.kdl", File.ReadAllText(Path.Combine(sample.Repo, "lamp.kdl")).Replace("\"lamp\"", "\"other\""));
        sample.Write("testwalk.kdl", """
            tier "models" {
              statewalk "check" "lamp.kdl"
              statewalk "run" "lamp.kdl" "features" "--driver" "python3 driver.py"
            }
            """);
        sample.Git("init", "-q");
        sample.Git("add", ".");
        sample.Git("commit", "-qm", "base");

        var idle = await sample.RunAsync(["fast", "--staged"]);
        Assert.True(idle.Exit == 0, idle.ToString());
        Assert.Contains(idle.Lines, l => l.Contains("reaches no fast check"));

        File.AppendAllText(Path.Combine(sample.Repo, "lamp.kdl"), "\n// touched\n");
        sample.Git("add", "lamp.kdl");
        var clock = Stopwatch.StartNew();
        var reached = await sample.RunAsync(["fast", "--staged"]);
        clock.Stop();

        Assert.True(reached.Exit == 0, reached.ToString());
        Assert.Contains(reached.Lines, l => l.Contains("statewalk check lamp.kdl: 1 passed"));
        Assert.DoesNotContain(reached.Lines, l => l.Contains("statewalk run"));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"testwalk fast took {clock.Elapsed}");
        Console.WriteLine($"testwalk fast --staged (one statewalk check): {clock.Elapsed.TotalSeconds:0.00}s");
    }

    [Fact]
    public async Task Fast_mode_runs_every_fast_check_and_says_why_when_the_base_is_no_commit()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", """
            tier "models" {
              statewalk "check" "lamp.kdl"
              statewalk "run" "lamp.kdl" "features" "--driver" "python3 driver.py"
            }
            tier "lint" {
              run "touch" "linted"
              reports "none"
              fast #true
              watch "src/**"
            }
            """);
        sample.Git("init", "-q");
        sample.Git("add", ".");
        sample.Git("commit", "-qm", "base");

        // The same tree with a base git knows: nothing changed, so nothing is in reach.
        var told = await sample.RunAsync(["fast", "--base", "HEAD"]);
        Assert.True(told.Exit == 0, told.ToString());
        Assert.Contains(told.Lines, l => l.Contains("the change (0 files) reaches no fast check"));

        var untold = await sample.RunAsync(["fast", "--base", "no-such-ref"]);

        Assert.True(untold.Exit == 0, untold.ToString());
        Assert.Contains(untold.Lines, l => l.Contains("what changed cannot be told") && l.Contains("no-such-ref"));
        Assert.Contains(untold.Lines, l => l.Contains("testwalk fast: models (check lamp.kdl), lint"));
        Assert.Contains(untold.Lines, l => l.Contains("statewalk check lamp.kdl: 1 passed"));
        Assert.True(File.Exists(Path.Combine(sample.Repo, "linted")), $"lint did not run: {untold}");
        Assert.DoesNotContain(untold.Lines, l => l.Contains("reaches no fast check") || l.Contains("statewalk run"));
    }

    [Fact]
    public async Task Fast_mode_outside_git_does_not_blame_the_change_when_there_is_no_fast_check()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", "tier \"unit\" {\n  run \"false\"\n  reports \"none\"\n}\n");

        var run = await sample.RunAsync(["fast"]);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Contains(run.Lines, l => l.Contains("what changed cannot be told"));
        Assert.Contains(run.Lines, l => l.Contains("there is no fast check to run"));
        Assert.DoesNotContain(run.Lines, l => l.Contains("0 files"));
    }

    [Fact]
    public async Task The_hook_installs_runs_fast_on_commit_and_uninstalls()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", "tier \"models\" {\n  statewalk \"check\" \"lamp.kdl\"\n}\n");
        sample.Git("init", "-q");

        var installed = await sample.RunAsync(["hook", "install"]);
        Assert.True(installed.Exit == 0, installed.ToString());
        var hook = Path.Combine(sample.Repo, ".git", "hooks", "pre-commit");
        Assert.Contains("testwalk fast --staged", File.ReadAllText(hook));

        var removed = await sample.RunAsync(["hook", "uninstall"]);
        Assert.True(removed.Exit == 0, removed.ToString());
        Assert.False(File.Exists(hook));

        File.WriteAllText(hook, "#!/bin/sh\nexit 0\n");
        var refused = await sample.RunAsync(["hook", "install"]);
        Assert.Equal(CheckExitCodesUsage, refused.Exit);
        Assert.Contains(refused.Lines, l => l.Contains("is not testwalk's"));
    }

    private static int CheckExitCodesUsage => Testwalk.Reports.CheckExitCodes.Usage;
}
