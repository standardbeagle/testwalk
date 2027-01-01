using System.Collections.Immutable;
using System.Net;
using System.Text.RegularExpressions;
using Testwalk.Engine;

namespace Testwalk.Tests;

/// <summary>
/// The host's shared test services, the ones <c>worktrack test services up</c> keeps on this host
/// (<c>testwalk-test-pg18</c>, <c>testwalk-test-kc26</c>), read from the services file under
/// the real HOME. The runner's integration tests run on them as the store tests run on
/// <c>worktrack2-testpg</c>: a run's database, roles and realm are its own and its teardown drops
/// them, so nothing a test makes is shared with another. A host without them fails each such test
/// naming the command that brings them up. One that is stopped is started, as <c>testwalk</c> starts it, and
/// stopped again after the last test process or run that used it (<see cref="ServiceLease"/>); nothing here makes or removes
/// a container, and one it finds takes its CPU limit as in any run (<see cref="ServiceCpu"/>).
/// <para>The first use also reaps what a killed test process left on them: the runs in the
/// ledgers of every ground whose owner is gone (<see cref="RunnerGround.ReapDeadGroundsAsync"/>).</para>
/// </summary>
public static partial class SharedTestServices
{
    private const string Up = "run `testwalk services up` on this host (the runner's integration tests' prerequisite, DESIGN.md: Test runner)";

    private static readonly Lazy<Task<ImmutableArray<HostService>>> Services = new(LoadAsync);

    // Rooted, never disposed: this process uses the services until it ends, however it ends.
    private static ServiceLease? _lease;

    // A host may run other majors beside these (a project pinned to Postgres 16, say), so each is chosen by its major.
    public static async Task<HostService> Postgres() => (await Services.Value).Single(s => s.Kind == HostServiceKind.Postgres && s.Major == "18");

    public static async Task<HostService> Keycloak() => (await Services.Value).Single(s => s.Kind == HostServiceKind.Keycloak && s.Major == "26");

    /// <summary>Gives <paramref name="ground"/>'s HOME the host's services file.</summary>
    public static async Task Serve(RunnerGround ground) => HostServicesFile.Write(HostServicesFile.PathUnder(ground.Home), await Services.Value);

    private static async Task<ImmutableArray<HostService>> LoadAsync()
    {
        var home = Environment.GetEnvironmentVariable("HOME") ?? throw new InvalidOperationException("HOME is not set, so the host's services file has no place");
        var path = HostServicesFile.PathUnder(home);
        if (!File.Exists(path)) throw new InvalidOperationException($"{path} does not exist: {Up}");
        var services = HostServicesFile.Read(path);
        foreach (var (kind, major) in new[] { (HostServiceKind.Postgres, "18"), (HostServiceKind.Keycloak, "26") })
        {
            if (!services.Any(s => s.Kind == kind && s.Major == major))
                throw new InvalidOperationException($"{path} names no {HostServicesFile.NameOf(kind)} {major}: {Up}");
        }
        var shared = services.Where(s => s.Major == (s.Kind == HostServiceKind.Postgres ? "18" : "26")).ToArray();
        if (DockerCli.Find(Environment.GetEnvironmentVariable("PATH")) is { } docker)
        {
            // Keycloak's start takes up to a minute; its health check's start period bounds it.
            using var starting = new CancellationTokenSource(TimeSpan.FromMinutes(6));
            try
            {
                _lease = new ServiceLease(docker, ServiceLease.DirectoryUnder(home), shared.Select(s => s.Container));
                await ServicesCommand.StartStoppedAsync(docker, _lease, shared, starting.Token);
            }
            catch (Exception e) when (e is DockerException or OperationCanceledException)
            {
                throw new InvalidOperationException($"a shared test service could not be started ({e.Message}): {Up}", e);
            }
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var postgres = services.Single(s => s.Kind == HostServiceKind.Postgres && s.Major == "18");
        try
        {
            await PostgresAdmin.ExecuteAsync(PostgresAdmin.Admin(postgres), "select 1", deadline.Token);
        }
        catch (Exception e) when (e is Npgsql.NpgsqlException or OperationCanceledException)
        {
            throw new InvalidOperationException($"{postgres.Container} on {HostService.Host}:{postgres.Port} does not answer its admin login ({e.Message}): {Up}", e);
        }
        var keycloak = services.Single(s => s.Kind == HostServiceKind.Keycloak && s.Major == "26");
        HttpStatusCode status;
        try
        {
            status = await new KeycloakAdmin(keycloak).TokenStatusAsync(deadline.Token);
        }
        catch (Exception e) when (e is HttpRequestException or KeycloakException or OperationCanceledException)
        {
            throw new InvalidOperationException($"{keycloak.Container} on {HostService.Host}:{keycloak.Port} does not answer ({e.Message}): {Up}", e);
        }
        if (status != HttpStatusCode.OK)
            throw new InvalidOperationException($"{keycloak.Container}'s admin token request answered {(int)status}: {Up}");
        await RunnerGround.ReapDeadGroundsAsync(services);
        return services;
    }
}

/// <summary>
/// Throwaway host services of this test process's own, made by <c>worktrack test services up</c>
/// itself (in this process, as Program.cs runs it) under a container prefix and a HOME of their
/// own, for the tests of <c>services up</c>, which stop and remake containers no other test may
/// touch. The prefix names this process (<c>wtt-it-&lt;pid&gt;-&lt;start time&gt;-</c>), so each
/// fixture's start removes the throwaway containers of a test process that was killed before its
/// fixture's end removed them; every container the file names is removed at the end.
/// </summary>
public abstract partial class HostServicesFixture : IAsyncLifetime
{
    private const string ContainerPrefix = "wtt-it-";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"worktrack-test-services-{Guid.NewGuid():N}");

    private static readonly DockerCli Docker = DockerCli.Find(System.Environment.GetEnvironmentVariable("PATH"))
        ?? throw new InvalidOperationException("the services tests run docker, and there is none on PATH");

    /// <summary>What <c>services up</c> brings up: the <c>worktrack-test.kdl</c> it reads.</summary>
    protected abstract string Plan { get; }

    /// <summary>The HOME the services file is under.</summary>
    public string Home => Path.Combine(_root, "home");

    public string Prefix { get; } = $"{ContainerPrefix}{RunnerGround.OwnerTag.Replace('.', '-')}-{Ulid.NewUlid().ToString().ToLowerInvariant()[^4..]}-";

    public string File => HostServicesFile.PathUnder(Home);

    public ImmutableArray<HostService> Services { get; private set; } = [];

    /// <summary>What the fixture's own <c>services up</c> printed, for the tests of that command.</summary>
    public RunnerOutput Up { get; private set; } = new(-1, "", "");

    public HostService Postgres => Services.Single(s => s.Kind == HostServiceKind.Postgres);

    public HostService Keycloak => Services.Single(s => s.Kind == HostServiceKind.Keycloak);

    /// <summary>The directory <c>services up</c> runs in, holding <see cref="Plan"/>.</summary>
    public string UpDirectory => Path.Combine(_root, "up");

    public string? Environment(string name) => name switch
    {
        "HOME" => Home,
        ServicesCommand.PrefixVariable => Prefix,
        _ => System.Environment.GetEnvironmentVariable(name),
    };

    /// <summary>Runs <c>worktrack test services <paramref name="args"/></c> against this fixture's HOME and prefix.</summary>
    public async Task<RunnerOutput> RunServices(params string[] args)
    {
        // A new Keycloak's first start and first admin login run on its few capped CPUs; beside a whole suite on a busy
        // runner they took past 300 s (healthy, then the first token request still unanswered at
        // 300 s), so the fixture waits long enough for a loaded host, and a hung one still ends.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(600));
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        try
        {
            var exit = await TestCommand.RunAsync(["services", .. args], Environment, UpDirectory, TimeProvider.System, new CpuPressure(), stdout, stderr, deadline.Token);
            return new RunnerOutput(exit, stdout.ToString(), stderr.ToString());
        }
        catch (OperationCanceledException e) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"`services {string.Join(' ', args)}` did not end within 600 s: {e.Message}\nstdout:\n{stdout}\nstderr:\n{stderr}", e);
        }
    }

    /// <summary>What <c>services status</c> prints for a healthy <paramref name="service"/>, whole: only the throttled share varies.</summary>
    public static async Task<string> HealthyStatusLine(HostService service)
    {
        var limit = ServiceCpu.Said(await Docker.CpuLimitAsync(service.Container, CancellationToken.None));
        return $"^{Regex.Escape($"{service.Container}  {service.Name}  127.0.0.1:{service.Port}  healthy  {limit}, throttled in ")}[0-9.]+% of its time slices since it started$";
    }

    public async Task InitializeAsync()
    {
        await RemoveDeadOwnersContainersAsync();
        Directory.CreateDirectory(UpDirectory);
        await System.IO.File.WriteAllTextAsync(Path.Combine(UpDirectory, TestPlan.FileName), Plan);
        Up = await RunServices("up");
        if (Up.Exit != 0) throw new InvalidOperationException($"`services up` failed for the test process's throwaway services:\n{Up}");
        Services = HostServicesFile.Read(File);
    }

    // A throwaway container whose prefix names a test process that is gone: that process was
    // killed before its fixture's end. One named for a live process is that process's.
    private static async Task RemoveDeadOwnersContainersAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var names = await Docker.RunAsync(["ps", "-a", "--filter", $"name={ContainerPrefix}", "--format", "{{.Names}}"], null, deadline.Token);
        foreach (var name in names.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (OwnedName().Match(name) is { Success: true } m && !RunnerGround.OwnerAlive($"{m.Groups[1].Value}.{m.Groups[2].Value}"))
                await Docker.RunAsync(["rm", "-f", "-v", name], null, deadline.Token);
        }
    }

    [GeneratedRegex(@"^wtt-it-([0-9]+)-([0-9]+)-")]
    private static partial Regex OwnedName();

    /// <summary>
    /// Runs <c>worktrack test <paramref name="args"/></c> in <paramref name="ground"/> on the real
    /// clock, as Program.cs does: the run's setup is real work on real services, and its wall clock
    /// is what these tests measure.
    /// </summary>
    public static Task<RunnerOutput> Run(RunnerGround ground, params string[] args) => ground.Run(TimeProvider.System, args);

    public async Task DisposeAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            foreach (var service in HostServicesFile.Read(File))
                await Docker.RunAsync(["rm", "-f", "-v", service.Container], null, deadline.Token);
        }
        finally
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }
}

/// <summary>A throwaway Postgres 18 alone: what the tests of <c>services up</c> stop and remake, up in seconds.</summary>
public sealed class PostgresServiceFixture : HostServicesFixture
{
    protected override string Plan => """
        postgres "18" {
          migrate "true"
          schema "migrations/**"
          app-role "it_app"
        }
        tier "unit" {
          run "true"
          reports "none"
        }
        """;
}

/// <summary>A throwaway Keycloak 26: <c>services up</c>'s Keycloak path, about a minute to start, for the smoke tier.</summary>
public sealed class KeycloakServiceFixture : HostServicesFixture
{
    protected override string Plan => """
        keycloak "26" {
          realm "realm.json"
        }
        tier "unit" {
          run "true"
          reports "none"
        }
        """;
}
