using System.Diagnostics;
using System.IO.Pipes;

namespace Testwalk.Tests;

/// <summary>
/// Ends what a test host started once the host is gone, however it went: a ground's dispose needs
/// the host alive, and tman, an agent ending or blame-hang kill it. The host holds the write end of
/// a pipe and a detached shell blocks reading the other, so the kernel closing the host's handles is
/// what wakes the shell: there is no clock, and a host that lives keeps it asleep. The shell then
/// kills every process carrying this host's mark in its environment until a pass finds none it has
/// not killed (one stuck in the kernel dies once it leaves there, and one kill is all it can use),
/// knowing a process by its pid and its start time, so one forked meanwhile under a pid it killed
/// is killed too, removes the containers labelled with it, and deletes the temp directory the host's children
/// were given.
/// <para>The mark and the temp directory are this process's environment from <see cref="Start"/> on,
/// so every launcher in the tests is covered without being told. The pipe's write end is opened
/// close-on-exec, so no child holds it open past the host (<c>HostSweepTests</c> checks that).</para>
/// <para>The shell runs under <c>setsid --fork</c>: a kill of the host's process tree or group does
/// not reach it, and that is the kill it is there for. Nor does a kill by a mark the host inherited
/// (a v2 step's, or the test host's that started this one), since the shell holds none. Not
/// reached: a process that cleared its environment, and a container started without
/// <see cref="DockerLabel"/>.</para>
/// </summary>
public static class HostSweep
{
    public const string MarkVariable = "WORKTRACK_TEST_HOST";

    // ProcessTree's mark, which a v2 step's cancel kills by; Engine keeps the type internal, and
    // HostSweepTests inherits it by that name, so the two cannot drift apart unseen.
    private const string RunMarkVariable = "WORKTRACK_RUN_MARK";

    /// <summary>
    /// The shell function <see cref="Script"/> reads a process's start time with: field 22 of
    /// <c>/proc/&lt;pid&gt;/stat</c>, counted after the command name, which may hold spaces. It fails
    /// for a process already gone.
    /// </summary>
    public const string StartTime = """
        started() { stat=$(cat "/proc/$1/stat" 2>/dev/null) || return 1; set -- ${stat##*)}; shift 19; echo "$1"; }

        """;

    /// <summary>The sweep, which calls <c>started</c> (<see cref="StartTime"/>, or a test's own) for each process it finds.</summary>
    public const string Script = """
        cat >/dev/null
        killed=" "
        while :; do
          fresh=
          for file in $(grep -lszxF "$1" /proc/[0-9]*/environ); do
            pid=${file#/proc/}; pid=${pid%/environ}
            at=$(started "$pid") || continue
            case "$killed" in
              *" $pid:$at "*) ;;
              *) killed="$killed$pid:$at "; fresh=1; kill -9 "$pid" 2>/dev/null ;;
            esac
          done
          [ -n "$fresh" ] || break
        done
        containers=$(docker ps -aq --filter "label=$1")
        [ -z "$containers" ] || docker rm -f -v $containers >/dev/null
        rm -rf "$2"
        """;

    // Rooted so the pipe's write end stays open for as long as this process does.
    private static Process? _sweep;

    /// <summary>
    /// The temp directory every test host shares, for what must outlive a host: a runner ground's
    /// ledger is how the next host finds what this one left on the shared services.
    /// </summary>
    public static string SharedTemp { get; private set; } = Path.GetTempPath();

    /// <summary>This host's mark, as an environment entry and as a <c>docker run --label</c> value.</summary>
    public static string DockerLabel => $"{MarkVariable}={Environment.GetEnvironmentVariable(MarkVariable)}";

    /// <summary>The pipe the sweep blocks on, as <c>/proc/&lt;pid&gt;/fd</c> names it.</summary>
    public static string Pipe { get; private set; } = "";

    public static void Start()
    {
        var id = Guid.NewGuid().ToString("N");
        var temp = Directory.CreateTempSubdirectory("wt2-host-").FullName;
        var entry = $"{MarkVariable}={id}";
        var start = new ProcessStartInfo("/usr/bin/setsid") { RedirectStandardInput = true, UseShellExecute = false, WorkingDirectory = "/" };
        foreach (var arg in new[] { "--fork", "/bin/sh", "-c", StartTime + Script, "sh", entry, temp }) start.ArgumentList.Add(arg);
        // A kill of all that holds a mark the host inherited is what this outlives, so the shell holds none.
        start.Environment.Remove(RunMarkVariable);
        start.Environment.Remove(MarkVariable);
        _sweep = Process.Start(start) ?? throw new InvalidOperationException("setsid did not start the host's sweep");
        var writer = ((PipeStream)_sweep.StandardInput.BaseStream).SafePipeHandle;
        Pipe = File.ResolveLinkTarget($"/proc/self/fd/{writer.DangerousGetHandle()}", returnFinalTarget: false)?.Name
            ?? throw new InvalidOperationException("the sweep's pipe has no name under /proc/self/fd");
        Environment.SetEnvironmentVariable(MarkVariable, id);
        Environment.SetEnvironmentVariable("TMPDIR", temp);
    }
}
