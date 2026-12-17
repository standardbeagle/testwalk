

namespace Testwalk.Runs;

/// <summary>
/// The exits tman keeps for itself (<c>tman help run</c>): it stopped the command it ran, so the
/// command gave no answer about the change. Every reader of a supervised command's exit asks here
/// first (the command judges, the land gates through <c>worktrack land</c>, the admission hold),
/// so a busy or stalled host is never read as a red change. A command's own exit that happens to
/// share one of these codes is read as tman's: the cost is an uncharged retry, where the other
/// reading would rewind good work.
/// </summary>
public static class TmanExit
{
    /// <summary>tman stopped the run: <c>tman kill</c>, <c>--replace</c>, or its queue timeout.</summary>
    public const int Stopped = 75;

    /// <summary>The line tman prints when its queue timeout passed with no room.</summary>
    public const string QueueTimeoutLine = "tman: queue timeout ";

    private static readonly IReadOnlyDictionary<int, (FaultKind Kind, string Why)> Reserved = new Dictionary<int, (FaultKind, string)>
    {
        [74] = (FaultKind.ToolCrashed, "tman could not write its run store"),
        [124] = (FaultKind.Deadline, "tman stopped the command at its max-time"),
        [125] = (FaultKind.Stall, "tman stopped the command for a stall"),
        [126] = (FaultKind.ToolCrashed, "tman culled the command past its max-mem, max-cpu or limit-mem"),
        [127] = (FaultKind.BinaryMissing, "tman could not start the command (missing, or a bad flag or config)"),
        [130] = (FaultKind.HostBusy, "tman was interrupted or the run's name is held by another run"),
    };

    public static bool IsReserved(int exitCode) => exitCode == Stopped || Reserved.ContainsKey(exitCode);

    /// <summary>tman's answer for <paramref name="exitCode"/>, read with the output it ended on; null when the exit is not tman's.</summary>
    public static ExitJudgement? Judge(int exitCode, string outputTail)
    {
        if (exitCode == Stopped)
        {
            return outputTail.Contains(QueueTimeoutLine, StringComparison.Ordinal)
                ? new ExitJudgement(FaultKind.HostBusy, $"tman exited {exitCode}: its queue timeout passed with no room")
                : new ExitJudgement(FaultKind.ToolCrashed, $"tman exited {exitCode}: it stopped the run without a queue timeout (tman kill or --replace)");
        }
        return Reserved.TryGetValue(exitCode, out var answer) ? new ExitJudgement(answer.Kind, $"tman exited {exitCode}: {answer.Why}") : null;
    }
}

/// <summary>What kind of fault stopped a supervised command: the host's or the tool's, never the change's.</summary>
public enum FaultKind { BinaryMissing, ToolCrashed, HostBusy, Deadline, Stall }

/// <summary>tman's answer for an exit it keeps: the fault's kind and a sentence naming it.</summary>
public sealed record ExitJudgement(FaultKind Kind, string Detail);
