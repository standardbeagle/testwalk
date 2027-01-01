using System.Diagnostics;
using Testwalk.Engine;

namespace Testwalk.Runs;

/// <summary>
/// <see cref="IRunProcesses"/> on Linux: <c>setsid</c> for the session, <c>/proc</c> to see processes (<see cref="ProcFs"/>),
/// and a child subreaper, so that an orphan stays below the runner.
/// </summary>
public sealed class LinuxProcesses : UnixProcesses
{
    private const string Launcher = "setsid";

    protected override int StopSignal => ProcFs.SigStop;

    protected override bool OrphansStayBelow => true;

    public override ICpuPressure CpuPressure { get; } = new CpuPressure();

    public override string? Missing() => Setsid() is null
        ? $"{HostTools.NotOnPath(Launcher)}. The runner starts each process in its own session with it"
        : null;

    public override long? ResidentBytes() =>
        ProcFs.Descendants(Environment.ProcessId, bornSince: Environment.ProcessId).Sum(p => p.ResidentPages) * Environment.SystemPageSize;

    public override TimeSpan? EndedProcessorTime() => ProcFs.ReapedTime(Environment.ProcessId);

    public override IDisposable? Adopt()
    {
        // An orphan of the run (one that left its session and lost its parent) stays this process's
        // descendant, so the teardown finds it below this process rather than across the host.
        ProcFs.BecomeChildSubreaper();
        // ...and an orphan that ends is reaped then, not left a zombie whose pid and group still read as alive.
        return OrphanReaper.Arm();
    }

    protected override string[] IntoOwnSession(ProcessStartInfo start) => [Setsid() ?? Launcher];

    protected override ProcStat? Stat(int pid) => ProcFs.Stat(pid);

    protected override IEnumerable<ProcStat> All() => ProcFs.Pids().Select(ProcFs.Stat).OfType<ProcStat>();

    protected override List<ProcStat> Below(int root, int bornSince) => ProcFs.Descendants(root, bornSince);

    // The runner is a child subreaper, so what the run left in the group descends from it.
    protected override bool GroupIsOurs(LedgerProcess process) =>
        ProcFs.Descendants(Environment.ProcessId, bornSince: process.Pid).Any(member => member.ProcessGroup == process.Pid);

    protected override bool EnvironmentHolds(int pid, ReadOnlySpan<byte> entry) => ProcFs.EnvironmentHolds(pid, entry);

    protected override string[] Arguments(int pid) => ProcFs.Arguments(pid);

    // On this process's PATH: the one the command is given may not reach it.
    private static string? Setsid() => ProgramPath.Resolve(Launcher, "/", Environment.GetEnvironmentVariable("PATH"));
}
