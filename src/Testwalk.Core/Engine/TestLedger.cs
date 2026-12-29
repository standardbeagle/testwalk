using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using Testwalk.Runs;

namespace Testwalk.Engine;

/// <summary>
/// Something a run made and must undo. A closed set of kinds, each with the fields its teardown
/// reads: a later service adds its kind here and its case to <see cref="LedgerTeardown"/>, and a
/// ledger naming a kind this build does not know is left alone rather than half torn down. A
/// service's resource names its host service by port; the admin credentials its teardown needs are
/// read from the host's services file, never written here.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(LedgerProcess), "process")]
[JsonDerivedType(typeof(LedgerDirectory), "directory")]
[JsonDerivedType(typeof(LedgerDatabase), "database")]
[JsonDerivedType(typeof(LedgerRole), "role")]
[JsonDerivedType(typeof(LedgerRealm), "realm")]
public abstract record LedgerResource;

/// <summary>
/// A process the run started, leading its own process group (its pid is the group's id), named by
/// pid and <c>/proc</c> start time so a reused pid is never mistaken for it.
/// </summary>
public sealed record LedgerProcess(int Pid, long StartTime) : LedgerResource;

/// <summary>A temporary directory the run made (its reports, its routes file), removed with everything in it.</summary>
public sealed record LedgerDirectory(string Path) : LedgerResource;

/// <summary>A database on the host Postgres at <see cref="Port"/>: the run's own, or the one a template is built in.</summary>
public sealed record LedgerDatabase(string Name, int Port) : LedgerResource;

/// <summary>A login role on the host Postgres at <see cref="Port"/>.</summary>
public sealed record LedgerRole(string Name, int Port) : LedgerResource;

/// <summary>A realm on the host Keycloak at <see cref="Port"/>.</summary>
public sealed record LedgerRealm(string Name, int Port) : LedgerResource;

/// <summary>The runner a ledger belongs to: while that process lives, the ledger is its own and no reap touches it.</summary>
public sealed record LedgerRunner(int Pid, long StartTime);

/// <summary>One run's ledger as written: the run, its runner, the repository it ran in, and what it made, in the order it made it.</summary>
public sealed record LedgerRecord(string Run, LedgerRunner Runner, string Repo, ImmutableArray<LedgerResource> Resources)
{
    /// <summary>
    /// The checks the run has open in BeagleTerm (<see cref="Notify.CheckReporter"/>), by id: nothing to tear down, but a reap
    /// ends them, since nobody else will. Beside the resources rather than one of them, so a testwalk that knows no
    /// checks still reads the ledger. Null when none is open.
    /// </summary>
    public ImmutableArray<string>? Checks { get; init; }
}

// Generated at build time: a reflection-built serializer costs every `testwalk` start tens
// of milliseconds before its first ledger write.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LedgerRecord))]
internal sealed partial class LedgerJson : JsonSerializerContext;

/// <summary>Something that survived a teardown: a leak, named as a finding names it (<c>process 123 (sleep)</c>, <c>database wtt_... on 127.0.0.1:5432</c>).</summary>
public sealed record LedgerSurvivor(string What);

/// <summary>
/// The ledger of the run in progress, at <c>~/.local/state/testwalk/test-runs/&lt;run&gt;.json</c>.
/// It is written before the run makes anything and again before each resource exists (written to a
/// temporary name and renamed, so a reader never sees half a ledger), so a runner killed at any
/// instant leaves a ledger naming everything it made. Every process of the run also carries
/// <see cref="RunVariable"/> in its environment, which fork and exec pass on, so a reap finds a
/// descendant that left its process group too.
/// </summary>
public sealed class RunLedger
{
    /// <summary>The run's id in every process the run starts: the env contract's, and the ledger's mark on its processes.</summary>
    public const string RunVariable = "TESTWALK_TEST_RUN";

    private readonly string _path;
    // The database and the realm are made side by side, and a process may start beside them: each
    // write is the whole record, so two at once must not interleave.
    private readonly Lock _gate = new();
    private LedgerRecord _record;
    private bool _tornDown;

    private RunLedger(string path, LedgerRecord record)
    {
        _path = path;
        _record = record;
    }

    /// <summary>The directory under <paramref name="home"/> every runner on this host writes its ledger in.</summary>
    public static string DirectoryUnder(string home) => Path.Combine(home, ".local", "state", "testwalk", "test-runs");

    /// <summary>Where runs kept their ledgers under testwalk's earlier name: read beside <see cref="DirectoryUnder"/>, never written.</summary>
    public static string EarlierDirectoryUnder(string home) => Runs.EarlierNames.Earlier(home, ".local/state", "test-runs");

    public LedgerRecord Record => _record;

    /// <summary>Writes the ledger of run <paramref name="run"/>, naming this process as its runner and nothing made yet.</summary>
    public static RunLedger Open(string directory, string run, string repo)
    {
        Directory.CreateDirectory(directory);
        var self = ProcFs.Stat(Environment.ProcessId) ?? throw new InvalidOperationException("this process cannot read its own /proc/self/stat");
        var ledger = new RunLedger(Path.Combine(directory, run + ".json"), new LedgerRecord(run, new LedgerRunner(self.Pid, self.StartTime), repo, []));
        ledger.Write();
        return ledger;
    }

    /// <summary>Adds <paramref name="resource"/> and writes the ledger; the caller makes the resource only after this returns.</summary>
    public void Add(LedgerResource resource)
    {
        lock (_gate)
        {
            _record = _record with { Resources = _record.Resources.Add(resource) };
            Write();
        }
    }

    /// <summary>Records that the check <paramref name="id"/> is open in BeagleTerm, so a reap ends it should this runner be killed.</summary>
    public void CheckOpened(string id)
    {
        lock (_gate)
        {
            _record = _record with { Checks = [.. _record.Checks ?? [], id] };
            Write();
        }
    }

    /// <summary>The check <paramref name="id"/> has ended.</summary>
    public void CheckClosed(string id)
    {
        lock (_gate)
        {
            _record = _record with { Checks = _record.Checks?.Remove(id) is { IsEmpty: false } open ? open : null };
            Write();
        }
    }

    /// <summary>
    /// The run is torn down and nothing survived: the ledger is deleted, at once or, while BeagleTerm still shows a check
    /// of the run, when the last of them ends. Until then it names only those.
    /// </summary>
    public void Delete()
    {
        lock (_gate)
        {
            _tornDown = true;
            _record = _record with { Resources = [] };
            try
            {
                Write();
            }
            catch (IOException)
            {
                // A full disk never fails a run that is over: the ledger stays as it was, for the next run to reap.
            }
        }
    }

    private void Write()
    {
        if (_tornDown && _record.Checks is null)
        {
            File.Delete(_path);
            return;
        }
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_record, LedgerJson.Default.LedgerRecord));
        File.Move(temporary, _path, overwrite: true);
    }
}

/// <summary>
/// Undoes what a ledger names, and only that: a reap never guesses from an age or a name prefix.
/// Both the run's own teardown and the reap of a dead run's ledger go through here, so the two
/// cannot disagree about what a resource's teardown is.
/// </summary>
public static class LedgerTeardown
{
    /// <summary>
    /// Kills every process of the run (each recorded process group, in reverse, then every process
    /// of the run's that left its group); then drops its realms, databases and roles in reverse (the
    /// database before the roles it names), each with the admin of the host service at its port in
    /// <paramref name="services"/>, and checks each is gone; then removes its directories. Returns
    /// what is still there afterwards: a process killed but not yet gone is not a survivor, one the
    /// host would not let us kill (another user's) is; a database, role or realm still present, or one whose service
    /// cannot be reached or does not answer (a Keycloak within <paramref name="within"/>, <see cref="KeycloakAdmin.AnswerWithin"/>), is.
    /// Nothing here is cancelled: a teardown runs to its end on every way out.
    /// </summary>
    public static async Task<ImmutableArray<LedgerSurvivor>> TearDownAsync(LedgerRecord record, ImmutableArray<HostService> services, TimeSpan? within = null)
    {
        var own = RunnerIsThisProcess(record);
        foreach (var resource in record.Resources.Reverse())
        {
            if (resource is LedgerProcess process) KillGroup(process, own);
            else if (resource is not (LedgerDirectory or LedgerDatabase or LedgerRole or LedgerRealm))
                throw new InvalidOperationException($"no teardown for the ledger resource {resource.GetType().Name}");
        }
        var survivors = KillMembers(record, own).ToBuilder();
        // Only a run that made a database, role or realm reaches the drivers that drop them: a run with none never
        // loads Npgsql, so a missing or swapped driver (a tool updated under a running process) cannot touch it.
        if (record.Resources.Any(r => r is LedgerDatabase or LedgerRole or LedgerRealm))
        {
            try
            {
                survivors.AddRange(await DropServicesAsync(record, services, within));
            }
            catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException or BadImageFormatException)
            {
                survivors.Add(new LedgerSurvivor($"the run's databases, roles and realms (the driver that drops them did not load: {e.Message})"));
            }
        }
        foreach (var directory in record.Resources.OfType<LedgerDirectory>().Reverse())
        {
            try
            {
                if (Directory.Exists(directory.Path)) Directory.Delete(directory.Path, recursive: true);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                // A file the runner cannot remove (one a container wrote as root): the ledger stays, naming it.
                survivors.Add(new LedgerSurvivor($"directory {directory.Path} ({e.Message})"));
            }
        }
        return survivors.ToImmutable();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static async Task<List<LedgerSurvivor>> DropServicesAsync(LedgerRecord record, ImmutableArray<HostService> services, TimeSpan? within)
    {
        var survivors = new List<LedgerSurvivor>();
        // One admin connection per Postgres for the whole teardown, from the process's pool.
        var sessions = new Dictionary<int, NpgsqlConnection>();
        try
        {
            foreach (var resource in record.Resources.Reverse())
            {
                if (await DropAsync(resource, services, sessions, within) is { } survivor) survivors.Add(survivor);
            }
        }
        finally
        {
            foreach (var session in sessions.Values) await session.DisposeAsync();
        }
        return survivors;
    }

    /// <summary>Drops one service resource and confirms it is gone; a survivor when it is not, or when its service cannot say.</summary>
    private static async Task<LedgerSurvivor?> DropAsync(LedgerResource resource, ImmutableArray<HostService> services,
        Dictionary<int, NpgsqlConnection> sessions, TimeSpan? within)
    {
        if (resource is not (LedgerDatabase or LedgerRole or LedgerRealm)) return null;
        var (kind, name, port, what) = resource switch
        {
            LedgerDatabase d => (HostServiceKind.Postgres, d.Name, d.Port, "database"),
            LedgerRole r => (HostServiceKind.Postgres, r.Name, r.Port, "role"),
            LedgerRealm k => (HostServiceKind.Keycloak, k.Name, k.Port, "realm"),
            _ => throw new InvalidOperationException($"no teardown for the ledger resource {resource.GetType().Name}"),
        };
        var named = $"{what} {name} on {HostService.Host}:{port}";
        if (services.FirstOrDefault(s => s.Kind == kind && s.Port == port) is not { } service)
            return new LedgerSurvivor($"{named} (this host's services file names no {HostServicesFile.NameOf(kind)} on that port, so nothing can drop it)");
        try
        {
            if (kind == HostServiceKind.Keycloak)
            {
                var admin = new KeycloakAdmin(service, within);
                await admin.DeleteRealmAsync(name, CancellationToken.None);
                return await admin.RealmExistsAsync(name, CancellationToken.None) ? new LedgerSurvivor(named) : null;
            }
            if (!sessions.TryGetValue(port, out var session) || session.State != System.Data.ConnectionState.Open)
            {
                if (session is not null) await session.DisposeAsync();
                sessions[port] = session = await PostgresAdmin.Admin(service).OpenConnectionAsync(CancellationToken.None);
            }
            var identifier = PostgresAdmin.Identifier(name);
            await PostgresAdmin.ExecuteAsync(session, resource is LedgerDatabase
                ? $"DROP DATABASE IF EXISTS {identifier} WITH (FORCE)"
                : $"DROP ROLE IF EXISTS {identifier}", CancellationToken.None);
            var present = resource is LedgerDatabase
                ? await PostgresAdmin.DatabaseExistsAsync(session, identifier, CancellationToken.None)
                : await PostgresAdmin.RoleExistsAsync(session, identifier, CancellationToken.None);
            return present ? new LedgerSurvivor(named) : null;
        }
        catch (Exception e) when (e is NpgsqlException or KeycloakException or HttpRequestException)
        {
            return new LedgerSurvivor($"{named} ({e.Message})");
        }
    }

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
    public static void KillGroup(LedgerProcess process, bool ownRun)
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
    public static IReadOnlyList<ProcStat> KillTree(LedgerProcess process)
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
        return below;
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

    /// <summary>Whether the runner that wrote <paramref name="record"/> is still the process it names.</summary>
    public static bool RunnerAlive(LedgerRecord record) =>
        ProcFs.Stat(record.Runner.Pid) is { } stat && stat.StartTime == record.Runner.StartTime && !stat.HasEnded;

    /// <summary>Whether the runner that wrote <paramref name="record"/> is this process: the run's own teardown, not a reap.</summary>
    private static bool RunnerIsThisProcess(LedgerRecord record) =>
        record.Runner.Pid == Environment.ProcessId && ProcFs.Stat(record.Runner.Pid)?.StartTime == record.Runner.StartTime;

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
    private static ImmutableArray<LedgerSurvivor> KillMembers(LedgerRecord record, bool own)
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

/// <summary>What one reap did with one dead run's ledger.</summary>
public sealed record ReapedRun(string Run, string Ledger, ImmutableArray<LedgerSurvivor> Survivors, string? Unreadable)
{
    /// <summary>The checks the dead run left open in BeagleTerm, for the caller to end. The ledger is kept, naming them, until <see cref="LedgerReaper.ChecksEnded"/>.</summary>
    public ImmutableArray<string> Checks { get; init; } = [];

    /// <summary>The run itself was reaped before (or tore itself down): its ledger names only <see cref="Checks"/>.</summary>
    public bool OnlyChecks { get; init; }
}

/// <summary>
/// Reaps every ledger in the directory whose runner is not alive (no such pid, or one with another
/// start time): tears down what it names and deletes it. A ledger whose teardown left survivors is
/// kept, so the next reap tries again; one naming checks still open in BeagleTerm is kept, naming nothing
/// else, until they are ended; one that cannot be read is kept and reported.
/// </summary>
public static class LedgerReaper
{
    public static async Task<ImmutableArray<ReapedRun>> ReapDeadAsync(string directory, ImmutableArray<HostService> services, TimeSpan? within = null)
    {
        if (!Directory.Exists(directory)) return [];
        var reaped = ImmutableArray.CreateBuilder<ReapedRun>();
        foreach (var file in Directory.GetFiles(directory, "*.json", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal))
        {
            var run = Path.GetFileNameWithoutExtension(file);
            LedgerRecord? record;
            try
            {
                record = JsonSerializer.Deserialize(File.ReadAllText(file), LedgerJson.Default.LedgerRecord);
            }
            catch (FileNotFoundException)
            {
                // Another runner's reap took it between the listing and the read.
                continue;
            }
            catch (JsonException e)
            {
                reaped.Add(new ReapedRun(run, file, [], $"the ledger is not one this build reads: {e.Message}"));
                continue;
            }
            if (record is null || record.Resources.IsDefault)
            {
                reaped.Add(new ReapedRun(run, file, [], "the ledger names no run"));
                continue;
            }
            if (LedgerTeardown.RunnerAlive(record)) continue;
            var survivors = await LedgerTeardown.TearDownAsync(record, services, within);
            var checks = record.Checks ?? [];
            if (survivors.IsEmpty)
            {
                if (checks.IsEmpty) File.Delete(file);
                else if (!record.Resources.IsEmpty) Rewrite(file, record with { Resources = [] });
                File.Delete(file + ".tmp");
            }
            reaped.Add(new ReapedRun(record.Run, file, survivors, null) { Checks = checks, OnlyChecks = record.Resources.IsEmpty && !checks.IsEmpty });
        }
        return reaped.ToImmutable();
    }

    /// <summary>BeagleTerm shows none of <paramref name="reaped"/>'s checks any longer: its ledger is deleted, unless it is kept for what survived.</summary>
    public static void ChecksEnded(ReapedRun reaped)
    {
        if (reaped.Survivors.IsEmpty && reaped.Unreadable is null) File.Delete(reaped.Ledger);
    }

    // Under a name of this process's own: another runner may be reaping the same ledger, and each renames what it wrote.
    private static void Rewrite(string file, LedgerRecord record)
    {
        var temporary = $"{file}.{Environment.ProcessId}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(record, LedgerJson.Default.LedgerRecord));
            File.Move(temporary, file, overwrite: true);
        }
        catch (IOException)
        {
            // A full disk is not the reap's failure: the ledger stays as it was, and the next reap finds nothing left of what it names.
            File.Delete(temporary);
        }
    }
}
