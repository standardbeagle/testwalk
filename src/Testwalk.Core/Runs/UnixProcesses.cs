using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using Testwalk.Engine;

namespace Testwalk.Runs;

/// <summary>
/// <see cref="IRunProcesses"/> where a process has a session, a process group and signals: Linux and macOS. Each process of
/// the run leads a session of its own, and is found again by its group, its parents or the run's mark in its environment.
/// How processes are listed, and what becomes of an orphan, is each system's own.
/// </summary>
public abstract class UnixProcesses : IRunProcesses
{
    // Read one line; exec the command only if it came (EOF means the runner died first).
    private const string Gate = "read -r go || exit 1; exec \"$@\"";

    /// <summary>SIGSTOP's number, which the systems do not share.</summary>
    protected abstract int StopSignal { get; }

    /// <summary>Whether an orphan of the run stays below this process, so that the run's own teardown need look nowhere else.</summary>
    protected abstract bool OrphansStayBelow { get; }

    /// <summary>The process <paramref name="pid"/> names now, or null when there is none.</summary>
    protected abstract ProcStat? Stat(int pid);

    /// <summary>Every process of the host.</summary>
    protected abstract IEnumerable<ProcStat> All();

    /// <summary>Every process below <paramref name="root"/>, parents before their children, of those started since <paramref name="bornSince"/> was.</summary>
    protected abstract List<ProcStat> Below(int root, int bornSince);

    /// <summary>Whether the group of <paramref name="process"/>, which this process started and which has ended, still holds what it left.</summary>
    protected abstract bool GroupIsOurs(LedgerProcess process);

    /// <summary>SIGKILL to every member of <paramref name="group"/>, one forked meanwhile among them.</summary>
    protected virtual void KillWhole(int group) => ProcFs.Signal(-group, ProcFs.SigKill);

    /// <summary>Whether the environment of <paramref name="pid"/> holds the whole entry <paramref name="entry"/>.</summary>
    protected abstract bool EnvironmentHolds(int pid, ReadOnlySpan<byte> entry);

    /// <summary>The arguments <paramref name="pid"/> was started with; empty when they cannot be read.</summary>
    protected abstract string[] Arguments(int pid);

    /// <summary>The command that puts itself in a new session and becomes the command that follows it.</summary>
    protected abstract string[] IntoOwnSession(ProcessStartInfo start);

    public abstract ICpuPressure CpuPressure { get; }

    public abstract string? Missing();

    public virtual long? ResidentBytes() => null;

    public virtual TimeSpan? EndedProcessorTime() => null;

    public abstract IDisposable? Adopt();

    public void Hold(ProcessStartInfo start)
    {
        string[] held = [.. IntoOwnSession(start), "/bin/sh", "-c", Gate, "testwalk-test-gate", start.FileName, .. start.ArgumentList];
        start.FileName = held[0];
        start.ArgumentList.Clear();
        foreach (var argument in held.AsSpan(1)) start.ArgumentList.Add(argument);
    }

    public LedgerProcess? Started(Process process) => Find(process.Id);

    public void Release(Process process, LedgerProcess recorded)
    {
        process.StandardInput.Write("go\n");
        process.StandardInput.Flush();
    }

    public LedgerProcess? Find(int pid) => Stat(pid) is { } stat ? new LedgerProcess(pid, stat.StartTime) : null;

    public bool Lives(LedgerProcess process) => Stat(process.Pid) is { HasEnded: false } now && now.StartTime == process.StartTime;

    public bool AskToStop(LedgerProcess process) => ProcFs.Signal(-process.Pid, ProcFs.SigTerm);

    /// <summary>
    /// SIGKILL to <paramref name="process"/>'s group and to the process itself while its pid still
    /// names it (same start time). Once that pid is free (.NET reaps a leader before its exit hook
    /// runs, so this is every normal exit) the group is ours only while a process of the run
    /// is still in it: a group's id is not reused while it has a member, and nothing
    /// outside the group's session can join it. Otherwise it can since have been a stranger's group
    /// whose leader exited (a daemon's session). So for the run of this process
    /// (<paramref name="ownRun"/>) the group is signalled whole when it is still ours (<see cref="GroupIsOurs"/>); a kill per
    /// member would miss a child one forks after the listing, which then holds the output pipes. For
    /// a reap of a dead run it is not: <see cref="KillMembers"/> proves its groups by the run's mark.
    /// </summary>
    public void KillGroup(LedgerProcess process, bool ownRun)
    {
        if (Stat(process.Pid) is { } now)
        {
            if (now.StartTime != process.StartTime) return;
            KillWhole(process.Pid);
            ProcFs.Signal(process.Pid, ProcFs.SigKill);
            return;
        }
        if (ownRun && GroupIsOurs(process))
            KillWhole(process.Pid);
    }

    /// <summary>
    /// SIGKILL to <paramref name="process"/>, its group and every process below it, those that made a session of
    /// their own among them: what a stopped piece of work started holds its memory for as long as it lives, whatever
    /// group it is in. They are stopped (SIGSTOP) until a listing finds no new one and all of them at a standstill, and
    /// only then killed: a child forked after a listing would otherwise lose its parent, and with it the only sign of
    /// whose it was. One whose parent had exited before is not below the process any more: the run's teardown finds that
    /// one by its mark. A process that takes no signal from us (another user's) is not waited for, and none longer than
    /// <see cref="StandstillWait"/>; whatever happens, what was stopped is killed. Returns the processes below it that it killed.
    /// </summary>
    public IReadOnlyList<LedgerProcess> KillTree(LedgerProcess process)
    {
        var below = new List<ProcStat>();
        try
        {
            StopTree(process, below);
        }
        finally
        {
            // Children first: the kernel wakes a stopped process group when its parent's death orphans it.
            // An unreadable stat is no sign that it is gone, and what we stopped keeps its pid until it is killed.
            for (var i = below.Count - 1; i >= 0; i--)
                if (Stat(below[i].Pid) is not { } now || now.StartTime == below[i].StartTime) ProcFs.Signal(below[i].Pid, ProcFs.SigKill);
            KillGroup(process, ownRun: true);
        }
        return [.. below.Select(p => new LedgerProcess(p.Pid, p.StartTime))];
    }

    protected static readonly TimeSpan StandstillWait = TimeSpan.FromSeconds(2);

    // Stops the process and all below it; each one that took the signal is in `below` as soon as it did, parents first.
    private void StopTree(LedgerProcess process, List<ProcStat> below)
    {
        if (!Stop(process.Pid, process.StartTime)) return;
        var stopped = new HashSet<int>();
        var refused = new HashSet<int>();
        var since = Stopwatch.StartNew();
        while (since.Elapsed < StandstillWait)
        {
            var again = Moves(Stat(process.Pid));
            foreach (var stat in Below(process.Pid, bornSince: process.Pid))
            {
                if (stat.HasEnded || refused.Contains(stat.Pid)) continue;
                if (stopped.Contains(stat.Pid))
                {
                    again |= Moves(stat);
                }
                else if (Stop(stat.Pid, stat.StartTime))
                {
                    stopped.Add(stat.Pid);
                    below.Add(stat);
                    again = true;
                }
                else
                {
                    refused.Add(stat.Pid);
                }
            }
            if (!again) return;
            Thread.Sleep(1);
        }

        bool Stop(int pid, long startTime) => Stat(pid)?.StartTime == startTime && ProcFs.Signal(pid, StopSignal);
        static bool Moves(ProcStat? stat) => stat is { HasEnded: false, State: not ('T' or 't') };
    }

    /// <summary>
    /// Kills every live process of the run: one in a recorded group, or one carrying the run's mark
    /// (a descendant that made its own session left the group, not the environment its run gave
    /// it). Returns those that are neither gone nor going.
    /// <para>A reap of a dead run cannot take a free leader pid's group as the run's: it may be a
    /// stranger's. One member carrying the mark proves it the run's (its id was never free while that
    /// member was in it), and the group is killed whole, members without the mark among them (a
    /// test may start a process with an environment of its own). A group with live members none of
    /// which carries the mark is named as a possible survivor, so its ledger is kept.</para>
    /// <para>Where an orphan stays below the runner (<see cref="OrphansStayBelow"/>), the run's own teardown looks only
    /// there, and only at processes started since its first recorded one: every process of the run descends from a
    /// recorded one, and only descendants have their environment read.
    /// The reap of a dead runner has no such tree left to look in, and a system without a subreaper never has: they read
    /// every process this host started since that runner.</para>
    /// </summary>
    public ImmutableArray<LedgerSurvivor> KillMembers(LedgerRecord record, bool own)
    {
        var recorded = record.Resources.OfType<LedgerProcess>().ToArray();
        // A run that started no process cannot have left one.
        if (recorded.Length == 0) return [];
        // A recorded leader's group is ours while its pid still names it. A free pid names ours only
        // among this runner's descendants: on the whole host it may be a stranger's group's id.
        var below = own && OrphansStayBelow;
        var groups = recorded
            .Where(p => Stat(p.Pid) is { } now ? now.StartTime == p.StartTime : below)
            .Select(p => p.Pid)
            .ToHashSet();
        var unproven = below ? new HashSet<int>() : recorded.Where(p => Stat(p.Pid) is null).Select(p => p.Pid).ToHashSet();
        var unmarked = new Dictionary<int, List<ProcStat>>();
        var proven = new HashSet<int>();
        var candidates = below
            ? Below(Environment.ProcessId, bornSince: recorded[0].Pid)
            : All().Where(s => s.Pid != Environment.ProcessId && s.StartTime >= record.Runner.StartTime);
        var mark = Mark(record);
        var earlierMark = EarlierMark(record);
        // Killed is what kill(2) answered: a SIGKILL that reached a process ends it, whatever /proc still shows of it.
        var members = new List<(ProcStat Process, bool Killed, string Named)>();
        foreach (var stat in candidates)
        {
            if (stat.HasEnded) continue;
            if (groups.Contains(stat.ProcessGroup) || EnvironmentHolds(stat.Pid, mark) || EnvironmentHolds(stat.Pid, earlierMark))
            {
                var named = Named(stat);
                members.Add((stat, ProcFs.Signal(stat.Pid, ProcFs.SigKill), named));
                if (unproven.Contains(stat.ProcessGroup)) proven.Add(stat.ProcessGroup);
            }
            else if (unproven.Contains(stat.ProcessGroup))
            {
                if (!unmarked.TryGetValue(stat.ProcessGroup, out var list)) unmarked[stat.ProcessGroup] = list = [];
                list.Add(stat);
            }
        }
        foreach (var group in proven)
        {
            KillWhole(group);
            if (unmarked.Remove(group, out var rest))
                members.AddRange(rest.Select(s => (s, ProcFs.Signal(s.Pid, ProcFs.SigKill), Named(s))));
        }

        var survivors = ImmutableArray.CreateBuilder<LedgerSurvivor>();
        // What a step's end has just killed may not be gone yet, and a run's own teardown does not call that a survivor.
        var since = Stopwatch.StartNew();
        while (own && since.Elapsed < StandstillWait && unmarked.Values.Any(list => list.Any(LivesYet))) Thread.Sleep(1);
        foreach (var (group, list) in unmarked.Where(g => !own || g.Value.Any(LivesYet)).OrderBy(g => g.Key))
            survivors.Add(new LedgerSurvivor(
                $"process group {group} ({string.Join(", ", list.Select(s => $"{s.Pid} {s.Name}"))}): its recorded leader is gone and no member carries the run's mark, so it may be the run's or a stranger's"));
        var recordedPids = recorded.Select(p => p.Pid).ToHashSet();
        foreach (var (member, killed, named) in members)
        {
            if (Stat(member.Pid) is not { } now || now.StartTime != member.StartTime) continue;
            // An orphan reparented to this runner is its zombie once it dies, and .NET does not wait
            // for it; reap it. A recorded process is one .NET started, and .NET waits for it.
            if (own && now.ParentPid == Environment.ProcessId && !recordedPids.Contains(member.Pid) && ProcFs.ReapChild(member.Pid)) continue;
            if (!killed && !now.HasEnded) survivors.Add(new LedgerSurvivor($"process {named}"));
        }
        return survivors.ToImmutable();
    }

    /// <summary>A process as a finding names it: pid, name, parent and command line (<see cref="CommandLine.Shown"/>).</summary>
    private string Named(ProcStat process)
    {
        var parent = Stat(process.ParentPid) is { } p ? $"{p.Pid} {p.Name}" : $"{process.ParentPid}";
        var command = CommandLine.Shown(Arguments(process.Pid));
        return $"{process.Pid} ({process.Name}), child of {parent}{(command.Length > 0 ? $", running `{command}`" : "")}";
    }

    private bool LivesYet(ProcStat process) => Lives(new LedgerProcess(process.Pid, process.StartTime));

    private static byte[] Mark(LedgerRecord record) => Encoding.ASCII.GetBytes($"{RunLedger.RunVariable}={record.Run}");

    // A process an earlier testwalk started carries the run under the variable's earlier name.
    private static byte[] EarlierMark(LedgerRecord record) => Encoding.ASCII.GetBytes($"{Runs.EarlierNames.Of(RunLedger.RunVariable)}={record.Run}");
}
