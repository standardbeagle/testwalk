using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Testwalk.Runs;

/// <summary>
/// Reaps the orphans a run's runner adopts, as each one ends. The runner is a child subreaper
/// (<see cref="ProcFs.BecomeChildSubreaper"/>), so a process whose parent exits (a shell's background job,
/// a daemon that forked away) is reparented to it; .NET waits only for the children it started, so such
/// an orphan that ends stays a zombie until the run's teardown. A zombie still holds its pid and its
/// process group: a test that kills a job and then checks it or its group is gone (<c>kill(pid, 0)</c>,
/// <c>kill(-pgid, 0)</c>) reads it as alive. agnt's <c>TestAwaitChildExitEndsWhenAJobOutlivesTheAgent</c>
/// failed that way under testwalk and passed under plain <c>go test</c>.
/// <para>Every SIGCHLD the runner receives reaps its ended children that it did not start. A child .NET
/// started must never be reaped here, since its waiter would find it gone: every start in the runner
/// process goes through <see cref="Start"/>, which records the child under the same lock the reap holds, so
/// a child is recorded before any reap can see it. Only the <c>testwalk</c> command enables it
/// (<see cref="Enabled"/>): a host that starts processes by other means (a test host) leaves it off.</para>
/// </summary>
public static class OrphanReaper
{
    private static readonly Lock Gate = new();
    private static readonly HashSet<int> Started = [];

    /// <summary>Whether <see cref="Arm"/> listens: set by the <c>testwalk</c> command, whose every start goes through <see cref="Start"/>.</summary>
    public static bool Enabled { get; set; }

    /// <summary>Starts a process and records it as this process's own child, never to be reaped here.</summary>
    public static Process? Start(ProcessStartInfo start)
    {
        lock (Gate)
        {
            var process = Process.Start(start);
            if (process is not null) Started.Add(process.Id);
            return process;
        }
    }

    /// <summary>Reaps on every SIGCHLD until the registration is disposed; null when not <see cref="Enabled"/> or not Linux.</summary>
    public static IDisposable? Arm()
    {
        if (!Enabled || !OperatingSystem.IsLinux()) return null;
        var registration = PosixSignalRegistration.Create(PosixSignal.SIGCHLD, _ => ReapEnded());
        // An orphan that ended before the registration sent its SIGCHLD to nobody.
        ReapEnded();
        return registration;
    }

    /// <summary>Reaps every ended child of this process that it did not start; forgets started children that are gone.</summary>
    public static void ReapEnded()
    {
        lock (Gate)
        {
            var self = Environment.ProcessId;
            var children = Children(self);
            foreach (var child in children)
            {
                if (Started.Contains(child.Pid) || child.State != 'Z') continue;
                ProcFs.ReapChild(child.Pid);
            }
            Started.IntersectWith(children.Select(c => c.Pid));
        }
    }

    // The kernel's per-thread child lists when it has them (CONFIG_PROC_CHILDREN), else every process by parent pid.
    private static List<ProcStat> Children(int self)
    {
        var tasks = $"/proc/{self}/task";
        if (File.Exists($"{tasks}/{self}/children"))
        {
            var found = new List<ProcStat>();
            foreach (var task in Directory.EnumerateDirectories(tasks))
            {
                string text;
                try { text = File.ReadAllText(Path.Combine(task, "children")); }
                catch (IOException) { continue; }
                foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    if (int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && ProcFs.Stat(pid) is { } stat)
                        found.Add(stat);
            }
            return found;
        }
        return [.. ProcFs.Pids().Select(ProcFs.Stat).OfType<ProcStat>().Where(s => s.ParentPid == self)];
    }
}
