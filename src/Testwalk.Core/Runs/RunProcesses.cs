using System.Collections.Immutable;
using System.Diagnostics;
using Testwalk.Engine;

namespace Testwalk.Runs;

/// <summary>
/// How a system owns the processes a run starts: each begins in a group of its own and only once the run's ledger names it,
/// every process that belongs to the run can be found, and all of them can be ended. What a system calls a group, and what
/// makes an orphan findable, is its implementation's; the ledger, the runner and the warm server ask here.
/// </summary>
public interface IRunProcesses
{
    /// <summary>The program that puts a process in a group of its own, a bare name on <c>PATH</c>.</summary>
    string Launcher { get; }

    /// <summary>The host's CPU stall, which a tier's times are judged with.</summary>
    ICpuPressure CpuPressure { get; }

    /// <summary>From now on this process is a run's runner: what the run leaves behind stays findable until the result is disposed.</summary>
    IDisposable? Adopt();

    /// <summary>
    /// The command line that starts <paramref name="program"/> through <paramref name="launcher"/> in a group of its own
    /// and holds it until <see cref="Release"/>. It ends without running the program if the runner dies first.
    /// </summary>
    string[] Gated(string launcher, string program, ReadOnlySpan<string> arguments);

    /// <summary>Lets a process started with <see cref="Gated"/> run its program: the ledger names it now.</summary>
    void Release(Process process);

    /// <summary>The process <paramref name="pid"/> names now, or null when there is none.</summary>
    LedgerProcess? Find(int pid);

    /// <summary>Whether <paramref name="process"/> still runs, and its pid has not passed to another one.</summary>
    bool Lives(LedgerProcess process);

    /// <summary>Asks <paramref name="process"/> and its group to stop, which they may do in their own time.</summary>
    void AskToStop(LedgerProcess process);

    /// <summary>Kills <paramref name="process"/> and its group; <paramref name="ownRun"/> when this process is the runner that started it.</summary>
    void KillGroup(LedgerProcess process, bool ownRun);

    /// <summary>Kills <paramref name="process"/> and every process below it, whatever group it is in; returns those below it.</summary>
    IReadOnlyList<LedgerProcess> KillTree(LedgerProcess process);

    /// <summary>Kills every live process of the run, and returns those that are neither gone nor going.</summary>
    ImmutableArray<LedgerSurvivor> KillMembers(LedgerRecord record, bool own);
}

/// <summary>This host's <see cref="IRunProcesses"/>.</summary>
public static class RunProcesses
{
    public static IRunProcesses Host { get; } = new LinuxProcesses();
}
