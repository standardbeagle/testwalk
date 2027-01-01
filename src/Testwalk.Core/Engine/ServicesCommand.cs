using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Testwalk.Reports;
using Testwalk.Runs;

namespace Testwalk.Engine;

/// <summary>
/// What <c>services up</c> runs for one kind and major: its image (Keycloak's an exact tag, since its
/// minor releases change the admin API; Postgres's the major's, whose minor releases are fixes), the container port it publishes, its caps, and docker's health check. The health
/// check is the readiness test and its bound: its start period is how long the service may take to
/// come up the first time (Keycloak builds itself on its first start, about a minute on a dev machine), its
/// interval how often docker probes it. Both are docker's protocol, not a wait of the runner's.
/// </summary>
public sealed record HostServiceImage(
    HostServiceKind Kind, string Major, string Image, int ContainerPort, string AdminUser,
    ImmutableArray<string> HealthCheck, ImmutableArray<string> Command)
{
    /// <summary>
    /// The memory limit a container is made with, and the least a kept one has: <c>up</c> leaves a higher limit that somebody set, since
    /// a project may have raised it for the runs that share the container.
    /// </summary>
    // Keycloak's JVM once sized its heap at 70% of the container's memory, and the rest (metaspace, threads, the H2
    // store) came to more than 2 GB under a host's concurrent test runs: one was OOM-killed 19 times in a
    // day. With the fixed heap below (KeycloakJvm) its use is bounded by the heap, the metaspace cap and the
    // native rest, which fits 2 GB; an idle one holds ~600 MB. 4 GB per host was more than a
    // shared host could spare.
    public const long LeastMemoryBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>
    /// A memory limit as <c>docker create</c> and <c>docker update</c> both take it; the CPU limit follows the machine
    /// (<see cref="ServiceCpu"/>). No swap beyond the limit (swap equal to memory): a shared host ran out of memory with test
    /// containers holding swap.
    /// </summary>
    public static ImmutableArray<string> MemoryCaps(long bytes) =>
        ["--memory", bytes.ToString(CultureInfo.InvariantCulture), "--memory-swap", bytes.ToString(CultureInfo.InvariantCulture)];

    // A JVM sized as a share of its container grows its heap toward that share before it collects much, and its native
    // memory comes on top: at 2 GB and again at 4 GB a Keycloak reached the cap within a minute of a lifecycle
    // check and was OOM-killed (kernel log). A fixed heap well under the cap makes it collect instead:
    // 1 GB of heap and 384 MB of metaspace leave ~600 MB of the 2 GB cap for code cache, threads and the H2 store.
    // JAVA_OPTS_KC_HEAP is Keycloak's documented heap variable; setting it replaces its MaxRAMPercentage default.
    private static readonly ImmutableArray<string> KeycloakJvm =
        ["-e", "JAVA_OPTS_KC_HEAP=-Xms256m -Xmx1024m -XX:MaxMetaspaceSize=384m"];

    /// <summary>Settings a container takes only at creation (its environment, its hosts file), beside the caps.</summary>
    public ImmutableArray<string> CreateOptions => Kind == HostServiceKind.Keycloak ? [.. KeycloakJvm, "--add-host", $"{KeycloakTls.Host}:127.0.0.1"] : [];

    /// <summary>The label naming what a container was made with; <c>up</c> keeps one made otherwise and says so (<see cref="IsOutdated"/>).</summary>
    public const string ConfigLabel = "testwalk.service-config";

    /// <summary>
    /// The settings label's earlier name. testwalk up to 0.5.0 removes a Keycloak, runs' realms and all, unless one of the two labels
    /// holds the digest of its own settings; a new Keycloak carries <see cref="EarlierKeycloakDigest"/> here, so those builds keep it.
    /// </summary>
    public const string EarlierConfigLabel = "worktrack.service-config";

    /// <summary>The <see cref="ConfigDigest"/> of the Keycloak of every release up to 0.5.0.</summary>
    public const string EarlierKeycloakDigest = "a9742349f38567b9";

    /// <summary>A digest of everything a container is made with but cannot change in place.</summary>
    public string ConfigDigest => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
        string.Join("\u0001", [Image, .. CreateOptions, .. HealthCheck, .. Command]))))[..16].ToLowerInvariant();

    /// <summary>The label saying when the certificate a Keycloak was made with expires (<see cref="KeycloakTls"/>).</summary>
    public const string CertificateLabel = "testwalk.service-certificate-until";

    /// <summary>How long before its certificate expires a container counts as outdated.</summary>
    private static readonly TimeSpan CertificateNotice = TimeSpan.FromDays(90);

    /// <summary>
    /// Whether a container with these <paramref name="labels"/> lacks settings this build gives a new one, or holds a certificate about to expire.
    /// Only an image with such settings is judged, so a Postgres, which has none, never is.
    /// </summary>
    public bool IsOutdated(IReadOnlyDictionary<string, string> labels, DateTimeOffset now) => !CreateOptions.IsEmpty
        && (labels.GetValueOrDefault(ConfigLabel) != ConfigDigest
            || !DateTimeOffset.TryParse(labels.GetValueOrDefault(CertificateLabel), CultureInfo.InvariantCulture, out var until)
            || until - now < CertificateNotice);

    private static readonly ImmutableArray<string> PostgresCommand =
        ["-c", "max_connections=300", "-c", "fsync=off", "-c", "synchronous_commit=off", "-c", "full_page_writes=off"];

    // Inside the start period docker probes at the start interval, so a start (a restart after a
    // reboot, or a container `up` started) is seen healthy within a tenth of a second of Postgres
    // accepting, not up to a whole interval later. After it, a probe every HealthInterval: each one
    // is a `docker exec`, and at one a second the probes alone held an idle Postgres 18 at 32% of a
    // core and the Keycloak at 26% (the same images unprobed: 0.2% and 0.9%).
    private static ImmutableArray<string> PostgresHealth(string startPeriod) =>
        ["--health-cmd", "pg_isready -q -h 127.0.0.1 -U postgres", "--health-interval", HealthInterval, "--health-start-period", startPeriod,
            "--health-start-interval", "100ms", "--health-retries", "3"];

    /// <summary>
    /// How often docker probes a service once its start period is over. Readiness is seen at the
    /// start interval, so this only bounds how late a service that died is reported unhealthy.
    /// </summary>
    public const string HealthInterval = "30s";

    // The image has bash but neither curl nor wget: the probe is an HTTP request over bash's /dev/tcp.
    private static readonly ImmutableArray<string> KeycloakHealth =
    [
        "--health-cmd",
        "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /realms/master HTTP/1.1\\r\\nHost: localhost\\r\\nConnection: close\\r\\n\\r\\n' >&3 && head -n 1 <&3 | grep -q ' 200 '",
        "--health-interval", HealthInterval, "--health-start-period", "300s", "--health-start-interval", "1s", "--health-retries", "3",
    ];

    /// <summary>Every kind and major this build can bring up.</summary>
    public static readonly ImmutableArray<HostServiceImage> All =
    [
        new(HostServiceKind.Postgres, "16", "postgres:16", 5432, "postgres", PostgresHealth("120s"), PostgresCommand),
        new(HostServiceKind.Postgres, "17", "postgres:17", 5432, "postgres", PostgresHealth("120s"), PostgresCommand),
        new(HostServiceKind.Postgres, "18", "postgres:18", 5432, "postgres", PostgresHealth("120s"), PostgresCommand),
        new(HostServiceKind.Keycloak, "26", "quay.io/keycloak/keycloak:26.3.3", 8080, "admin", KeycloakHealth,
            ["start-dev", "--http-max-queued-requests=200", "--https-port=443",
                $"--https-certificate-file={KeycloakTls.CertificatePath}", $"--https-certificate-key-file={KeycloakTls.KeyPath}"]),
    ];

    /// <summary>What <c>services up</c> brings up outside a repository whose file names its services.</summary>
    public static readonly ImmutableArray<(HostServiceKind Kind, string Major)> Defaults =
        [(HostServiceKind.Postgres, "18"), (HostServiceKind.Keycloak, "26")];

    /// <summary>The container name's stem after the prefix: <c>pg18</c>, <c>kc26</c>.</summary>
    public string Stem => (Kind == HostServiceKind.Postgres ? "pg" : "kc") + Major;

    /// <summary>The environment the image reads its admin account from, as an env file's lines.</summary>
    public string AdminEnvironment(HostService service) => Kind == HostServiceKind.Postgres
        ? $"POSTGRES_PASSWORD={service.AdminPassword}\n"
        : $"KC_BOOTSTRAP_ADMIN_USERNAME={service.AdminUser}\nKC_BOOTSTRAP_ADMIN_PASSWORD={service.AdminPassword}\n";
}

/// <summary>
/// <c>testwalk services up | status</c>: this host's shared test services. <c>up</c> brings up
/// the services the repository's <c>worktrack-test.kdl</c> declares, at their majors (with no such
/// file, Postgres 18 and Keycloak 26): it writes each new one's entry (a free loopback port and a
/// generated admin password) to the services file before making its container, starts an existing
/// container and never removes one that has run, waits for docker's health check, and proves the admin
/// credentials by a status code. A container it makes has no restart policy, and one it keeps loses
/// its policy: the host's services stop when nothing uses them (<see cref="ServiceLease"/>, or an idle stopper outside testwalk) and start
/// on demand (<see cref="StartStoppedAsync"/>, which <c>testwalk</c> runs before its builds). <c>status</c> prints each recorded service's container, port,
/// health, CPU limit and how often it was throttled at it. Neither prints a password. The host's services belong to no run and carry no
/// <see cref="TmanRunLabel"/>; throwaway ones under <see cref="PrefixVariable"/> carry the making run's.
/// </summary>
public static partial class ServicesCommand
{
    /// <summary>A test may name the containers it makes apart from the host's own (<c>testwalk-test-</c>).</summary>
    public const string PrefixVariable = "TESTWALK_TEST_SERVICES_PREFIX";

    public const string DefaultPrefix = "testwalk-test-";

    /// <summary>The host's own containers made under testwalk's earlier name, which its services file goes on naming.</summary>
    public const string EarlierDefaultPrefix = "worktrack2-test-";

    public const string UpCommand = "testwalk services up";

    /// <summary>
    /// None: a service stopped because nothing used it stays stopped across a reboot until a run that
    /// needs it starts it (<see cref="StartStoppedAsync"/>).
    /// </summary>
    public const string RestartPolicy = "no";

    public static async Task<int> RunAsync(IReadOnlyList<string> args, Func<string, string?> environment, string workingDirectory, string home,
        TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        var file = HostServicesFile.PathUnder(home);
        switch (args)
        {
            case ["up"]:
                return await UpAsync(environment, workingDirectory, file, ServiceLease.DirectoryUnder(home), stdout, stderr, ct);
            case ["status"]:
                return await StatusAsync(environment, file, stdout, stderr, ct);
            case [ServiceLease.ReleaseVerb, var docker, var leases, ..]:
                try
                {
                    // The watcher became this process, so its pid is the user's. Not cancelled by a signal: who clears up wants the service gone too.
                    await ServiceLease.ReleaseAsync(new DockerCli(docker), leases, args.Skip(3), Environment.ProcessId, CancellationToken.None);
                    return CheckExitCodes.Pass;
                }
                catch (Exception e) when (e is DockerException or IOException)
                {
                    return await FailAsync(stderr, CheckExitCodes.Unreadable, e.Message);
                }
            default:
                await stderr.WriteLineAsync("testwalk: services takes `up` or `status`");
                return CheckExitCodes.Usage;
        }
    }

    /// <summary>
    /// Starts each of <paramref name="services"/>' containers that exists and is stopped, <paramref name="lease"/> noting this run's use of it, then waits
    /// until every existing one is healthy. One that exists also takes its CPU limit (<see cref="ServiceCpu"/>), in place. It never makes, removes or recreates a container, so the
    /// port and admin password the services file keeps stay the container's. Returns the containers it
    /// started and those that do not exist (whose service <c>services up</c> makes); a start or a health
    /// check that fails throws <see cref="DockerException"/> quoting the container's log.
    /// <para>Services shut down when active work is done and start on demand: the last run that uses one stops it
    /// (<see cref="ServiceLease"/>), as a host may one that nothing used for 30 minutes, so the
    /// next run that needs it starts it here rather than failing on a refused connection.</para>
    /// </summary>
    public static async Task<(ImmutableArray<string> Started, ImmutableArray<string> Absent)> StartStoppedAsync(
        DockerCli docker, ServiceLease lease, IEnumerable<HostService> services, CancellationToken ct)
    {
        var started = new List<string>();
        var absent = new List<string>();
        var present = new List<string>();
        foreach (var service in services.DistinctBy(s => s.Container))
        {
            var container = service.Container;
            switch (await lease.StartAsync(container, ct))
            {
                case null:
                    absent.Add(container);
                    continue;
                case true:
                    started.Add(container);
                    break;
            }
            present.Add(container);
            // Before the health check: a start is what a service needs its CPUs for most.
            if (await ServiceCpu.UpdateOptionsAsync(docker, service, ct) is { IsEmpty: false } cpus)
                await docker.RunAsync(["update", .. cpus, container], null, ct);
        }
        await Task.WhenAll(present.Select(c => docker.WaitHealthyAsync(c, ct)));
        return ([.. started], [.. absent]);
    }

    /// <summary>
    /// <c>docker start</c> on <paramref name="container"/> unless it is running: true when it started it,
    /// false when it was running, null when there is no such container. One that never started counts as none: another
    /// `up` is still making it, or was stopped before it was whole, and the next `up` makes it again. Two runs starting one container
    /// at once both succeed (docker starts a running container as a no-op).
    /// </summary>
    internal static async Task<bool?> StartIfStoppedAsync(DockerCli docker, string container, CancellationToken ct)
    {
        if (await docker.InspectAsync(container, ct) is not { State: not "created" } state) return null;
        if (state.State == "running") return false;
        await docker.RunAsync(["start", container], null, ct);
        return true;
    }

    /// <summary>The file one <c>services up</c> holds exclusively from before it reads <paramref name="file"/> until its last health check.</summary>
    public static string LockPath(string file) => file + ".lock";

    private static async Task<int> UpAsync(Func<string, string?> environment, string workingDirectory, string file, string leases,
        TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        // Two at once would each pick a port and a password and write the file, and only one
        // container would be made: the file would keep a password its container does not have.
        // 0700 as the file's writer makes it.
        if (!OperatingSystem.IsLinux())
            return await FailAsync(stderr, CheckExitCodes.Missing, "the host's test services (postgres, keycloak) are brought up on Linux only; run the tiers that need them there");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        FileStream held;
        try
        {
            held = new FileStream(LockPath(file), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException e)
        {
            return await FailAsync(stderr, CheckExitCodes.Unreadable,
                $"another `{UpCommand}` is running on this host: it holds {LockPath(file)} ({e.Message}); run this again when it ends");
        }
        await using (held) return await UpHeldAsync(environment, workingDirectory, file, leases, stdout, stderr, ct);
    }

    private static async Task<int> UpHeldAsync(Func<string, string?> environment, string workingDirectory, string file, string leases,
        TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        var prefix = Runs.EarlierNames.Read(environment, PrefixVariable) ?? DefaultPrefix;
        if (!ContainerName().IsMatch(prefix))
            return await FailAsync(stderr, CheckExitCodes.Usage, $"{PrefixVariable} '{prefix}' is not a container name prefix (lower case, digits, '.', '_', '-')");
        // The host's own services outlive every run by design and belong to none. Throwaway ones
        // (a test's, under its own prefix) are the making run's: tman removes them once that run is
        // gone, even when the test died before its fixture's end removed them.
        string[] owner = prefix is DefaultPrefix or EarlierDefaultPrefix ? [] : ["--label", TmanRunLabel.For(environment("TMAN_RUN_ID"))];

        ImmutableArray<(HostServiceKind Kind, string Major)> wanted;
        var plan = ModuleMap.PathIn(workingDirectory);
        if (File.Exists(plan))
        {
            TestPlan read;
            try
            {
                read = TestPlanFile.Read(await File.ReadAllTextAsync(plan, ct), Path.GetDirectoryName(Path.GetFullPath(plan)));
            }
            catch (TestPlanRefusedException e)
            {
                return await FailAsync(stderr, CheckExitCodes.Usage, e.In(Path.GetFileName(plan)));
            }
            wanted = [
                .. read.Postgres is { } pg ? [(HostServiceKind.Postgres, pg.Major)] : Array.Empty<(HostServiceKind, string)>(),
                .. read.Keycloak is { } kc ? [(HostServiceKind.Keycloak, kc.Major)] : Array.Empty<(HostServiceKind, string)>(),
            ];
            if (wanted.IsEmpty)
                return await FailAsync(stderr, CheckExitCodes.Usage, $"{plan} declares no postgres and no keycloak, so this repository needs no host service");
        }
        else
            wanted = HostServiceImage.Defaults;

        var images = new List<HostServiceImage>();
        foreach (var (kind, major) in wanted)
        {
            if (HostServiceImage.All.FirstOrDefault(i => i.Kind == kind && i.Major == major) is not { } image)
                return await FailAsync(stderr, CheckExitCodes.Usage, $"this build has no image for {HostServicesFile.NameOf(kind)} {major}; it runs " +
                    string.Join(", ", HostServiceImage.All.Where(i => i.Kind == kind).Select(i => i.Major)));
            images.Add(image);
        }

        if (DockerCli.Find(environment("PATH")) is not { } docker)
            return await FailAsync(stderr, CheckExitCodes.Missing, $"{HostTools.NotOnPath("docker")}. The host's test services are containers");

        ImmutableArray<HostService> recorded;
        try
        {
            recorded = HostServicesFile.Read(file);
        }
        catch (HostServicesFileException e)
        {
            return await FailAsync(stderr, CheckExitCodes.Unreadable, e.Message);
        }

        try
        {
            // Each new service's entry is on disk before its container exists, so a container never
            // runs with an admin password nobody kept.
            var services = new List<(HostServiceImage Image, HostService Service, bool Exists)>();
            var added = new List<HostService>();
            foreach (var image in images)
            {
                var service = recorded.FirstOrDefault(s => s.Kind == image.Kind && s.Major == image.Major);
                var container = service?.Container ?? prefix + image.Stem;
                var state = await docker.InspectAsync(container, ct);
                // One that never started is what an `up` that was stopped left half made, perhaps without its certificate: nothing is in it.
                // `-v` takes the unnamed volume docker made for it along; docker keeps a named one.
                if (service is not null && state is { State: "created" })
                {
                    await docker.RunAsync(["rm", "-v", container], null, ct);
                    state = null;
                }
                var exists = state is not null;
                // A container cannot take changed settings in place, and making it again takes every realm in it along, those of runs
                // in progress too. Only the host's owner knows when nothing uses it, so `up` keeps it and says what to do then.
                if (exists && service is not null && image.IsOutdated(await LabelsAsync(docker, container, ct), DateTimeOffset.UtcNow))
                    await stderr.WriteLineAsync($"testwalk: {container} was made with other settings than this build's, or its certificate is about to expire, and is kept as it is. "
                        + $"When no run uses it, `docker rm -f -v {container}` and `{UpCommand}` make it again on the same port and admin password");
                if (service is null)
                {
                    if (exists)
                        return await FailAsync(stderr, CheckExitCodes.Unreadable,
                            $"{container} exists but {file} has no {HostServicesFile.NameOf(image.Kind)} {image.Major}, so its admin password is unknown; remove the container to have it made again");
                    var taken = recorded.Concat(added).Select(s => s.Port).ToHashSet();
                    service = new HostService(image.Kind, image.Major, container, FreePort(taken), image.AdminUser,
                        PostgresAdmin.NewPassword());
                    added.Add(service);
                }
                services.Add((image, service, exists));
            }
            if (added.Count > 0)
            {
                HostServicesFile.Write(file, [.. recorded, .. added]);
                await stderr.WriteLineAsync($"testwalk: wrote {file} (mode 0600) for {string.Join(", ", added.Select(s => s.Name))}");
                // Until every reader uses testwalk's names, a host whose services file has its earlier name keeps one set in both.
                if (Path.GetDirectoryName(Path.GetDirectoryName(file)) is { } config
                    && Path.Combine(config, Runs.EarlierNames.EarlierDirectory, Path.GetFileName(file)) is var earlier
                    && earlier != file && File.Exists(earlier))
                    HostServicesFile.Write(earlier, [.. recorded, .. added]);
            }

            foreach (var (image, service, exists) in services)
            {
                if (exists)
                {
                    // A kept container takes this build's caps and restart policy in place: docker update changes
                    // them on a running container without a restart, so a change reaches every host at its next `up`.
                    // A memory limit above this build's stays: lowering it can get the service OOM-killed under other projects' runs.
                    var memory = Math.Max(await docker.MemoryLimitAsync(service.Container, ct), HostServiceImage.LeastMemoryBytes);
                    await docker.RunAsync(["update", "--restart", RestartPolicy, .. HostServiceImage.MemoryCaps(memory),
                        .. await ServiceCpu.UpdateOptionsAsync(docker, service, ct), service.Container], null, ct);
                    await ServiceLease.KeepAsync(docker, leases, service.Container, ct);
                    await stdout.WriteLineAsync($"{service.Container}: kept" + (memory > HostServiceImage.LeastMemoryBytes
                        ? string.Create(CultureInfo.InvariantCulture,
                            $", with its memory limit of {memory / (1024 * 1024)} MB, which is higher than testwalk's {HostServiceImage.LeastMemoryBytes / (1024 * 1024)} MB")
                        : ""));
                }
                else
                {
                    var cpus = await ServiceCpu.LimitOfAsync(docker, service, ct);
                    var tls = image.Kind == HostServiceKind.Keycloak ? KeycloakTls.Files(DateTimeOffset.UtcNow) : default((string Tar, DateTimeOffset Until)?);
                    string[] keycloakLabels = tls is { Until: var until }
                        ? ["--label", $"{HostServiceImage.EarlierConfigLabel}={HostServiceImage.EarlierKeycloakDigest}", "--label",
                            string.Create(CultureInfo.InvariantCulture, $"{HostServiceImage.CertificateLabel}={until:yyyy-MM-ddTHH:mm:ssZ}")]
                        : [];
                    await docker.RunAsync([
                        "create", "--name", service.Container, "--restart", RestartPolicy, .. owner, "--cpus", cpus.ToString(CultureInfo.InvariantCulture),
                        .. HostServiceImage.MemoryCaps(HostServiceImage.LeastMemoryBytes), .. image.CreateOptions,
                        "--label", $"{HostServiceImage.ConfigLabel}={image.ConfigDigest}", .. keycloakLabels,
                        "-p", $"{HostService.Host}:{service.Port}:{image.ContainerPort}", "--env-file", "/dev/stdin",
                        .. image.HealthCheck, image.Image, .. image.Command,
                    ], image.AdminEnvironment(service), ct);
                    if (tls is { Tar: var tar }) await docker.RunAsync(["cp", "-", $"{service.Container}:{KeycloakTls.Directory}"], tar, ct);
                    await docker.RunAsync(["start", service.Container], null, ct);
                    await stdout.WriteLineAsync($"{service.Container}: created");
                }
            }

            // Keycloak's first start takes a minute; the services come up side by side.
            await Task.WhenAll(services.Select(async s =>
            {
                await docker.WaitHealthyAsync(s.Service.Container, ct);
                await ProveAdminAsync(s.Service, ct);
            }));
            foreach (var (_, service, _) in services)
                await stdout.WriteLineAsync($"{service.Container}: {service.Name} healthy on {HostService.Host}:{service.Port}, admin login checked");
            return CheckExitCodes.Pass;
        }
        catch (Exception e) when (e is DockerException or KeycloakException or NpgsqlException or HttpRequestException)
        {
            return await FailAsync(stderr, CheckExitCodes.Unreadable, e.Message);
        }
    }

    private static async Task<IReadOnlyDictionary<string, string>> LabelsAsync(DockerCli docker, string container, CancellationToken ct) =>
        JsonSerializer.Deserialize(await docker.RunAsync(["container", "inspect", "-f", "{{json .Config.Labels}}", container], null, ct),
            LabelsJson.Default.DictionaryStringString) ?? [];

    private static async Task<int> StatusAsync(Func<string, string?> environment, string file, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        ImmutableArray<HostService> recorded;
        try
        {
            recorded = HostServicesFile.Read(file);
        }
        catch (HostServicesFileException e)
        {
            return await FailAsync(stderr, CheckExitCodes.Unreadable, e.Message);
        }
        if (recorded.IsEmpty) return await FailAsync(stderr, CheckExitCodes.Missing, $"{file} names no test service; run `{UpCommand}`");
        if (DockerCli.Find(environment("PATH")) is not { } docker)
            return await FailAsync(stderr, CheckExitCodes.Missing, $"{HostTools.NotOnPath("docker")}. The host's test services are containers");

        var healthy = true;
        foreach (var service in recorded)
        {
            string health, cpu = "";
            try
            {
                if (await docker.InspectAsync(service.Container, ct) is { } state)
                {
                    health = state.State == "running" ? state.Health : state.State;
                    var limit = await docker.CpuLimitAsync(service.Container, ct);
                    cpu = "  " + ServiceCpu.Said(limit);
                    if (state.State == "running" && limit > 0)
                        cpu += (await docker.CpuSlicesAsync(service.Container, ct))?.ShareSince(default) is { } share
                            ? $", throttled in {ServiceCpu.Percent(share)} of its time slices since it started"
                            : ", throttling not measured";
                }
                else
                    health = "no container";
            }
            catch (DockerException e)
            {
                return await FailAsync(stderr, CheckExitCodes.Unreadable, e.Message);
            }
            healthy &= health == "healthy";
            await stdout.WriteLineAsync($"{service.Container}  {service.Name}  {HostService.Host}:{service.Port}  {health}{cpu}");
        }
        if (healthy) return CheckExitCodes.Pass;
        await stderr.WriteLineAsync($"testwalk: a service is not healthy; `{UpCommand}` starts what is stopped");
        return CheckExitCodes.Missing;
    }

    /// <summary>Proves the admin credentials the file records are the service's, by a login and its status alone.</summary>
    internal static async Task ProveAdminAsync(HostService service, CancellationToken ct)
    {
        if (service.Kind == HostServiceKind.Postgres)
        {
            await using var source = PostgresAdmin.DataSource(service, "postgres");
            await using var command = source.CreateCommand("select 1");
            await command.ExecuteScalarAsync(ct);
            return;
        }
        var status = await new KeycloakAdmin(service).TokenStatusAsync(ct);
        if (status != HttpStatusCode.OK)
            throw new KeycloakException($"{service.Container}: the admin token request answered {(int)status}, not 200; the file's admin password is not this Keycloak's");
    }

    /// <summary>
    /// A loopback port free now and not in <paramref name="taken"/>, from <see cref="LoopbackPort"/>:
    /// docker publishes it after the pick and on every restart of the container, so it must be one no
    /// <c>bind(0)</c> or outgoing connection is ever handed.
    /// </summary>
    private static int FreePort(IReadOnlySet<int> taken)
    {
        while (true)
        {
            var port = LoopbackPort.Pick();
            if (!taken.Contains(port)) return port;
        }
    }

    private static async Task<int> FailAsync(TextWriter stderr, int exit, string message)
    {
        await stderr.WriteLineAsync($"testwalk: {message}");
        return exit;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_.-]*$")]
    private static partial Regex ContainerName();
}

/// <summary>Reads a container's labels as docker prints them.</summary>
[System.Text.Json.Serialization.JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class LabelsJson : System.Text.Json.Serialization.JsonSerializerContext;
