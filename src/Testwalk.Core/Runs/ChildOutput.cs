namespace Testwalk.Runs;

/// <summary>
/// What a check or a gate says of a child process it ran (a project's test command, statewalk, a
/// browser install): its exit and what it printed, whole while that fits in <see cref="ExcerptBytes"/>;
/// past it, the first and last parts (<see cref="Excerpt"/>) and the file the whole is kept in. A
/// finding is copied into the step's report, its run's output and, when the step rewinds, the cause a
/// later turn is handed, so a child that printed megabytes made every one of them megabytes: one
/// test step's finding inlined its whole test run (3 MB), and the rewound fix turn's prompt was refused
/// as too long at every attempt.
/// <para>The whole is kept in the directory <see cref="Variable"/> names, which a command step sets to
/// its run directory's <see cref="Directory"/>, so it sits beside the step's own output log; a check
/// run outside a step keeps it under the system's temporary directory.</para>
/// </summary>
public static class ChildOutput
{
    /// <summary>
    /// The most of a child's output a finding or a gate's detail quotes: enough for a failing test's
    /// report and the run's summary at the end, small enough that a check's report of a few findings
    /// stays far inside a prompt's budget for a source (<see cref="Prompts.PromptSources.BudgetBytes"/>).
    /// </summary>
    public const int ExcerptBytes = 8 * 1024;

    /// <summary>The directory a child's whole output is kept in when it is cut; a command step sets it.</summary>
    public const string Variable = "WORKTRACK_KEEP_OUTPUT";

    /// <summary>The directory under a command step's run directory that <see cref="Variable"/> names.</summary>
    public const string Directory = "child-output";

    /// <summary>
    /// <c>exit N: </c> and what the child printed, whole when it fits, else its excerpt naming the file
    /// the whole was written to (<paramref name="name"/> starts the file's name: the command or tool).
    /// </summary>
    public static string Cite(int exitCode, string printed, string name) => $"exit {exitCode}: {Quote(printed, name)}";

    /// <summary>What a child printed, whole when it fits, else its excerpt naming the file the whole was written to.</summary>
    public static string Quote(string printed, string name) =>
        Excerpt.Bytes(printed) <= ExcerptBytes
            ? printed
            : Excerpt.HeadAndTail(printed, ExcerptBytes, $"All it printed is kept in `{Keep(printed, name)}`; read it for what is cut.");

    private static string Keep(string printed, string name)
    {
        var directory = Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } set
            ? set
            : Path.Combine(Path.GetTempPath(), "worktrack-child-output");
        System.IO.Directory.CreateDirectory(directory);
        var safe = new string([.. name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-')]).Trim('-');
        if (safe.Length > 40) safe = safe[..40];
        var path = Path.Combine(directory, $"{(safe.Length == 0 ? "output" : safe)}-{Guid.NewGuid():N}.log");
        File.WriteAllText(path, printed);
        return Path.GetFullPath(path);
    }
}
