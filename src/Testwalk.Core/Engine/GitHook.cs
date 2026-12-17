using System.Collections.Immutable;
using Testwalk.Git;
using Testwalk.Reports;

namespace Testwalk.Engine;

/// <summary>
/// <c>testwalk hook install|uninstall</c>: a git pre-commit hook that runs <c>testwalk fast --staged</c> from the
/// directory holding the test file, so each commit runs the model checks it reaches. Opt-in, one per repository
/// (worktrees share it; <c>core.hooksPath</c> is honoured). A pre-commit hook testwalk did not write is left alone.
/// </summary>
public static class GitHook
{
    public const string Marker = "# testwalk pre-commit hook";

    public static async Task<int> RunAsync(ImmutableArray<string> args, string workingDirectory, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        if (args is not ["install" or "uninstall"])
        {
            await stderr.WriteLineAsync("testwalk: hook takes install or uninstall");
            return CheckExitCodes.Usage;
        }
        string hooks, root;
        try
        {
            root = (await GitRunner.RunAsync(workingDirectory, ["rev-parse", "--show-toplevel"], ct)).Trim();
            hooks = Path.GetFullPath((await GitRunner.RunAsync(workingDirectory, ["rev-parse", "--git-path", "hooks"], ct)).Trim(), workingDirectory);
        }
        catch (CheckUnreadableException e)
        {
            await stderr.WriteLineAsync($"testwalk: hook needs a git repository: {e.Message}");
            return CheckExitCodes.Usage;
        }
        var hook = Path.Combine(hooks, "pre-commit");
        var ours = File.Exists(hook) && (await File.ReadAllTextAsync(hook, ct)).Contains(Marker, StringComparison.Ordinal);
        if (args[0] == "uninstall")
        {
            if (ours) File.Delete(hook);
            await stderr.WriteLineAsync(ours ? $"testwalk: removed {hook}" : $"testwalk: {hook} is not testwalk's; nothing removed");
            return CheckExitCodes.Pass;
        }
        if (File.Exists(hook) && !ours)
        {
            await stderr.WriteLineAsync($"testwalk: {hook} exists and is not testwalk's; add this line to it instead:\n  {Line(root, workingDirectory)}");
            return CheckExitCodes.Usage;
        }
        if (!File.Exists(ModuleMap.PathIn(workingDirectory)))
        {
            await stderr.WriteLineAsync($"testwalk: there is no {ModuleMap.TestwalkFileName} or {TestPlan.FileName} here; run hook install where it is");
            return CheckExitCodes.Usage;
        }
        Directory.CreateDirectory(hooks);
        await File.WriteAllTextAsync(hook, Script(root, workingDirectory), ct);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        await stderr.WriteLineAsync($"testwalk: installed {hook}: each commit runs `testwalk fast --staged` (skip one with `git commit --no-verify`)");
        return CheckExitCodes.Pass;
    }

    private static string Line(string root, string workingDirectory)
    {
        var relative = Path.GetRelativePath(root, workingDirectory).Replace('\\', '/');
        var cd = relative == "." ? "cd \"$(git rev-parse --show-toplevel)\"" : $"cd \"$(git rev-parse --show-toplevel)/{relative}\"";
        return $"{cd} && testwalk fast --staged --events none";
    }

    public static string Script(string root, string workingDirectory) => $$"""
        #!/bin/sh
        {{Marker}}: the model checks and fast tiers this commit reaches.
        # Installed by `testwalk hook install`; removed by `testwalk hook uninstall`. Skip once: git commit --no-verify.
        command -v testwalk >/dev/null 2>&1 || { echo "testwalk is not on PATH; the pre-commit checks did not run" >&2; exit 0; }
        {{Line(root, workingDirectory).Replace(" && ", " || exit 1\nexec ")}}

        """.Replace("\r", "");
}
