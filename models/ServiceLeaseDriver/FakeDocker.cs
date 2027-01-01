using System.Diagnostics;
using System.Globalization;
using Testwalk.Engine;
using Testwalk.Runs;

namespace Testwalk.ServiceLeases;

/// <summary>
/// A directory with a script that stands in for docker, for the lease of a service (<see cref="ServiceLease"/>): one stopped container
/// that starts at once, healthy, with a new start time each time. The tests and the model's driver both use it.
/// </summary>
public sealed class FakeDocker : IDisposable
{
    public const string Container = "wtt-lease-pg18";

    // A state change is a rename, so nobody reads half of one.
    private const string Script = """
        #!/bin/sh
        cd "${0%/*}" || exit 1
        read -r state life < state
        become() { echo "$1 $2" > "state.$$" && mv "state.$$" state; }
        case "$1" in
          container)
            case "$4" in
              *NanoCpus*) echo "$(cat cpus)000000000" ;;
              *) echo "$state|healthy|life-$life" ;;
            esac ;;
          info) echo 32 ;;
          update) [ "$2" = --cpus ] && echo "$3" > cpus ;;
          exec)
            echo "nr_periods $(cat periods)"
            echo "nr_throttled $(cat throttled)" ;;
          start)
            if [ -e slow ]; then : > starting; sleep 0.5; fi
            [ "$state" = running ] || become running $((life + 1)) ;;
          stop) become exited "$life" ;;
          *) echo "no $1 here" >&2; exit 1 ;;
        esac
        """;

    public FakeDocker()
    {
        Cpus = 2;
        Slices(0, 0);
        File.WriteAllText(Path.Combine(Bin, "state"), "exited 0\n");
        var docker = Path.Combine(Bin, "docker");
        File.WriteAllText(docker, Script.Replace("\r", "", StringComparison.Ordinal));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(docker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Cli = new DockerCli(docker);
    }

    /// <summary>The directory of the script, to put on a PATH.</summary>
    public string Bin { get; } = Directory.CreateTempSubdirectory("testwalk-fake-docker-").FullName;

    public DockerCli Cli { get; }

    public bool Running => File.ReadAllText(Path.Combine(Bin, "state")).StartsWith("running", StringComparison.Ordinal);

    /// <summary>The container's CPU limit, on a machine of 32 cores.</summary>
    public int Cpus
    {
        get => int.Parse(File.ReadAllText(CpusFile), CultureInfo.InvariantCulture);
        init => File.WriteAllText(CpusFile, $"{value}\n");
    }

    /// <summary>The directory's file that holds how many of the container's time slices were <paramref name="name"/>; a tier's command may write it.</summary>
    public string SlicesFile(string name) => Path.Combine(Bin, name);

    public void Slices(long periods, long throttled)
    {
        File.WriteAllText(SlicesFile("periods"), $"{periods}\n");
        File.WriteAllText(SlicesFile("throttled"), $"{throttled}\n");
    }

    private string CpusFile => Path.Combine(Bin, "cpus");

    public ProcStat[] Watchers() => LeaseWatchers.Of(Cli.Program);

    public void Dispose()
    {
        foreach (var watcher in Watchers()) LeaseWatchers.Kill(watcher);
        Directory.Delete(Bin, recursive: true);
    }
}

/// <summary>The watchers of leases, as the host's process list shows them.</summary>
public static class LeaseWatchers
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    /// <summary>The watchers that wait for a run's end or sleep its grace period and were given <paramref name="argument"/> (a docker, a container), oldest first.</summary>
    public static ProcStat[] Of(string argument) => [.. ProcFs.Pids()
        .Where(pid => ProcFs.Arguments(pid) is [_, _, _, "testwalk-service-lease", ..] arguments && arguments.Contains(argument))
        .Select(ProcFs.Stat).OfType<ProcStat>().OrderBy(s => s.StartTime).ThenBy(s => s.Pid)];

    public static bool Lives(ProcStat watcher) => ProcFs.Lives(watcher.Pid, watcher.StartTime);

    /// <summary>Waits until <paramref name="watcher"/> has seen its run end, and gives the <c>sleep</c> its grace period then is.</summary>
    public static async Task<ProcStat> UntilInGraceAsync(ProcStat watcher)
    {
        ProcStat? sleep = null;
        await UntilAsync(() => (sleep = Sleep(watcher)) is not null, "the watcher never saw its run end");
        return sleep!;
    }

    /// <summary>Lets the grace period of <paramref name="watcher"/>, whose run has ended, be over, and waits for all it then does.</summary>
    public static async Task EndGraceAsync(ProcStat watcher)
    {
        ProcFs.Signal((await UntilInGraceAsync(watcher)).Pid, ProcFs.SigTerm);
        await UntilGoneAsync(watcher);
    }

    public static Task UntilGoneAsync(ProcStat watcher) => UntilAsync(() => !Lives(watcher), "the watcher did not end");

    public static void Kill(ProcStat watcher)
    {
        var sleep = Sleep(watcher);
        ProcFs.Signal(watcher.Pid, ProcFs.SigKill);
        if (sleep is not null) ProcFs.Signal(sleep.Pid, ProcFs.SigKill);
    }

    private static ProcStat? Sleep(ProcStat watcher) =>
        ProcFs.Descendants(watcher.Pid, watcher.Pid).FirstOrDefault(p => p.Name == "sleep");

    private static async Task UntilAsync(Func<bool> what, string otherwise)
    {
        for (var since = Stopwatch.StartNew(); !what(); await Task.Delay(5))
            if (since.Elapsed > Patience) throw new InvalidOperationException(otherwise);
    }
}
