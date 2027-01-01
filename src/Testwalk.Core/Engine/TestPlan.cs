using System.Collections.Immutable;
using Testwalk.Reports;
using Testwalk.Config;

namespace Testwalk.Engine;

/// <summary>A service a tier can need: the run provisions it before the first tier that does.</summary>
public enum TestService { Postgres, Keycloak, Serve }

/// <summary>A command the file names, with the line it is on for messages.</summary>
public sealed record PlanCommand(ImmutableArray<string> Argv, int Line);

/// <summary>The per-run database: the migrations that build its template, the files whose blobs key that template, the app's group role.</summary>
public sealed record PostgresPlan(string Major, PlanCommand Migrate, ImmutableArray<string> Schema, string AppRole, int Line);

/// <summary>The per-run realm, imported from the project's realm export.</summary>
public sealed record KeycloakPlan(string Major, string Realm, int Line);

/// <summary>
/// The warm server: its command, the path answering 2xx once it is ready, how long to wait before
/// asking again when it is not yet listening or answers otherwise, how long it has to exit after
/// SIGTERM before it is killed, and its environment.
/// </summary>
public sealed record ServePlan(PlanCommand Command, string Ready, TimeSpan ReadyEvery, TimeSpan StopGrace,
    ImmutableArray<KeyValuePair<string, string>> Environment, int Line);

/// <summary>The most a <c>bundle</c>'s gzip sizes may sum to, in bytes, under a build output directory.</summary>
public sealed record BundleLimit(string Directory, long MaxBytes);

/// <summary>
/// One tier: how to run it, how a selection reaches it (<see cref="Select"/>'s arguments with
/// <c>{select}</c> standing for the items; joined by <see cref="SelectJoin"/> when it is set), the
/// reports it leaves, and what it is judged against. Absent limits are not judged.
/// <see cref="Playwright"/> is the directory of the tier's Playwright project, whose pinned
/// headless shell the runner installs before it (<see cref="PlaywrightBrowsers"/>).
/// <see cref="Tolerance"/> is how many times its load-scaled line a time may reach and be only a
/// warning: the tier's own <c>tolerance</c>, else the file's, else <see cref="TierJudge.DefaultTolerance"/>.
/// <see cref="QueryCost"/> says the tier's route records are judged by what each request cost the database.
/// </summary>
public sealed record TestTier(
    string Name,
    int Line,
    PlanCommand Run,
    ImmutableArray<string> Select,
    string? SelectJoin,
    TestReport Reports,
    long? Floor,
    Duration? Budget,
    ImmutableArray<TestService> Needs,
    bool NamedOnly,
    TimeSpan? RouteP95,
    TimeSpan? PerCall,
    BundleLimit? Bundle,
    string? Playwright,
    long Tolerance,
    bool QueryCost)
{
    /// <summary>Whether a selection reaches the tier: its own <c>select</c>, its <c>runner</c>'s filters, or a driver (or statewalk) choosing among its tests.</summary>
    public bool DeclaresSelect => !Select.IsDefaultOrEmpty || Runner is not null || Driver is not null || !Models.IsEmpty;

    /// <summary>What a <c>run</c> tier runs its tests with and the test files it owns, for testwalk to write the filters of a selection; null when it does not say.</summary>
    public TierRunner? Runner { get; init; }

    /// <summary>The tier's driver (<c>driver</c> or <c>driver-command</c>), which lists, orders and runs its tests; null for a tier run whole.</summary>
    public Drivers.TierDriver? Driver { get; init; }

    /// <summary>
    /// Whether the tier's driver is asked for the selected tests before the run's services start: it alone knows them, and they start, or its
    /// browser is installed, for nothing when there are none. Any other driver tier lists in its turn.
    /// </summary>
    public bool ListsBeforeServices => Driver is not null && (!Needs.IsEmpty || Playwright is not null);

    /// <summary>The duration a driver tier's batches aim at (<c>batch-target "20s"</c>); null for the default.</summary>
    public TimeSpan? BatchTarget { get; init; }

    /// <summary>How many of the tier's batches run at once (<c>slots 4</c>); null for the run's (half the cores).</summary>
    public int? Slots { get; init; }

    /// <summary>The groups that need the machine alone (<c>alone "**/daemon"</c>), and those of which two parts may run at once (<c>side-by-side</c>).</summary>
    public Batching.GroupMarks Marks { get; init; } = Batching.GroupMarks.None;

    /// <summary>How long a batch may go without a test's result before it is voided (<c>batch-stall "10m"</c>); null for the default.</summary>
    public TimeSpan? BatchStall { get; init; }

    /// <summary>How many times a driver tier runs a failed test again alone before it counts as failed; passing on one labels it a flake.</summary>
    public int FlakeRetries { get; init; } = 1;

    /// <summary>The statewalk commands a <c>models</c> tier runs (<c>statewalk "check" "model.kdl"</c>), in file order; empty for any other tier.</summary>
    public ImmutableArray<Models.ModelCheck> Models { get; init; } = [];

    /// <summary>
    /// The paths that reach the tier in <c>testwalk fast</c> (<c>watch "src/**/*.kw"</c>), beside each model node's own
    /// directory, and in <c>testwalk --reached</c>, unless it has a driver; empty when it declares none.
    /// </summary>
    public ImmutableArray<PathGlob> Watch { get; init; } = [];

    /// <summary>Whether a <see cref="Watch"/> glob matches one of <paramref name="files"/>, named from the test file's directory.</summary>
    public bool Watches(IEnumerable<string> files) => files.Any(f => Watch.Any(g => g.Matches(f)));

    /// <summary>The tier's own environment (<c>env "NAME" "value"</c>), set for every process the tier runs, after the run's contract.</summary>
    public ImmutableArray<KeyValuePair<string, string>> Env { get; init; } = [];

    /// <summary>
    /// The builds the tier needs before it runs (<c>build "make" "driver"</c>), in file order, run only when the tier
    /// runs: a tier named with <c>--tier</c> does not pay for another tier's builds. A failure fails the tier.
    /// </summary>
    public ImmutableArray<PlanCommand> Builds { get; init; } = [];

    /// <summary>Whether <c>testwalk fast</c> runs this tier whole when the change reaches it (<c>fast #true</c>); a models tier's static nodes always run there.</summary>
    public bool Fast { get; init; }
}

/// <summary>
/// A project's <c>worktrack-test.kdl</c>, read strictly (<see cref="TestPlanFile"/>): the builds
/// that run once, the services it declares, its tiers in file order, the tolerance the run's
/// own budget is judged with (the file's <c>tolerance</c>, else <see cref="TierJudge.DefaultTolerance"/>),
/// and its module map (<see cref="Modules"/>, empty when it declares none).
/// </summary>
public sealed record TestPlan(
    Duration? Budget,
    Duration? SetupBudget,
    ImmutableArray<PlanCommand> Builds,
    PostgresPlan? Postgres,
    KeycloakPlan? Keycloak,
    ServePlan? Serve,
    ImmutableArray<TestTier> Tiers,
    long Tolerance)
{
    public const string FileName = ModuleMap.FileName;

    /// <summary>The modules the file declares (<c>module</c> nodes), which the modules check and module selection read.</summary>
    public ModuleMap Modules { get; init; } = ModuleMap.Empty;

    /// <summary>The application models listed as having had no driver before the rule (<c>known-undriven</c>), as the file spells them.</summary>
    public ImmutableArray<string> KnownUndriven { get; init; } = [];

    /// <summary>Whether the first failure ends a driver tier's run (<c>fail-fast</c>; also <c>--fail-fast</c>).</summary>
    public bool FailFast { get; init; }

    /// <summary>The notification hooks the file declares (<c>notify</c>, <c>notify-command</c>).</summary>
    public ImmutableArray<Notify.NotifyHook> Notify { get; init; } = [];
}

/// <summary>The file was refused at <see cref="Line"/>: nothing runs from a file that does not say exactly one thing.</summary>
public sealed class TestPlanRefusedException(int line, string message) : Exception($"{TestPlan.FileName} line {line}: {message}")
{
    public int Line { get; } = line;

    /// <summary>The refusal, naming the file it was read from.</summary>
    public string In(string fileName) => $"{fileName} line {Line}: {message}";
}
