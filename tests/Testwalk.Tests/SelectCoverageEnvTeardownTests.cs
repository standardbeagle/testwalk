using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Testwalk.Engine;

namespace Testwalk.Tests;

/// <summary>What tman's and BeagleTerm's runs on 0.2.1 found, through the built tool on samples/models.</summary>
[Trait("Tier", "Integration")]
public sealed class SelectCoverageEnvTeardownTests
{
    private const string GenPlan = """
        tier "models" {
          statewalk "gen" "lamp.kdl" "--out" "generated"
          statewalk "run" "lamp.kdl" "generated" "--driver" "python3 driver.py"
        }
        """;

    // 1. --select "run <model>" skipped the gen node the run reads, so it failed with no scenario file.
    [Fact]
    public async Task Selecting_a_run_node_brings_in_the_gen_node_it_reads()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", GenPlan);

        var run = await sample.RunAsync(["--select", "run lamp.kdl"]);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Contains(run.Lines, l => l.Contains("statewalk gen lamp.kdl: 1 passed"));
        Assert.Contains(run.Lines, l => l.Contains("statewalk run lamp.kdl: 6 passed"));
    }

    // 1. The repro a failed scenario prints is a command that works: run as printed, it reproduces the failure.
    [Fact]
    public async Task A_failed_scenario_s_printed_repro_reproduces_it()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", GenPlan);
        var bug = new Dictionary<string, string> { ["LAMP_BUG"] = "stuck" };

        var first = await sample.RunAsync([], bug);
        Assert.True(first.Exit == 1, first.ToString());
        var failed = first.Of("fail")[0];
        var argv = failed.GetProperty("reproArgv").EnumerateArray().Select(a => a.GetString()!).ToArray();
        Assert.Equal("testwalk", argv[0]);
        Directory.Delete(Path.Combine(sample.Repo, "generated"), recursive: true);

        var again = await sample.RunAsync(argv[1..], bug);

        Assert.True(again.Exit == 1, again.ToString());
        Assert.Contains(again.Of("fail"), e => e.GetProperty("test").GetString() == failed.GetProperty("test").GetString());
        var finding = first.Result.GetProperty("findings").EnumerateArray().First().GetProperty("fix").GetString()!;
        Assert.Contains("'run lamp.kdl > ", finding);
    }

    // 2. Coverage was kept only in a private run directory, or as <tier>-statewalk-coverage-<line>.json with a caller's reports.
    [Fact]
    public async Task Coverage_lands_under_the_repository_s_testwalk_directory_and_the_run_prints_where()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", GenPlan);

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 0, run.ToString());
        var coverage = Path.Combine(sample.Repo, ".testwalk", "coverage", "models", "lamp.json");
        Assert.Contains("\"transitions\"", File.ReadAllText(coverage));
        Assert.Contains(run.Lines, l => l.Contains("coverage: .testwalk/coverage/models/lamp.json"));
        Assert.Equal("*\n", File.ReadAllText(Path.Combine(sample.Repo, ".testwalk", ".gitignore")));
    }

    // 3. A tier's env had no repository-root placeholder, and $PWD is not expanded.
    [Fact]
    public async Task A_tier_env_value_takes_the_repo_placeholder()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", """
            tier "env" {
              env "LAMP_ROOT" "{repo}/bin"
              run "sh" "-c" "test \"$LAMP_ROOT\" = \"$(pwd -P)/bin\" || { echo \"LAMP_ROOT=$LAMP_ROOT\"; exit 1; }"
              reports "none"
            }
            """);

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 0, run.ToString());
    }

    // 4. tman's CI died with exit 134 in teardown, loading Npgsql, after its models tier passed: a run that used no
    // database must never load the database driver, and teardown must never turn a pass into a crash.
    [Fact]
    public async Task A_run_with_no_database_passes_where_the_database_driver_cannot_load()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", "tier \"models\" {\n  statewalk \"check\" \"lamp.kdl\"\n}\n" + SampleGround.DrivenElsewhere("lamp.kdl"));
        var tool = Path.Combine(sample.Home, "tool");
        var built = Path.GetDirectoryName(WorktrackProcess.Stem)!;
        foreach (var file in Directory.EnumerateFiles(built, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(tool, Path.GetRelativePath(built, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        // As a tool update leaves a running process: Npgsql gone from disk and from the dependency manifest.
        File.Delete(Path.Combine(tool, "Npgsql.dll"));
        var depsFile = Path.Combine(tool, "testwalk.deps.json");
        var deps = JsonNode.Parse(File.ReadAllText(depsFile))!.AsObject();
        foreach (var target in deps["targets"]!.AsObject())
            foreach (var library in target.Value!.AsObject().ToList())
            {
                if (library.Key.StartsWith("Npgsql/", StringComparison.Ordinal)) target.Value!.AsObject().Remove(library.Key);
                else library.Value?["dependencies"]?.AsObject().Remove("Npgsql");
            }
        foreach (var library in deps["libraries"]!.AsObject().Where(l => l.Key.StartsWith("Npgsql/", StringComparison.Ordinal)).ToList())
            deps["libraries"]!.AsObject().Remove(library.Key);
        File.WriteAllText(depsFile, deps.ToJsonString());

        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = sample.Repo, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "exec", "--runtimeconfig", Path.Combine(tool, "testwalk.runtimeconfig.json"), "--depsfile", depsFile, Path.Combine(tool, "testwalk.dll") })
            start.ArgumentList.Add(arg);
        start.Environment["HOME"] = sample.Home;
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        Assert.True(process.ExitCode == 0, $"exit {process.ExitCode}\n{await stdout}\n{stderr}");
        Assert.Contains("\"result\":\"pass\"", await stdout);
    }
}

[Trait("Tier", "Unit")]
public sealed class RepoPlaceholderPlanTests
{
    [Fact]
    public void A_tier_s_env_run_and_models_args_take_the_repo_placeholder() =>
        TestPlanFile.Read("""
            tier "models" {
              env "TMAN_BIN" "{repo}/build/tman"
              statewalk "run" "{repo}/m.kdl" "features" "--driver" "python3 {repo}/driver.py"
            }
            """);
}
