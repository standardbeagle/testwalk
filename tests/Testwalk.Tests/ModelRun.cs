using System.Diagnostics;

namespace Testwalk.Tests;

/// <summary>statewalk on one of models/'s models, with the driver the solution built. Needs statewalk on PATH.</summary>
internal static class ModelRun
{
    // The driver the solution built beside this test assembly's configuration.
    public static string Driver(string name)
    {
        var configuration = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)).Parent!.Name;
        var dll = RepoFiles.FullPath($"models/{name}/bin/{configuration}/net10.0/{name}.dll");
        Assert.True(File.Exists(dll), $"{dll} is not built: build Testwalk.slnx");
        return dll;
    }

    // statewalk's --json report: the object from the last line that opens one at the margin.
    public static string Json(string stdout)
    {
        var lines = stdout.Split('\n');
        var start = Array.FindLastIndex(lines, l => l.StartsWith('{'));
        Assert.True(start >= 0, $"no JSON in: {stdout}");
        return string.Join('\n', lines[start..]);
    }

    /// <summary>The invariants a <c>check --json</c> found broken, by name.</summary>
    public static string[] Violated(string stdout) => [.. System.Text.Json.JsonDocument.Parse(Json(stdout)).RootElement.GetProperty("violations").EnumerateArray()
        .Where(v => v.GetProperty("kind").GetString() == "invariant").Select(v => v.GetProperty("rule").GetString()!)];

    public static async Task<(int Exit, string Stdout, string Stderr)> Statewalk(string[] args)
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
}

/// <summary>A directory of a test's own, removed with it.</summary>
internal sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("testwalk-model-").FullName;

    public void Dispose()
    {
        // Windows deletes no read-only file, and git's objects are.
        if (OperatingSystem.IsWindows())
            foreach (var file in new DirectoryInfo(Path).EnumerateFiles("*", SearchOption.AllDirectories)) file.IsReadOnly = false;
        try { Directory.Delete(Path, recursive: true); }
        catch (IOException) { }
    }
}
