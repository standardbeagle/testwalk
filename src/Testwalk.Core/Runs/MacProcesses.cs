using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Testwalk.Engine;

namespace Testwalk.Runs;

/// <summary>
/// <see cref="IRunProcesses"/> on macOS: <c>sysctl(3)</c> lists the processes. There is no subreaper, so launchd takes an orphan,
/// and the run finds it by its group or by the run's mark in its environment. macOS hides the environment of its own programs
/// (<c>/bin/sleep</c>) while System Integrity Protection is on: such a one that also left its session and lost its parent is not found.
/// </summary>
public sealed class MacProcesses : UnixProcesses
{
    // macOS has no setsid(1). Its perl calls setsid(2) and becomes the command in the same pid, as setsid(1) does.
    private const string Perl = "/usr/bin/perl";
    private const string NewSession = "delete $ENV{PERL_BADLANG}; defined POSIX::setsid() or die \"setsid: $!\\n\"; exec { $ARGV[0] } @ARGV or die \"$ARGV[0]: $!\\n\"";

    // The ended processes whose group was ended after them. From then on the group's id may be a stranger's.
    private readonly ConcurrentDictionary<LedgerProcess, bool> _groupEnded = new();

    protected override int StopSignal => 17;

    protected override bool OrphansStayBelow => false;

    public override ICpuPressure CpuPressure { get; } = new NoCpuPressure();

    public override string? Missing() => File.Exists(Perl) ? null : $"{Perl} is not on this Mac, though macOS comes with it. The runner starts each process in its own session with it";

    public override IDisposable? Adopt() => null;

    protected override string[] IntoOwnSession(ProcessStartInfo start)
    {
        // A locale this Mac lacks is no reason for perl to print a warning among the command's output.
        start.Environment["PERL_BADLANG"] = "0";
        return [Perl, "-MPOSIX", "-e", NewSession];
    }

    // Asked as soon as the process has ended, before its pid can come round again; and only that once.
    protected override bool GroupIsOurs(LedgerProcess process) =>
        _groupEnded.TryAdd(process, true) && All().Any(s => s.ProcessGroup == process.Pid && s.StartTime >= process.StartTime);

    // macOS signals the members it listed, so a child that one forks meanwhile lives on: again, until none is left.
    protected override void KillWhole(int group)
    {
        var since = Stopwatch.StartNew();
        do base.KillWhole(group);
        while (All().Any(s => s.ProcessGroup == group && !s.HasEnded) && since.Elapsed < StandstillWait);
    }

    protected override ProcStat? Stat(int pid)
    {
        var read = Read([Kern, KernProc, KernProcPid, pid]);
        return read.Length >= KinfoSize ? Parse(read) : null;
    }

    protected override IEnumerable<ProcStat> All()
    {
        var read = Read([Kern, KernProc, KernProcAll, 0]);
        for (var at = 0; at + KinfoSize <= read.Length; at += KinfoSize) yield return Parse(read.AsSpan(at, KinfoSize));
    }

    protected override List<ProcStat> Below(int root, int bornSince)
    {
        var children = All().ToLookup(s => s.ParentPid);
        var found = new List<ProcStat>();
        var pending = new Queue<int>([root]);
        while (pending.TryDequeue(out var parent))
        {
            // The kernel is its own parent.
            foreach (var child in children[parent].Where(c => c.Pid != parent))
            {
                found.Add(child);
                pending.Enqueue(child.Pid);
            }
        }
        return found;
    }

    protected override bool EnvironmentHolds(int pid, ReadOnlySpan<byte> entry)
    {
        var (_, environment) = ArgumentsAndEnvironment(pid);
        return ProcFs.HoldsEntry(environment, entry);
    }

    protected override string[] Arguments(int pid) => ArgumentsAndEnvironment(pid).Arguments;

    // KERN_PROCARGS2: the argument count, the program's path, zeros up to a boundary, then the arguments and the environment, each ended by a zero.
    private static (string[] Arguments, byte[] Environment) ArgumentsAndEnvironment(int pid)
    {
        var read = Read([Kern, KernProcArgs2, pid]);
        if (read.Length <= sizeof(int)) return ([], []);
        var count = BinaryPrimitives.ReadInt32LittleEndian(read);
        var at = Array.IndexOf(read, (byte)0, sizeof(int));
        while (at >= 0 && at < read.Length && read[at] == 0) at++;
        var arguments = new List<string>();
        while (at >= 0 && at < read.Length && arguments.Count < count)
        {
            var end = Array.IndexOf(read, (byte)0, at);
            if (end < 0) end = read.Length;
            arguments.Add(Encoding.UTF8.GetString(read, at, end - at));
            at = end + 1;
        }
        return ([.. arguments], at >= 0 && at < read.Length ? read[at..] : []);
    }

    // struct kinfo_proc of <sys/sysctl.h>, the same on both of Apple's 64-bit processors.
    private const int KinfoSize = 648;

    private static ProcStat Parse(ReadOnlySpan<byte> kinfo)
    {
        var started = BinaryPrimitives.ReadInt64LittleEndian(kinfo) * 1_000_000 + BinaryPrimitives.ReadInt32LittleEndian(kinfo[8..]);
        var flags = BinaryPrimitives.ReadInt32LittleEndian(kinfo[32..]);
        const int Exiting = 0x2000;
        var state = kinfo[36] switch { 4 => 'T', 5 => 'Z', _ => (flags & Exiting) != 0 ? 'X' : 'R' };
        var name = kinfo.Slice(243, 17);
        return new ProcStat(BinaryPrimitives.ReadInt32LittleEndian(kinfo[40..]), BinaryPrimitives.ReadInt32LittleEndian(kinfo[560..]),
            BinaryPrimitives.ReadInt32LittleEndian(kinfo[564..]), state, 0, started, 0, 0,
            Encoding.UTF8.GetString(name[..(name.IndexOf((byte)0) is >= 0 and var end ? end : name.Length)]));
    }

    private const int Kern = 1;
    private const int KernProc = 14;
    private const int KernProcAll = 0;
    private const int KernProcPid = 1;
    private const int KernProcArgs2 = 49;
    private const int NoMemory = 12;

    // What sysctl answers, or nothing: a process may be gone, or be one we may not read.
    private static byte[] Read(int[] name)
    {
        while (true)
        {
            nuint size = 0;
            if (sysctl(name, (uint)name.Length, null, ref size, 0, 0) != 0) return [];
            // The list may grow between the two calls.
            size += size / 8 + 4096;
            var buffer = new byte[size];
            if (sysctl(name, (uint)name.Length, buffer, ref size, 0, 0) == 0) return buffer[..(int)size];
            if (Marshal.GetLastPInvokeError() != NoMemory) return [];
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int sysctl(int[] name, uint length, byte[]? old, ref nuint oldSize, nint set, nuint setSize);
}
