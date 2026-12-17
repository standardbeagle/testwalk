using Testwalk.Reports;

namespace Testwalk.Git;

/// <summary>
/// Git for the checks: one process per question, output bounded, a failure named with its
/// command and stderr. Paths come back unquoted (<c>core.quotepath=off</c>) so a tracked name is
/// the name on disk.
/// </summary>
public static class GitRunner
{
    private static readonly int[] ExitOk = [0];

    public static Task<string> RunAsync(string repo, IReadOnlyList<string> args, CancellationToken ct) =>
        RunAsync(repo, args, ExitOk, ct);

    /// <summary>
    /// Runs git and returns stdout. <paramref name="acceptedExitCodes"/> names the non-zero exits
    /// that are answers (git grep exits 1 for "no match"); any other exit is a failure.
    /// </summary>
    public static async Task<string> RunAsync(
        string repo, IReadOnlyList<string> args, IReadOnlyCollection<int> acceptedExitCodes, CancellationToken ct)
    {
        var argv = new List<string> { "git", "-c", "core.quotepath=off" };
        argv.AddRange(args);
        var output = await BoundedProcess.RunAsync(repo, argv, BoundedProcess.DefaultMaxOutputBytes, ct);
        if (!acceptedExitCodes.Contains(output.ExitCode))
        {
            throw new CheckUnreadableException(
                $"git {string.Join(' ', args)} exited {output.ExitCode} in {repo}: {output.Stderr.Trim()}");
        }
        return output.Stdout;
    }
}
