using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Testwalk.Runs;

/// <summary>
/// One process as <c>/proc/&lt;pid&gt;/stat</c> reads it: its parent, process group, state, kernel
/// flags, start time (clock ticks since boot, which with the pid names one process for good, since a
/// pid is reused but never at the same start time), CPU ticks of its own and of its reaped children,
/// and command name.
/// </summary>
public sealed record ProcStat(int Pid, int ParentPid, int ProcessGroup, char State, uint Flags, long StartTime,
    long OwnTicks, long ReapedTicks, string Name)
{
    // PF_EXITING: the kernel has begun the process's exit and nothing can stop it now.
    private const uint Exiting = 0x4;

    /// <summary>The pages of memory it holds; 0 where the system's listing does not say.</summary>
    public long ResidentPages { get; init; }

    /// <summary>Whether the process has ended or is past the point of no return: a zombie, dead, or exiting.</summary>
    public bool HasEnded => State is 'Z' or 'X' || (Flags & Exiting) != 0;
}

/// <summary>
/// The one reader of <c>/proc</c> and sender of <c>kill(2)</c>: the run supervisor's process tree
/// and the test runner's ledger both read processes here, so a field is parsed in one place.
/// Every read tolerates a process that exits between the listing and the read: it is then simply absent.
/// </summary>
public static class ProcFs
{
    public const int SigKill = 9;
    public const int SigTerm = 15;
    public const int SigStop = 19;

    // SIGKILL's bit in a /proc/<pid>/status signal mask (signal n is bit n-1).
    private const ulong KillBit = 1UL << (SigKill - 1);

    /// <summary>The pid of every process this host shows, from the top level of <c>/proc</c>.</summary>
    public static IEnumerable<int> Pids()
    {
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) yield return pid;
        }
    }

    /// <summary>The process <paramref name="pid"/> names now, or null when there is none.</summary>
    public static ProcStat? Stat(int pid)
    {
        // One open and one read into a stack buffer: a teardown reads every process's stat, and a
        // FileStream with a reader per file costs several times the read itself. A stat line is
        // well under the buffer (the command name is at most 16 bytes).
        Span<byte> buffer = stackalloc byte[1024];
        int length;
        try
        {
            using var handle = File.OpenHandle($"/proc/{pid}/stat");
            length = RandomAccess.Read(handle, buffer, 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        if (length == 0) return null;
        var text = Encoding.ASCII.GetString(buffer[..length]);
        // The command name is parenthesised and may hold spaces or parentheses, so fields are
        // counted from the last ')': state(0), ppid, pgrp, session, tty, tpgid, flags(6), ...
        // utime(11) stime cutime cstime ... starttime(19) vsize rss(21).
        var nameEnd = text.LastIndexOf(')');
        var nameStart = text.IndexOf('(') + 1;
        var f = text[(nameEnd + 2)..].Split(' ');
        return new ProcStat(pid, int.Parse(f[1], CultureInfo.InvariantCulture), int.Parse(f[2], CultureInfo.InvariantCulture),
            f[0][0], uint.Parse(f[6], CultureInfo.InvariantCulture), long.Parse(f[19], CultureInfo.InvariantCulture),
            long.Parse(f[11], CultureInfo.InvariantCulture) + long.Parse(f[12], CultureInfo.InvariantCulture),
            long.Parse(f[13], CultureInfo.InvariantCulture) + long.Parse(f[14], CultureInfo.InvariantCulture),
            text[nameStart..nameEnd]) { ResidentPages = long.Parse(f[21], CultureInfo.InvariantCulture) };
    }

    /// <summary>
    /// The processor time of <paramref name="pid"/>'s children that have ended and been waited for, with theirs, and so on.
    /// The kernel counts <c>/proc</c>'s ticks in hundredths of a second (<c>USER_HZ</c>) on every architecture .NET runs on.
    /// </summary>
    public static TimeSpan? ReapedTime(int pid) => Stat(pid) is { } stat ? TimeSpan.FromMilliseconds(stat.ReapedTicks * 10) : null;

    /// <summary>Whether the process that had <paramref name="pid"/> and began at <paramref name="startTime"/> still runs.</summary>
    public static bool Lives(int pid, long startTime) => Stat(pid) is { HasEnded: false } now && now.StartTime == startTime;

    /// <summary>
    /// Every process below <paramref name="root"/> now (its children, theirs, and so on; not the
    /// root) whose pid was assigned no earlier than <paramref name="bornSince"/>'s, parents before
    /// their children. The kernel's own child lists (<c>/proc/&lt;pid&gt;/task/&lt;tid&gt;/children</c>,
    /// <c>CONFIG_PROC_CHILDREN</c>) would make this O(descendants), but not every kernel has them, so
    /// it is found by parent pid; and since Linux assigns pids upward in turn (wrapping at
    /// <c>pid_max</c>), only the pids assigned from <paramref name="bornSince"/> to the latest one
    /// (<c>/proc/loadavg</c>'s last field) have their stat read, not every process on the host.
    /// A process whose pid came before <paramref name="bornSince"/>, or a run that outlives a whole
    /// cycle of pids, is outside that window; a caller passes the pid of the first process it started.
    /// </summary>
    public static List<ProcStat> Descendants(int root, int bornSince)
    {
        var listed = Pids().ToList();
        var last = LastAssignedPid();
        var wrapped = last < bornSince;
        var children = new Dictionary<int, List<ProcStat>>();
        foreach (var pid in listed)
        {
            if (wrapped ? pid < bornSince && pid > last : pid < bornSince || pid > last) continue;
            if (Stat(pid) is not { } stat) continue;
            if (!children.TryGetValue(stat.ParentPid, out var list)) children[stat.ParentPid] = list = [];
            list.Add(stat);
        }
        var found = new List<ProcStat>();
        var pending = new Queue<int>([root]);
        while (pending.TryDequeue(out var parent))
        {
            if (!children.TryGetValue(parent, out var list)) continue;
            foreach (var child in list)
            {
                found.Add(child);
                pending.Enqueue(child.Pid);
            }
        }
        return found;
    }

    /// <summary>The pid the kernel assigned most recently in this process's pid namespace: <c>/proc/loadavg</c>'s last field.</summary>
    public static int LastAssignedPid()
    {
        var text = File.ReadAllText("/proc/loadavg");
        return int.Parse(text.AsSpan(text.TrimEnd().LastIndexOf(' ') + 1).Trim(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Makes this process a child subreaper (<c>prctl(PR_SET_CHILD_SUBREAPER)</c>): a descendant
    /// orphaned by its parent's exit, one that left its session by <c>setsid</c> among them, is
    /// reparented to this process instead of to init, so it stays a descendant while it lives.
    /// .NET waits only for the children it started, so such an orphan that ends is a zombie of this
    /// process until <see cref="ReapChild"/> or this process's own exit.
    /// </summary>
    public static void BecomeChildSubreaper()
    {
        if (prctl(SetChildSubreaper, 1, 0, 0, 0) != 0)
            throw new InvalidOperationException($"prctl(PR_SET_CHILD_SUBREAPER) failed: errno {Marshal.GetLastPInvokeError()}");
    }

    /// <summary>
    /// Reaps <paramref name="pid"/> if it is this process's child and has ended (<c>waitpid</c>
    /// with <c>WNOHANG</c>); whether it did. Only for a child .NET did not start (an orphan
    /// reparented here): reaping one it started would take its exit status from its waiter.
    /// </summary>
    public static bool ReapChild(int pid) => waitpid(pid, out _, NoHang) == pid;

    /// <summary>
    /// Whether <paramref name="pid"/>'s environment holds the whole entry <paramref name="entry"/>
    /// (<c>NAME=value</c>, ASCII). Another user's process cannot be read, and one can exit between
    /// the listing and the read; neither holds it.
    /// </summary>
    public static bool EnvironmentHolds(int pid, ReadOnlySpan<byte> entry)
    {
        byte[] environ;
        try
        {
            environ = File.ReadAllBytes($"/proc/{pid}/environ");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        return HoldsEntry(environ, entry);
    }

    /// <summary>Whether <paramref name="span"/>, entries each ended by a zero, holds the whole entry <paramref name="entry"/>.</summary>
    internal static bool HoldsEntry(ReadOnlySpan<byte> span, ReadOnlySpan<byte> entry)
    {
        var from = 0;
        while (from < span.Length)
        {
            var at = span[from..].IndexOf(entry);
            if (at < 0) return false;
            at += from;
            var end = at + entry.Length;
            if ((at == 0 || span[at - 1] == 0) && (end == span.Length || span[end] == 0)) return true;
            from = at + 1;
        }
        return false;
    }

    /// <summary>The arguments <paramref name="pid"/> was started with; empty when it is gone, a zombie or a kernel thread.</summary>
    public static string[] Arguments(int pid)
    {
        try
        {
            return File.ReadAllText($"/proc/{pid}/cmdline").TrimEnd('\0') is { Length: > 0 } line ? line.Split('\0') : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Whether a SIGKILL is pending for <paramref name="pid"/> (its own or its thread group's
    /// mask): it was killed and dies once the kernel next schedules it. False when the process is gone.
    /// </summary>
    public static bool KillPending(int pid)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines($"/proc/{pid}/status");
        }
        catch (IOException)
        {
            return false;
        }
        foreach (var line in lines)
        {
            if ((line.StartsWith("SigPnd:", StringComparison.Ordinal) || line.StartsWith("ShdPnd:", StringComparison.Ordinal))
                && (ulong.Parse(line.AsSpan(7).Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture) & KillBit) != 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Whether this kernel keeps per-process I/O counts (<c>CONFIG_TASK_IO_ACCOUNTING</c>), read
    /// once as whether <c>/proc/self/io</c> exists. Without them no process's I/O can be read.
    /// </summary>
    public static bool IoAccounting { get; } = File.Exists("/proc/self/io");

    /// <summary>
    /// The bytes <paramref name="pid"/> has read and written, any kind of I/O; 0 when it cannot be
    /// read, and always 0 without <see cref="IoAccounting"/>. <c>/proc/&lt;pid&gt;/io</c> is
    /// readable only for processes this one may trace, so a setuid descendant's I/O is not visible
    /// (its CPU and output still are).
    /// </summary>
    public static long IoBytes(int pid)
    {
        if (!IoAccounting) return 0;
        string[] lines;
        try
        {
            lines = File.ReadAllLines($"/proc/{pid}/io");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
        long bytes = 0;
        foreach (var line in lines)
        {
            if (line.StartsWith("rchar:", StringComparison.Ordinal) || line.StartsWith("wchar:", StringComparison.Ordinal))
                bytes += long.Parse(line.AsSpan(6).Trim(), CultureInfo.InvariantCulture);
        }
        return bytes;
    }

    /// <summary>Sends <paramref name="signal"/> to <paramref name="pid"/> (a negative pid is a process group); whether it reached one.</summary>
    public static bool Signal(int pid, int signal) => kill(pid, signal) == 0;

    private const int SetChildSubreaper = 36;
    private const int NoHang = 1;

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    [DllImport("libc", SetLastError = true)]
    private static extern int prctl(int option, ulong arg2, ulong arg3, ulong arg4, ulong arg5);

    [DllImport("libc", SetLastError = true)]
    private static extern int waitpid(int pid, out int status, int options);
}
