using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Testwalk.Engine;

namespace Testwalk.Runs;

/// <summary>
/// <see cref="IRunProcesses"/> on Windows: job objects. The runner puts itself in one that ends all of its processes when its last handle
/// closes, and only the runner holds a handle: whatever way the runner ends, everything it started ends with it, orphans
/// too. Each process of the run has a job of its own within that one, so a step's end takes what the step left behind.
/// </summary>
public sealed class WindowsProcesses : IRunProcesses
{
    private static readonly TimeSpan EndWait = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<LedgerProcess, SafeFileHandle> _jobs = new();

    // Never closed by us: the system closes it when this process ends, and that ends the rest.
    private readonly Lazy<SafeFileHandle> _runner = new(() =>
    {
        var job = NewJob();
        return AssignProcessToJobObject(job, GetCurrentProcess()) ? job : throw Failed("AssignProcessToJobObject");
    });

    public ICpuPressure CpuPressure { get; } = new NoCpuPressure();

    public string? Missing() => null;

    public IDisposable? Adopt()
    {
        _ = _runner.Value;
        return null;
    }

    // A group of its own, so that a Ctrl-C at the console reaches only the runner, and a Ctrl-Break can be sent to it alone.
    // Nothing holds it: it is in the runner's job from its first instruction.
    public void Hold(ProcessStartInfo start)
    {
        if (OperatingSystem.IsWindows()) start.CreateNewProcessGroup = true;
    }

    public LedgerProcess? Started(Process process) => new(process.Id, process.StartTime.ToFileTimeUtc());

    public void Release(Process process, LedgerProcess recorded)
    {
        var job = NewJob();
        _jobs[recorded] = job;
        // One that has ended already cannot be put in a job, but what it started can.
        if (!AssignProcessToJobObject(job, process.SafeHandle) && !process.HasExited) throw Failed("AssignProcessToJobObject");
        // What it started before it was in the job is not in it; what it starts from now on is.
        var taken = new HashSet<int> { recorded.Pid };
        while (Parents().Where(p => taken.Contains(p.Parent) && !taken.Contains(p.Pid)).Select(p => Find(p.Pid)).OfType<LedgerProcess>()
            // An older one only has the pid of a parent long gone.
            .Where(p => p.StartTime >= recorded.StartTime).ToList() is { Count: > 0 } missed)
        {
            foreach (var early in missed)
            {
                taken.Add(early.Pid);
                try
                {
                    using var child = Process.GetProcessById(early.Pid);
                    AssignProcessToJobObject(job, child.SafeHandle);
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
                {
                    // It has ended.
                }
            }
        }
    }

    public long? ResidentBytes() => null;

    public TimeSpan? EndedProcessorTime() => null;

    public LedgerProcess? Find(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return new LedgerProcess(pid, process.StartTime.ToFileTimeUtc());
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    public bool Lives(LedgerProcess process) => Find(process.Pid) == process;

    // Reaches a process that shares this one's console, as one it started does.
    public bool AskToStop(LedgerProcess process) => GenerateConsoleCtrlEvent(CtrlBreak, (uint)process.Pid);

    public void KillGroup(LedgerProcess process, bool ownRun)
    {
        if (_jobs.TryGetValue(process, out var job))
        {
            TerminateJobObject(job, 1);
            if (Until(() => Active(job) == 0) && _jobs.TryRemove(process, out _)) job.Dispose();
            return;
        }
        // A dead runner's job has ended all it had.
        if (ownRun || !Lives(process)) return;
        try
        {
            using var left = Process.GetProcessById(process.Pid);
            left.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // It has ended, or it is another user's: the reap says so.
        }
        Until(() => !Lives(process));
    }

    public IReadOnlyList<LedgerProcess> KillTree(LedgerProcess process)
    {
        KillGroup(process, ownRun: true);
        return [];
    }

    public ImmutableArray<LedgerSurvivor> KillMembers(LedgerRecord record, bool own)
    {
        var recorded = record.Resources.OfType<LedgerProcess>().ToArray();
        foreach (var process in recorded) KillGroup(process, own);
        return [.. recorded.Where(p => _jobs.ContainsKey(p) || Lives(p)).Select(p => new LedgerSurvivor($"process {p.Pid}, or one it started"))];
    }

    private static bool Until(Func<bool> ended)
    {
        for (var since = Stopwatch.StartNew(); since.Elapsed < EndWait; Thread.Sleep(1))
            if (ended()) return true;
        return ended();
    }

    private static SafeFileHandle NewJob()
    {
        var job = CreateJobObjectW(0, null);
        if (job.IsInvalid) throw Failed("CreateJobObject");
        var limits = new ExtendedLimits { Basic = new BasicLimits { LimitFlags = KillOnJobClose } };
        return SetInformationJobObject(job, ExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>()) ? job : throw Failed("SetInformationJobObject");
    }

    private static uint Active(SafeFileHandle job) =>
        QueryInformationJobObject(job, BasicAccountingInformation, out var accounting, Marshal.SizeOf<BasicAccounting>(), 0)
            ? accounting.ActiveProcesses
            : throw Failed("QueryInformationJobObject");

    // Every process of the host with the pid of the one that started it.
    private static List<(int Pid, int Parent)> Parents()
    {
        using var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot.IsInvalid) throw Failed("CreateToolhelp32Snapshot");
        var found = new List<(int, int)>();
        var entry = new ProcessEntry { Size = Marshal.SizeOf<ProcessEntry>() };
        for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry)) found.Add((entry.Pid, entry.Parent));
        return found;
    }

    private static InvalidOperationException Failed(string call) => new($"{call} failed: {Marshal.GetLastPInvokeErrorMessage()}");

    private const uint CtrlBreak = 1;
    private const uint KillOnJobClose = 0x2000;
    private const uint SnapProcess = 2;
    private const int BasicAccountingInformation = 1;
    private const int ExtendedLimitInformation = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicAccounting
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public int Size;
        public uint Usage;
        public int Pid;
        public nuint DefaultHeap;
        public uint Module, Threads;
        public int Parent, BasePriority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits limits, int size);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, out BasicAccounting accounting, int size, nint returned);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, nint process);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    [DllImport("kernel32")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GenerateConsoleCtrlEvent(uint kind, uint group);

    [DllImport("kernel32", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);
}
