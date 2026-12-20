using System.Diagnostics;
using System.Text.Json;

namespace Testwalk.Tests;

/// <summary>
/// models/batches.kdl, the batch lifecycle, holds its invariants, and every scenario statewalk generates from it
/// passes through the real BatchQueue (models/BatchesDriver, built with the solution). Needs statewalk on PATH.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class BatchesModelTests
{
    private static string Model => RepoFiles.FullPath("models/batches.kdl");

    [Fact]
    public async Task The_model_holds_its_invariants_with_no_deadlock()
    {
        using var temp = new TempDir();

        var (exit, stdout, stderr) = await Statewalk(["check", Model, "--out", temp.Path, "--json"]);

        Assert.True(exit == 0, $"{stdout}\n{stderr}");
        Assert.True(JsonDocument.Parse(Json(stdout)).RootElement.GetProperty("ok").GetBoolean(), stdout);
    }

    [Fact]
    public async Task Every_generated_scenario_passes_through_the_real_queue()
    {
        using var temp = new TempDir();
        var features = System.IO.Path.Combine(temp.Path, "features");
        var (genExit, genOut, genErr) = await Statewalk(["gen", Model, "--out", features]);
        Assert.True(genExit == 0, $"{genOut}\n{genErr}");

        var (exit, stdout, stderr) = await Statewalk(["run", Model, features, "--driver", $"dotnet {Driver()}", "--json"]);

        var scenarios = JsonDocument.Parse(Json(stdout)).RootElement.GetProperty("scenarios").EnumerateArray().ToArray();
        var failed = scenarios.Where(s => s.GetProperty("outcome").GetString() != "pass").Select(s => s.GetRawText()).ToArray();
        Assert.True(failed.Length == 0, $"{failed.Length} of {scenarios.Length} did not pass:\n{string.Join("\n", failed.Take(4))}\n{stderr}");
        Assert.True(scenarios.Length > 20, $"only {scenarios.Length} scenarios");
        Assert.True(exit == 0, $"{stdout}\n{stderr}");
    }

    // The driver the solution built beside this test assembly's configuration.
    private static string Driver()
    {
        var configuration = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)).Parent!.Name;
        var dll = RepoFiles.FullPath($"models/BatchesDriver/bin/{configuration}/net10.0/BatchesDriver.dll");
        Assert.True(File.Exists(dll), $"{dll} is not built: build Testwalk.slnx");
        return dll;
    }

    // statewalk's --json report: the object from the last line that opens one at the margin.
    private static string Json(string stdout)
    {
        var lines = stdout.Split('\n');
        var start = Array.FindLastIndex(lines, l => l.StartsWith('{'));
        Assert.True(start >= 0, $"no JSON in: {stdout}");
        return string.Join('\n', lines[start..]);
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> Statewalk(string[] args)
    {
        var start = new ProcessStartInfo("statewalk") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = RepoFiles.Root };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        return (process.ExitCode, await stdout, await stderr);
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("testwalk-batches-model-").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
        }
    }
}
