using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using Testwalk.Engine;

namespace Testwalk.Runs;

/// <summary>
/// <see cref="IRunProcesses"/> on Linux: a session of its own for each process (<c>setsid</c>), <c>/proc</c> to see them
/// (<see cref="ProcFs"/>), a child subreaper so that an orphan stays below the runner, and <c>kill(2)</c>.
/// </summary>
public sealed class LinuxProcesses : IRunProcesses
{
    // Read one line; exec the command only if it came (EOF means the runner died first).
    private const string Gate = "read -r go || exit 1; exec \"$@\"";

    public string Launcher => "setsid";

    public ICpuPressure CpuPressure { get; } = new CpuPressure();

    public IDisposable? Adopt()
    {
        // An orphan of the run (one that left its session and lost its parent) stays this process's
        // descendant, so the teardown finds it below this process rather than across the host.
        ProcFs.BecomeChildSubreaper();
        // ...and an orphan that ends is reaped then, not left a zombie whose pid and group still read as alive.
        return OrphanReaper.Arm();
    }

    public string[] Gated(string launcher, string program, ReadOnlySpan<string> arguments) =>
        [launcher, "/bin/sh", "-c", Gate, "testwalk-test-gate", program, .. arguments];

    public void Release(Process process)
    {
        process.StandardInput.Write("go\n");
        process.StandardInput.Flush();
    }

    public LedgerProcess? Find(int pid) => ProcFs.Stat(pid) is { } stat ? new LedgerProcess(pid, stat.StartTime) : null;

    public bool Lives(LedgerProcess process) => ProcFs.Lives(process.Pid, process.StartTime);

    public void AskToStop(LedgerProcess process) => ProcFs.Signal(-process.Pid, ProcFs.SigTerm);

    /// <summary>
    /// SIGKILL to <paramref name="process"/>'s group and to the process itself while its pid still
    /// names it (same start time). Once that pid is free (.NET reaps a leader before its exit hook
    /// runs, so this is every normal exit) the group is ours only while one of this process's
    /// descendants is still in it: a group's id is not reused while it has a member, and nothing
    /// outside the group's session can join it. Otherwise it can since have been a stranger's group
    /// whose leader exited (a daemon's session). So for the run of this process
    /// (<paramref name="ownRun"/>) the group is signalled whole when a descendant is in it (the
    /// runner is a child subreaper, so what the run left in the group descends from it); a kill per
    /// member would miss a child one forks after the listing, which then holds the output pipes. For
    /// a reap of a dead run it is not: <see cref="KillMembers"/> proves its groups by the run's mark.
    /// </summary>
    public void KillGroup(LedgerProcess process, bool ownRun)
    {
        if (ProcFs.Stat(process.Pid) is { } now)
        {
            if (now.StartTime != process.StartTime) return;
            ProcFs.Signal(-process.Pid, ProcFs.SigKill);
            ProcFs.Signal(process.Pid, ProcFs.SigKill);
            return;
        }
        if (ownRun && ProcFs.Descendants(Environment.ProcessId, bornSince: process.Pid).Any(member => member.ProcessGroup == process.Pid))
            ProcFs.Signal(-process.Pid, ProcFs.SigKill);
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
                if (ProcFs.Stat(below[i].Pid) is not { } now || now.StartTime == below[i].StartTime) ProcFs.Signal(below[i].Pid, ProcFs.SigKill);
            KillGroup(process, ownRun: true);
        }
        return [.. below.Select(p => new LedgerProcess(p.Pid, p.StartTime))];
    }

    private static readonly TimeSpan StandstillWait = TimeSpan.FromSeconds(2);

    // Stops the process and all below it; each one that took the signal is in `below` as soon as it did, parents first.
    private static void StopTree(LedgerProcess process, List<ProcStat> below)
    {
        if (!Stop(process.Pid, process.StartTime)) return;
        var stopped = new HashSet<int>();
        var refused = new HashSet<int>();
        var since = Stopwatch.StartNew();
        while (since.Elapsed < StandstillWait)
        {
            var again = Moves(ProcFs.Stat(process.Pid));
            foreach (var stat in ProcFs.Descendants(process.Pid, bornSince: process.Pid))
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

        static bool Stop(int pid, long startTime) => ProcFs.Stat(pid)?.StartTime == startTime && ProcFs.Signal(pid, ProcFs.SigStop);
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
    /// <para>The run's own teardown looks only below this process, and only at processes started
    /// since its first recorded one: every process of the run descends from a recorded one. The
    /// runner is a child subreaper (<see cref="ProcFs.BecomeChildSubreaper"/>), so even a process
    /// that left its session and lost its parent is still a descendant, and only descendants have
    /// their environment read.
    /// The reap of a dead runner has no such tree left to look in: it reads every process this
    /// host started since that runner, which is the rare path.</para>
    /// </summary>
    public ImmutableArray<LedgerSurvivor> KillMembers(LedgerRecord record, bool own)
    {
        var recorded = record.Resources.OfType<LedgerProcess>().ToArray();
        // A run that started no process cannot have left one.
        if (recorded.Length == 0) return [];
        // A recorded leader's group is ours while its pid still names it. A free pid names ours only
        // among this runner's descendants: on the whole host it may be a stranger's group's id.
        var groups = recorded
            .Where(p => ProcFs.Stat(p.Pid) is { } now ? now.StartTime == p.StartTime : own)
            .Select(p => p.Pid)
            .ToHashSet();
        var unproven = own ? new HashSet<int>() : recorded.Where(p => ProcFs.Stat(p.Pid) is null).Select(p => p.Pid).ToHashSet();
        var unmarked = new Dictionary<int, List<ProcStat>>();
        var proven = new HashSet<int>();
        var candidates = own
            ? ProcFs.Descendants(Environment.ProcessId, bornSince: recorded[0].Pid)
            : ProcFs.Pids().Where(pid => pid != Environment.ProcessId).Select(ProcFs.Stat).OfType<ProcStat>()
                .Where(s => s.StartTime >= record.Runner.StartTime);
        var mark = Mark(record);
        var earlierMark = EarlierMark(record);
        // Killed is what kill(2) answered: a SIGKILL that reached a process ends it, whatever /proc still shows of it.
        var members = new List<(ProcStat Process, bool Killed, string Named)>();
        foreach (var stat in candidates)
        {
            if (stat.HasEnded) continue;
            if (groups.Contains(stat.ProcessGroup) || ProcFs.EnvironmentHolds(stat.Pid, mark) || ProcFs.EnvironmentHolds(stat.Pid, earlierMark))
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
            ProcFs.Signal(-group, ProcFs.SigKill);
            if (unmarked.Remove(group, out var rest))
                members.AddRange(rest.Select(s => (s, ProcFs.Signal(s.Pid, ProcFs.SigKill), Named(s))));
        }

        var survivors = ImmutableArray.CreateBuilder<LedgerSurvivor>();
        foreach (var (group, list) in unmarked.OrderBy(g => g.Key))
            survivors.Add(new LedgerSurvivor(
                $"process group {group} ({string.Join(", ", list.Select(s => $"{s.Pid} {s.Name}"))}): its recorded leader is gone and no member carries the run's mark, so it may be the run's or a stranger's"));
        var recordedPids = recorded.Select(p => p.Pid).ToHashSet();
        foreach (var (member, killed, named) in members)
        {
            if (ProcFs.Stat(member.Pid) is not { } now || now.StartTime != member.StartTime) continue;
            // An orphan reparented to this runner is its zombie once it dies, and .NET does not wait
            // for it; reap it. A recorded process is one .NET started, and .NET waits for it.
            if (own && now.ParentPid == Environment.ProcessId && !recordedPids.Contains(member.Pid) && ProcFs.ReapChild(member.Pid)) continue;
            if (!killed && !now.HasEnded) survivors.Add(new LedgerSurvivor($"process {named}"));
        }
        return survivors.ToImmutable();
    }

    /// <summary>A process as a finding names it: pid, name, parent and command line (<see cref="CommandLine.Shown"/>).</summary>
    private static string Named(ProcStat process)
    {
        var parent = ProcFs.Stat(process.ParentPid) is { } p ? $"{p.Pid} {p.Name}" : $"{process.ParentPid}";
        var command = CommandLine.Shown(ProcFs.Arguments(process.Pid));
        return $"{process.Pid} ({process.Name}), child of {parent}{(command.Length > 0 ? $", running `{command}`" : "")}";
    }

    private static byte[] Mark(LedgerRecord record) => Encoding.ASCII.GetBytes($"{RunLedger.RunVariable}={record.Run}");

    // A process an earlier testwalk started carries the run under the variable's earlier name.
    private static byte[] EarlierMark(LedgerRecord record) => Encoding.ASCII.GetBytes($"{Runs.EarlierNames.Of(RunLedger.RunVariable)}={record.Run}");
}
