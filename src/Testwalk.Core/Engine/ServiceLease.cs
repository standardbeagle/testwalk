using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Testwalk.Runs;

namespace Testwalk.Engine;

/// <summary>
/// One run's use of the host's shared test services, from before it starts them until it has ended, however it ends. The last
/// run to end stops what runs started, <see cref="Grace"/> later; a service somebody started by hand is left running.
/// <para>Each run has a watcher: a detached shell that blocks on a pipe this process holds. The kernel closes the pipe when the
/// run ends, a SIGKILL included, so no exit path has to remember a release. The watcher then sleeps the grace period and becomes
/// <c>testwalk services release</c> (<see cref="ReleaseAsync"/>).</para>
/// <para>A container's users are in <c>&lt;container&gt;.json</c> under <see cref="DirectoryUnder"/>, held exclusively over each
/// look and change, <c>docker start</c> and <c>docker stop</c> among them. A user counts while its run or its watcher lives, so
/// one whose grace period is not over still counts, and one killed together with its watcher does not. Beside them is the
/// start time of the container's life that a run began: a container with any other start time was started by somebody else.</para>
/// <para>The lifecycle is models/service-lease.kdl.</para>
/// </summary>
public sealed class ServiceLease(DockerCli docker, string directory, IEnumerable<string> containers, TimeSpan? grace = null) : IDisposable
{
    /// <summary>
    /// How long a service nobody uses stays up for the next run. A stopped Keycloak took 12.4 to 15.3 s to be healthy again on
    /// a loaded CI host (Postgres 0.5 to 0.7 s): runs less than eight of its starts apart do not pay for one.
    /// </summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(2);

    /// <summary>The <c>testwalk services</c> verb a watcher ends as. Not in the usage: nobody else has a lease to release.</summary>
    public const string ReleaseVerb = "release";

    // A SIGTERM, with which a scheduler clears up what a command left behind, ends the grace period and never the wait for the
    // run's end; nor does a kill of the cat, which alone sees that end. Its pid, for the user's entry, is all it says. None of
    // the run's own streams stay open in it: whoever reads the run's output would wait for it.
    private const string Watcher = """
        exec 2>/dev/null
        command -v cat >&2 && command -v sleep >&2 || exit 1
        echo $$
        exec >/dev/null
        trap over=1 TERM
        until (trap '' TERM; exec cat); do sleep 1; done
        [ -n "$over" ] || sleep "$1"
        shift
        exec "$@"
        """;

    // flock's answer for a file somebody else holds.
    private const int WouldBlock = 11;

    // How long a run that is stopped may still take over a start it has under way.
    private static readonly TimeSpan StartFinish = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan LockLook = TimeSpan.FromMilliseconds(50);

    private readonly ImmutableArray<string> _containers = [.. containers.Distinct()];
    private Process? _watcher;
    private LeaseUser? _self;

    /// <summary>The directory under <paramref name="home"/> every run on this host notes its use in.</summary>
    public static string DirectoryUnder(string home) => Path.Combine(home, ".local", "state", "testwalk", "service-leases");

    /// <summary>
    /// Notes this run as a user of <paramref name="container"/> and starts it unless it is running
    /// (<see cref="ServicesCommand.StartIfStoppedAsync"/>, whose answer this is).
    /// </summary>
    public async Task<bool?> StartAsync(string container, CancellationToken ct)
    {
        _self ??= await WatchAsync(ct);
        await using var file = await HoldAsync(directory, container, ct);
        var record = Read(file);
        // docker goes on with a start whose caller is gone: a run that is stopped here first notes the start as its own.
        using var finish = new CancellationTokenSource();
        await using var stopped = ct.Register(() => finish.CancelAfter(StartFinish));
        var started = await ServicesCommand.StartIfStoppedAsync(docker, container, finish.Token);
        if (started is null) return null;
        var startedAt = started.Value ? (await docker.InspectAsync(container, finish.Token))?.StartedAt : record.StartedAt;
        Write(file, new LeaseRecord(startedAt, [.. record.Users.Where(Counts), _self]));
        return started;
    }

    /// <summary>The run has ended: its watcher's pipe closes.</summary>
    public void Dispose()
    {
        _watcher?.StandardInput.Close();
        _watcher?.Dispose();
        _watcher = null;
    }

    /// <summary>Starts <paramref name="container"/> unless it is running, for somebody who wants it up: no run stops it from here on.</summary>
    public static async Task KeepAsync(DockerCli docker, string directory, string container, CancellationToken ct)
    {
        await using var file = await HoldAsync(directory, container, ct);
        await ServicesCommand.StartIfStoppedAsync(docker, container, ct);
        Write(file, Read(file) with { StartedAt = null });
    }

    /// <summary>
    /// Takes the user whose watcher is process <paramref name="watcher"/> off each of <paramref name="containers"/>, and stops
    /// those that a run started and nobody uses any more. One that docker fails on does not keep the others up.
    /// </summary>
    public static async Task ReleaseAsync(DockerCli docker, string directory, IEnumerable<string> containers, int watcher, CancellationToken ct)
    {
        DockerException? failed = null;
        foreach (var container in containers)
        {
            if (!File.Exists(PathOf(directory, container))) continue;
            await using var file = await HoldAsync(directory, container, ct);
            var record = Read(file);
            var left = record with { Users = [.. record.Users.Where(u => u.Watcher.Pid != watcher && Counts(u))] };
            Write(file, left);
            if (left is not { Users.IsEmpty: true, StartedAt: { } ours }) continue;
            try
            {
                if (await docker.InspectAsync(container, ct) is { State: "running" } now && now.StartedAt == ours)
                    await docker.RunAsync(["stop", container], null, ct);
            }
            catch (DockerException e)
            {
                failed = e;
            }
        }
        if (failed is not null) throw failed;
    }

    private async Task<LeaseUser> WatchAsync(CancellationToken ct)
    {
        // --fork: a kill of the run's process tree or group does not reach the watcher.
        var start = new ProcessStartInfo("setsid") { RedirectStandardInput = true, RedirectStandardOutput = true, WorkingDirectory = "/" };
        foreach (var arg in (string[])["--fork", "/bin/sh", "-c", Watcher, "testwalk-service-lease",
            (grace ?? Grace).TotalSeconds.ToString(CultureInfo.InvariantCulture), .. RunOptions.DetectSelf(),
            "services", ReleaseVerb, docker.Program, directory, .. _containers])
            start.ArgumentList.Add(arg);
        // Only what dotnet and docker need: the marks a run's processes are found and killed by must not be on what outlives it.
        foreach (var name in start.Environment.Keys.Where(k => k is not ("PATH" or "HOME" or "XDG_RUNTIME_DIR")
            && !k.StartsWith("DOCKER_", StringComparison.Ordinal) && !k.StartsWith("DOTNET_ROOT", StringComparison.Ordinal)).ToArray())
            start.Environment.Remove(name);
        _watcher = ProgramPath.Start(start);
        var said = await _watcher.StandardOutput.ReadLineAsync(ct);
        if (!int.TryParse(said, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || Identify(pid) is not { } watcher)
            throw new DockerException("the watcher that stops the test services after the run did not start");
        return new LeaseUser(Identify(Environment.ProcessId)!, watcher);
    }

    private static LedgerRunner? Identify(int pid) => ProcFs.Stat(pid) is { } stat ? new LedgerRunner(pid, stat.StartTime) : null;

    private static bool Counts(LeaseUser user) => ProcFs.Lives(user.Run.Pid, user.Run.StartTime) || ProcFs.Lives(user.Watcher.Pid, user.Watcher.StartTime);

    private static string PathOf(string directory, string container) => Path.Combine(directory, container + ".json");

    private static async Task<FileStream> HoldAsync(string directory, string container, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        while (true)
        {
            try
            {
                return new FileStream(PathOf(directory, container), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException e) when (e.HResult == WouldBlock)
            {
                await Task.Delay(LockLook, ct);
            }
        }
    }

    // A new file is empty, and one whose writer was killed halfway may be anything: with no start time in it, no run stops the container.
    private static LeaseRecord Read(FileStream file)
    {
        file.Position = 0;
        try
        {
            return JsonSerializer.Deserialize(file, LeaseJson.Default.LeaseRecord) ?? LeaseRecord.Empty;
        }
        catch (JsonException)
        {
            return LeaseRecord.Empty;
        }
    }

    private static void Write(FileStream file, LeaseRecord record)
    {
        file.SetLength(0);
        file.Position = 0;
        JsonSerializer.Serialize(file, record, LeaseJson.Default.LeaseRecord);
    }
}

/// <summary>A container's users, and the start time of the life of it that a run began; null when none did.</summary>
internal sealed record LeaseRecord(string? StartedAt, ImmutableArray<LeaseUser> Users)
{
    public static readonly LeaseRecord Empty = new(null, []);
}

/// <summary>One run that uses a service, and the watcher that sees it end.</summary>
internal sealed record LeaseUser(LedgerRunner Run, LedgerRunner Watcher);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LeaseRecord))]
internal sealed partial class LeaseJson : JsonSerializerContext;
