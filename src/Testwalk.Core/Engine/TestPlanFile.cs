using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Testwalk.Reports;
using Testwalk.Config;

namespace Testwalk.Engine;

/// <summary>
/// Reads <c>worktrack-test.kdl</c> strictly, before anything runs: an unknown node or argument, a
/// missing or extra argument, a duration or size that does not parse, a node given twice where once
/// is all it means, a <c>needs</c> naming a service the file does not declare, and a placeholder
/// that is unknown, names an undeclared service, or names one its tier does not need, and a
/// <c>module</c> node <see cref="ModuleMap.Read"/> refuses, are each refused with their line (<see cref="TestPlanRefusedException"/>). Nothing is defaulted: a limit
/// the file does not state is not judged.
/// </summary>
public static partial class TestPlanFile
{
    private static readonly IReadOnlyDictionary<string, TestService?> Placeholders = new Dictionary<string, TestService?>
    {
        ["reports"] = null,
        ["repo"] = null,
        ["select"] = null,
        ["pg.host"] = TestService.Postgres,
        ["pg.port"] = TestService.Postgres,
        ["pg.database"] = TestService.Postgres,
        ["pg.app_user"] = TestService.Postgres,
        ["pg.app_password"] = TestService.Postgres,
        ["pg.app_url"] = TestService.Postgres,
        ["pg.owner_user"] = TestService.Postgres,
        ["pg.owner_password"] = TestService.Postgres,
        ["pg.owner_url"] = TestService.Postgres,
        ["oidc.issuer"] = TestService.Keycloak,
        ["oidc.https_issuer"] = TestService.Keycloak,
        ["oidc.client_id"] = TestService.Keycloak,
        ["oidc.client_secret"] = TestService.Keycloak,
        ["app.url"] = TestService.Serve,
        ["app.port"] = TestService.Serve,
    };

    // The placeholders that carry a secret, each with the variable that carries it instead. A
    // command line is readable by every process on the host (/proc/<pid>/cmdline) for as long as the
    // process runs, so these stand only in a serve `env` value; a command reads the variable.
    private static readonly IReadOnlyDictionary<string, string> SecretPlaceholders = new Dictionary<string, string>
    {
        ["pg.app_password"] = "TESTWALK_TEST_PG_APP_PASSWORD",
        ["pg.app_url"] = "TESTWALK_TEST_PG_APP_URL",
        ["pg.owner_password"] = "TESTWALK_TEST_PG_OWNER_PASSWORD",
        ["pg.owner_url"] = "TESTWALK_TEST_PG_OWNER_URL",
        ["oidc.client_secret"] = "TESTWALK_TEST_OIDC_CLIENT_SECRET",
    };

    private static readonly IReadOnlyDictionary<string, TestService> ServiceNames = new Dictionary<string, TestService>
    {
        ["postgres"] = TestService.Postgres,
        ["keycloak"] = TestService.Keycloak,
        ["serve"] = TestService.Serve,
    };

    private static readonly IReadOnlyDictionary<string, TestReport> ReportNames = new Dictionary<string, TestReport>
    {
        ["trx"] = TestReport.Trx,
        ["junit"] = TestReport.Junit,
        ["none"] = TestReport.None,
    };

    // The migrations build the template database before any other service is up.
    private static readonly IReadOnlySet<TestService> MigrateServices = new HashSet<TestService> { TestService.Postgres };

    private static readonly string[] TopLevel = ["budget", "setup-budget", "tolerance", "build", "postgres", "keycloak", "serve", "tier", ModuleMap.NodeName, Models.KnownUndriven.Node, "fail-fast", "notify", "notify-command"];
    private static readonly string[] TierNodes =
        ["run", "select", "select-join", "reports", "floor", "budget", "needs", "named-only", "route-p95", "per-call", "tolerance", "bundle", "playwright", "query-cost",
         "driver", "driver-command", "flake-retries", "batch-target", "batch-stall", "slots", "alone", "side-by-side", "statewalk", "kw", "tlc", "watch", "fast", "env", "build", "runner", "tests"];

    /// <summary>The services the placeholders in <paramref name="arg"/> name.</summary>
    public static IEnumerable<TestService> ServicesNamedBy(string arg) =>
        Placeholder().Matches(arg).Select(m => Placeholders.GetValueOrDefault(m.Groups[1].Value)).OfType<TestService>();

    /// <summary>The name a placeholder's service is written with in the file (<c>postgres</c>).</summary>
    public static string NameOf(TestService service) => ServiceNames.First(p => p.Value == service).Key;

    /// <summary>
    /// Reads a test file. <paramref name="directory"/> is the directory the file is in, which a model glob
    /// (<c>statewalk "check" "models/*.kdl"</c>) is matched in; the current directory when not given.
    /// </summary>
    public static TestPlan Read(string text, string? directory = null)
    {
        IReadOnlyList<KdlNode> nodes;
        try
        {
            nodes = Kdl.Parse(text);
        }
        catch (KdlSyntaxException e)
        {
            // The reader's message leads with "line N, column C: "; the refusal states the line itself.
            throw new TestPlanRefusedException(e.Line, e.Message[(e.Message.IndexOf(", ", StringComparison.Ordinal) + 2)..]);
        }

        var once = new Once();
        Duration? budget = null, setupBudget = null;
        long? tolerance = null;
        var builds = ImmutableArray.CreateBuilder<PlanCommand>();
        KdlNode? postgresNode = null, keycloakNode = null, serveNode = null;
        var tierNodes = new List<KdlNode>();
        var moduleNodes = new List<KdlNode>();
        var undrivenNodes = new List<KdlNode>();
        var failFast = false;
        var notify = ImmutableArray.CreateBuilder<Notify.NotifyHook>();
        foreach (var node in nodes)
        {
            switch (node.Name)
            {
                case "budget":
                    once.Take(node);
                    budget = DurationOf(node);
                    break;
                case "setup-budget":
                    once.Take(node);
                    setupBudget = DurationOf(node);
                    break;
                case "tolerance":
                    once.Take(node);
                    tolerance = ToleranceOf(node);
                    break;
                case "build":
                    builds.Add(CommandOf(node));
                    break;
                case "postgres":
                    once.Take(node);
                    postgresNode = node;
                    break;
                case "keycloak":
                    once.Take(node);
                    keycloakNode = node;
                    break;
                case "serve":
                    once.Take(node);
                    serveNode = node;
                    break;
                case "tier":
                    tierNodes.Add(node);
                    break;
                case ModuleMap.NodeName:
                    moduleNodes.Add(node);
                    break;
                case Models.KnownUndriven.Node:
                    undrivenNodes.Add(node);
                    break;
                case "fail-fast":
                    once.Take(node);
                    if (node.Args.Count != 0 || node.Children.Count != 0) throw new TestPlanRefusedException(node.Line, "fail-fast takes no value");
                    failFast = true;
                    break;
                case "notify":
                    var hook = StringsOf(node, atLeast: 1, atMost: 2);
                    if (hook[0] != "beagleterm")
                        throw new TestPlanRefusedException(node.Line, $"notify '{hook[0]}' is not a hook; `notify \"beagleterm\"` (and the process to message), or `notify-command \"<shell command>\"`");
                    notify.Add(new Notify.NotifyHook("beagleterm", hook.Length > 1 ? hook[1] : null));
                    break;
                case "notify-command":
                    notify.Add(new Notify.NotifyHook("command", StringOf(node)));
                    break;
                default:
                    throw Unknown(node, "the top level", TopLevel);
            }
        }

        var declared = new HashSet<TestService>();
        if (postgresNode is not null) declared.Add(TestService.Postgres);
        if (keycloakNode is not null) declared.Add(TestService.Keycloak);
        if (serveNode is not null) declared.Add(TestService.Serve);

        foreach (var build in builds)
        {
            foreach (var arg in build.Argv)
                if (PlaceholderIn(arg) is { } name)
                    throw new TestPlanRefusedException(build.Line, $"'{{{name}}}': a build runs before any service or tier, so it takes no placeholder");
        }

        // The server's readiness is waited for within the setup budget; without one a server that
        // never answers would hold the run until something outside it gave up.
        if (serveNode is not null && setupBudget is null)
            throw new TestPlanRefusedException(serveNode.Line, "serve needs a top-level setup-budget: the server's start is waited for within it");

        var postgres = postgresNode is null ? null : PostgresOf(postgresNode);
        var keycloak = keycloakNode is null ? null : KeycloakOf(keycloakNode);
        var serve = serveNode is null ? null : ServeOf(serveNode, declared);

        if (tierNodes.Count == 0) throw new TestPlanRefusedException(1, "the file declares no tier; a run needs at least one `tier \"name\" { ... }`");
        var tiers = ImmutableArray.CreateBuilder<TestTier>();
        var tierLines = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var node in tierNodes)
        {
            var tier = TierOf(node, declared, tolerance ?? TierJudge.DefaultTolerance, directory ?? Environment.CurrentDirectory);
            if (!tierLines.TryAdd(tier.Name, node.Line))
                throw new TestPlanRefusedException(node.Line, $"tier '{tier.Name}' is declared twice (first on line {tierLines[tier.Name]})");
            tiers.Add(tier);
        }
        ModuleMap modules;
        try
        {
            modules = ModuleMap.Read(moduleNodes);
        }
        catch (ModuleMapRefusedException e)
        {
            throw new TestPlanRefusedException(e.Line, e.Detail);
        }
        return new TestPlan(budget, setupBudget, builds.ToImmutable(), postgres, keycloak, serve, tiers.ToImmutable(), tolerance ?? TierJudge.DefaultTolerance)
        {
            Modules = modules,
            KnownUndriven = KnownUndrivenOf(undrivenNodes, tiers, directory ?? Environment.CurrentDirectory),
            FailFast = failFast,
            Notify = notify.ToImmutable(),
        };
    }

    private static void RefuseUndrivable(ImmutableArray<string> run, int line)
    {
        var (driver, binders, binder) = (run.Contains("--driver"), run.Contains("--binders"), run.Contains("--binder"));
        if (driver == binders || binder && !binders)
            throw new TestPlanRefusedException(line, "statewalk run needs what drives the product: `\"--driver\" \"<command>\"` with its scenarios, "
                + "or `\"--binders\" \"<file>\"` for every level the model names (`\"--binder\" \"<name>\"` beside it for one of its drivers), and not both");
        const string page = Models.ModelCheck.PageOption;
        if (!run.Contains(page))
        {
            if (run.FirstOrDefault(w => w is "--checkpoint" or "--save-checkpoint") is { } ofPage)
                throw new TestPlanRefusedException(line, $"statewalk run {ofPage} is for one page: name it with `\"{page}\" \"<name>\"`");
            return;
        }
        if (!binders || binder)
            throw new TestPlanRefusedException(line, $"statewalk run {page} gets to the page through the API and walks it through the UI: it takes `\"--binders\" \"<file>\"`, without --binder or --driver");
        if (run.IndexOf(page) + 1 is var at && (at >= run.Length || run[at].StartsWith("--", StringComparison.Ordinal)))
            throw new TestPlanRefusedException(line, $"statewalk run {page} needs the name of a page in the model");
    }

    // One path is one model: a glob would let a new model join the list without a line anyone reviews.
    private static ImmutableArray<string> KnownUndrivenOf(List<KdlNode> nodes, IEnumerable<TestTier> tiers, string directory)
    {
        const string name = Models.KnownUndriven.Node;
        if (nodes.Count == 0) return [];
        var run = tiers.SelectMany(t => t.Models).Where(m => m.Tool == Models.ModelCheck.Statewalk)
            .Select(m => Models.KnownUndriven.Key(m.Model, directory)).ToHashSet(StringComparer.Ordinal);
        var lines = new Dictionary<string, int>(StringComparer.Ordinal);
        var entries = ImmutableArray.CreateBuilder<string>();
        foreach (var node in nodes)
            foreach (var entry in StringsOf(node, atLeast: 1))
            {
                if (Models.ModelGlob.IsGlob(entry))
                    throw new TestPlanRefusedException(node.Line, $"{name} '{entry}': name each model; a glob would list models nobody has written yet");
                var key = Models.KnownUndriven.Key(entry, directory);
                if (!lines.TryAdd(key, node.Line))
                    throw new TestPlanRefusedException(node.Line, $"{name} '{entry}' is given twice (first on line {lines[key]})");
                if (!run.Contains(key))
                    throw new TestPlanRefusedException(node.Line, $"{name} '{entry}': no tier has a statewalk node on it; take it off the list");
                entries.Add(entry);
            }
        return entries.ToImmutable();
    }

    private static PostgresPlan PostgresOf(KdlNode node)
    {
        var major = MajorOf(node);
        var once = new Once();
        PlanCommand? migrate = null;
        ImmutableArray<string>? schema = null;
        string? appRole = null;
        foreach (var child in node.Children)
        {
            switch (child.Name)
            {
                case "migrate":
                    once.Take(child);
                    migrate = CommandOf(child);
                    foreach (var arg in migrate.Argv)
                    {
                        if (Placeholder().Matches(arg).FirstOrDefault(m => m.Groups[1].Value.StartsWith("pg.app_", StringComparison.Ordinal)) is { } app)
                            throw new TestPlanRefusedException(child.Line,
                                $"'{app.Value}' stands for the run's app role, which does not exist while the migrations build the template; they run as the owner (TESTWALK_TEST_PG_OWNER_URL)");
                        CheckPlaceholders(arg, child.Line, MigrateServices, MigrateServices, tier: null, inSelect: false);
                    }
                    break;
                case "schema":
                    once.Take(child);
                    schema = StringsOf(child, atLeast: 1);
                    break;
                case "app-role":
                    once.Take(child);
                    appRole = StringOf(child);
                    if (!AppRoleName().IsMatch(appRole) || appRole.StartsWith("wtt_", StringComparison.Ordinal) || appRole is "postgres" or "public")
                        throw new TestPlanRefusedException(child.Line,
                            $"app-role '{appRole}' is not a group name the runner makes: lower case, digits and '_', at most 63 bytes, starting with a letter or '_', not 'postgres' or 'public' and not starting 'wtt_' (the runner's own)");
                    break;
                default:
                    throw Unknown(child, "a postgres block", ["migrate", "schema", "app-role"]);
            }
        }
        return new PostgresPlan(major,
            migrate ?? throw Missing(node, "postgres", "migrate"),
            schema ?? throw Missing(node, "postgres", "schema"),
            appRole ?? throw Missing(node, "postgres", "app-role"),
            node.Line);
    }

    private static KeycloakPlan KeycloakOf(KdlNode node)
    {
        var major = MajorOf(node);
        var once = new Once();
        string? realm = null;
        foreach (var child in node.Children)
        {
            if (child.Name != "realm") throw Unknown(child, "a keycloak block", ["realm"]);
            once.Take(child);
            realm = StringOf(child);
            if (Path.IsPathRooted(realm) || realm.Replace('\\', '/').Split('/').Contains(".."))
                throw new TestPlanRefusedException(child.Line, $"realm '{realm}' is not a file inside the repository: give it relative to the repository's root, with no '..'");
        }
        return new KeycloakPlan(major, realm ?? throw Missing(node, "keycloak", "realm"), node.Line);
    }

    private static ServePlan ServeOf(KdlNode node, IReadOnlySet<TestService> declared)
    {
        var command = new PlanCommand(ArgsOf(node, atLeast: 1), node.Line);
        foreach (var arg in command.Argv) CheckPlaceholders(arg, node.Line, declared, declared, tier: null, inSelect: false);
        var once = new Once();
        string? ready = null;
        TimeSpan? readyEvery = null, stopGrace = null;
        var environment = ImmutableArray.CreateBuilder<KeyValuePair<string, string>>();
        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var child in node.Children)
        {
            switch (child.Name)
            {
                case "ready":
                    once.Take(child);
                    ready = StringOf(child);
                    if (!ready.StartsWith('/'))
                        throw new TestPlanRefusedException(child.Line, $"ready '{ready}' is not a path on the server; write it from '/' (\"/health\")");
                    break;
                case "ready-every":
                    once.Take(child);
                    readyEvery = SpanOf(child);
                    break;
                case "stop-grace":
                    once.Take(child);
                    stopGrace = SpanOf(child);
                    break;
                case "env":
                    var pair = StringsOf(child, atLeast: 2, atMost: 2);
                    if (!EnvironmentName().IsMatch(pair[0]))
                        throw new TestPlanRefusedException(child.Line, $"'{pair[0]}' is not an environment variable name (upper case, digits, '_')");
                    if (!names.TryAdd(pair[0], child.Line))
                        throw new TestPlanRefusedException(child.Line, $"env {pair[0]} is given twice (first on line {names[pair[0]]})");
                    CheckPlaceholders(pair[1], child.Line, declared, declared, tier: null, inSelect: false, inEnv: true);
                    environment.Add(new(pair[0], pair[1]));
                    break;
                default:
                    throw Unknown(child, "a serve block", ["ready", "ready-every", "stop-grace", "env"]);
            }
        }
        return new ServePlan(command,
            ready ?? throw Missing(node, "serve", "ready"),
            readyEvery ?? throw Missing(node, "serve", "ready-every"),
            stopGrace ?? throw Missing(node, "serve", "stop-grace"),
            environment.ToImmutable(), node.Line);
    }

    private static TestTier TierOf(KdlNode node, IReadOnlySet<TestService> declared, long fileTolerance, string directory)
    {
        if (node.Args is not [string { Length: > 0 } name] || !TierName().IsMatch(name))
            throw new TestPlanRefusedException(node.Line,
                "a tier takes one name: lower-case letters, digits, '-' and '_', starting with a letter or digit (`tier \"unit\" { ... }`)");
        if (node.Children.Count == 0) throw new TestPlanRefusedException(node.Line, $"tier '{name}' has no block; it needs at least `run` and `reports`");

        var once = new Once();
        KdlNode? runnerNode = null, testsNode = null;
        KdlNode? run = null, select = null, selectJoin = null, reports = null, floor = null, budget = null, needs = null,
            namedOnly = null, routeP95 = null, perCall = null, tolerance = null, bundle = null, playwright = null, queryCost = null,
            driverNode = null, driverCommand = null, flakeRetries = null, batchTarget = null, batchStall = null, slotsNode = null, alone = null, sideBySide = null, watch = null, fast = null;
        var models = ImmutableArray.CreateBuilder<Models.ModelCheck>();
        var tierEnv = ImmutableArray.CreateBuilder<KeyValuePair<string, string>>();
        var tierBuilds = ImmutableArray.CreateBuilder<PlanCommand>();
        foreach (var child in node.Children)
        {
            if (child.Name == "env")
            {
                var pair = StringsOf(child, atLeast: 2, atMost: 2);
                if (!EnvironmentName().IsMatch(pair[0]))
                    throw new TestPlanRefusedException(child.Line, $"env '{pair[0]}' is not an environment variable name (upper case, digits, '_')");
                if (tierEnv.Any(e => e.Key == pair[0])) throw new TestPlanRefusedException(child.Line, $"env '{pair[0]}' is set twice in tier '{name}'");
                tierEnv.Add(new(pair[0], pair[1]));
                continue;
            }
            if (child.Name == "build")
            {
                tierBuilds.Add(new PlanCommand(ArgsOf(child, atLeast: 1), child.Line));
                continue;
            }
            if (child.Name == "statewalk")
            {
                var words = ArgsOf(child, atLeast: 2);
                if (!Models.ModelCheck.Commands.Contains(words[0]))
                    throw new TestPlanRefusedException(child.Line, $"statewalk '{words[0]}' is not a command a models tier runs; they are {string.Join(", ", Models.ModelCheck.Commands)}");
                if (words[0] == "gen" && !words.Contains("--out"))
                    throw new TestPlanRefusedException(child.Line, "statewalk gen writes the scenarios a later run node reads: `statewalk \"gen\" \"model.kdl\" \"--out\" \"<dir>\"`");
                if (words[0] == "run") RefuseUndrivable(words, child.Line);
                if (words.Contains(Models.ModelCheck.ExpectViolation) && words[0] is not ("check" or "tlc"))
                    throw new TestPlanRefusedException(child.Line, $"{Models.ModelCheck.ExpectViolation} is for statewalk check and tlc, which look for violations; {words[0]} does not");
                if (words[1] == Models.ModelCheck.ExpectViolation)
                    throw new TestPlanRefusedException(child.Line, $"statewalk {words[0]} takes the model first: `statewalk \"{words[0]}\" \"model.kdl\" \"{Models.ModelCheck.ExpectViolation}\"`");
                if (words.Count(w => w == Models.ModelCheck.ExpectViolation) > 1)
                    throw new TestPlanRefusedException(child.Line, $"{Models.ModelCheck.ExpectViolation} is given twice; a node names one invariant");
                models.AddRange(Models.ModelGlob.Expand(words[0], words[1..], child.Line, directory));
                continue;
            }
            if (child.Name == "kw")
            {
                var words = ArgsOf(child, atLeast: 2);
                if (!Models.ModelCheck.KwCommands.Contains(words[0]))
                    throw new TestPlanRefusedException(child.Line, $"kw '{words[0]}' is not a command a models tier runs; they are {string.Join(", ", Models.ModelCheck.KwCommands)}");
                if (!words[1].EndsWith(".kw", StringComparison.Ordinal))
                    throw new TestPlanRefusedException(child.Line, $"kw {words[0]} takes the app's .kw source first (`kw \"{words[0]}\" \"app.kw\"`), not '{words[1]}'");
                if (words[0] == "diff" && !words.Contains("--against"))
                    throw new TestPlanRefusedException(child.Line, "kw diff compares the source with a built manifest: `kw \"diff\" \"app.kw\" \"--against\" \"<runtime/manifest.json>\"`");
                var failOn = Models.KwDiff.FailOnOf(words);
                if (words.Contains("--fail-on") && words[0] != "diff")
                    throw new TestPlanRefusedException(child.Line, "--fail-on is kw diff's: it names what of the diff fails the check");
                if (failOn.FirstOrDefault(f => !Models.KwDiff.FailOn.Contains(f)) is { } bad)
                    throw new TestPlanRefusedException(child.Line, $"kw diff --fail-on '{bad}' is not one testwalk reads; it reads {string.Join(", ", Models.KwDiff.FailOn)}");
                models.Add(new Models.ModelCheck(words[0], words[1..], child.Line) { Tool = Models.ModelCheck.Kw });
                continue;
            }
            if (child.Name == "tlc")
            {
                var words = ArgsOf(child, atLeast: 1);
                if (!words[0].EndsWith(".tla", StringComparison.Ordinal))
                    throw new TestPlanRefusedException(child.Line, $"tlc takes a TLA+ module first (`tlc \"models/tla/Protocol.tla\"`), not '{words[0]}'");
                for (var i = 1; i < words.Length; i++)
                    if (Models.TlcContainer.Options.Contains(words[i]) && ++i >= words.Length)
                        throw new TestPlanRefusedException(child.Line, $"tlc {words[i - 1]} needs a value");
                    else if (words[i - 1] == "--memory" && Models.TlcContainer.ReadMemory(words[i]) is null)
                        throw new TestPlanRefusedException(child.Line, Models.TlcContainer.MemoryRule(words[i]));
                models.Add(new Models.ModelCheck("tlc", words, child.Line) { Tool = Models.ModelCheck.Tlc });
                continue;
            }
            once.Take(child);
            switch (child.Name)
            {
                case "run": run = child; break;
                case "select": select = child; break;
                case "select-join": selectJoin = child; break;
                case "reports": reports = child; break;
                case "floor": floor = child; break;
                case "budget": budget = child; break;
                case "needs": needs = child; break;
                case "named-only": namedOnly = child; break;
                case "route-p95": routeP95 = child; break;
                case "per-call": perCall = child; break;
                case "tolerance": tolerance = child; break;
                case "bundle": bundle = child; break;
                case "playwright": playwright = child; break;
                case "query-cost": queryCost = child; break;
                case "driver": driverNode = child; break;
                case "driver-command": driverCommand = child; break;
                case "flake-retries": flakeRetries = child; break;
                case "batch-target": batchTarget = child; break;
                case "batch-stall": batchStall = child; break;
                case "slots": slotsNode = child; break;
                case "alone": alone = child; break;
                case "side-by-side": sideBySide = child; break;
                case "watch": watch = child; break;
                case "fast": fast = child; break;
                case "runner": runnerNode = child; break;
                case "tests": testsNode = child; break;
                default: throw Unknown(child, $"tier '{name}'", TierNodes);
            }
        }

        var needed = ImmutableArray.CreateBuilder<TestService>();
        if (needs is not null)
        {
            foreach (var serviceName in StringsOf(needs, atLeast: 1))
            {
                if (!ServiceNames.TryGetValue(serviceName, out var service))
                    throw new TestPlanRefusedException(needs.Line, $"'{serviceName}' is not a service; a tier needs postgres, keycloak or serve");
                if (!declared.Contains(service))
                    throw new TestPlanRefusedException(needs.Line, $"tier '{name}' needs {serviceName}, which this file does not declare; add a top-level `{serviceName}` node");
                if (needed.Contains(service)) throw new TestPlanRefusedException(needs.Line, $"{serviceName} is needed twice");
                needed.Add(service);
            }
        }
        var tierNeeds = needed.ToImmutable();

        if (models.Count > 0)
        {
            foreach (var other in new[] { run, select, driverNode, driverCommand, flakeRetries, batchTarget, batchStall, alone, sideBySide }.OfType<KdlNode>())
                throw new TestPlanRefusedException(other.Line, $"tier '{name}' runs model checks, which run and judge its models: it takes no `{other.Name}`");
            if (reports is not null && StringOf(reports) != "junit")
                throw new TestPlanRefusedException(reports.Line, $"tier '{name}' runs model checks, whose results testwalk writes as junit: leave `reports` out or say junit");
            foreach (var check in models)
                foreach (var arg in check.Args) CheckPlaceholders(arg, check.Line, declared, tierNeeds, name, inSelect: false, batch: true);
        }
        Drivers.TierDriver? tierDriver = null;
        if (driverNode is not null && driverCommand is not null)
            throw new TestPlanRefusedException(driverCommand.Line, "a tier has one driver: `driver` names a built-in, `driver-command` any program");
        if (driverNode is not null)
        {
            var words = ArgsOf(driverNode, atLeast: 1);
            if (!Drivers.TierDriver.Builtins.Contains(words[0]))
                throw new TestPlanRefusedException(driverNode.Line,
                    $"'{words[0]}' is not a built-in driver; they are {string.Join(", ", Drivers.TierDriver.Builtins)} (any other program: `driver-command`)");
            tierDriver = new Drivers.TierDriver(words[0], words[1..], driverNode.Line);
        }
        else if (driverCommand is not null)
            tierDriver = new Drivers.TierDriver(null, ArgsOf(driverCommand, atLeast: 1), driverCommand.Line);
        if (tierDriver is not null)
        {
            if (run is not null) throw new TestPlanRefusedException(run.Line, $"tier '{name}' has a driver, which runs its tests: it takes no `run`");
            if (select is not null) throw new TestPlanRefusedException(select.Line, $"tier '{name}' has a driver, which selects its own tests: it takes no `select`");
            if (reports is not null && StringOf(reports) != "junit")
                throw new TestPlanRefusedException(reports.Line, $"tier '{name}' has a driver, whose results testwalk writes as junit: leave `reports` out or say junit");
            foreach (var arg in tierDriver.Args) CheckPlaceholders(arg, tierDriver.Line, declared, tierNeeds, name, inSelect: false, batch: true);
        }
        else if (flakeRetries is not null)
            throw new TestPlanRefusedException(flakeRetries.Line, "flake-retries retries a driver's failed tests alone; this tier has no driver");
        else if (new[] { batchTarget, batchStall, alone, sideBySide, models.Count > 0 ? null : slotsNode }.OfType<KdlNode>().FirstOrDefault() is { } batching)
            throw new TestPlanRefusedException(batching.Line, $"{batching.Name} shapes the batches a driver runs; this tier has no driver");
        TimeSpan? stallAfter = null;
        if (batchStall is not null)
        {
            var span = DurationOf(batchStall).Value;
            if (span <= TimeSpan.Zero) throw new TestPlanRefusedException(batchStall.Line, "batch-stall takes a duration above zero (`batch-stall \"10m\"`)");
            stallAfter = span;
        }
        int? slotCount = null;
        if (slotsNode is not null)
        {
            if (slotsNode.Children.Count != 0 || slotsNode.Args is not [long n] || n < 1 || n > Batching.SlotCount.Max)
                throw new TestPlanRefusedException(slotsNode.Line, $"slots takes one whole number from 1 to {Batching.SlotCount.Max} (`slots 4`)");
            slotCount = (int)n;
        }
        TimeSpan? target = null;
        if (batchTarget is not null)
        {
            var span = DurationOf(batchTarget).Value;
            if (span <= TimeSpan.Zero) throw new TestPlanRefusedException(batchTarget.Line, "batch-target takes a duration above zero (`batch-target \"20s\"`)");
            target = span;
        }
        var retries = 1;
        if (flakeRetries is not null)
        {
            if (flakeRetries.Children.Count != 0 || flakeRetries.Args is not [long n] || n < 0 || n > 5)
                throw new TestPlanRefusedException(flakeRetries.Line, "flake-retries takes one whole number from 0 to 5 (`flake-retries 1`)");
            retries = (int)n;
        }

        var runCommand = models.Count > 0 ? new PlanCommand([models[0].Tool == Models.ModelCheck.Tlc ? "docker" : models[0].Tool], models[0].Line)
            : tierDriver is not null
            ? new PlanCommand(tierDriver.Builtin is { } builtin ? ["testwalk", "driver", builtin, .. tierDriver.Args] : tierDriver.Args, tierDriver.Line)
            : CommandOf(run ?? throw Missing(node, $"tier '{name}'", "run"));
        if (tierDriver is null && models.Count == 0)
            foreach (var arg in runCommand.Argv) CheckPlaceholders(arg, run!.Line, declared, tierNeeds, name, inSelect: false);

        TierRunner? runner = null;
        if ((runnerNode ?? testsNode) is { } owning)
        {
            if (tierDriver is not null || models.Count > 0)
                throw new TestPlanRefusedException(owning.Line, $"{owning.Name} says how a selection reaches a tier's `run`; tier '{name}' has none, and chooses among its own tests");
            if (select is not null)
                throw new TestPlanRefusedException(owning.Line, $"tier '{name}' has both `select` and `{owning.Name}`: testwalk writes a runner's filters itself, so leave `select` out");
            if (runnerNode is null || testsNode is null)
                throw new TestPlanRefusedException(owning.Line, "runner and tests go together: `runner \"vitest\"` says whose filters to write, `tests \"web/**/*.test.ts\"` which files are the tier's");
            if (!Drivers.TierDriver.Builtins.Contains(StringOf(runnerNode)))
                throw new TestPlanRefusedException(runnerNode.Line, $"'{StringOf(runnerNode)}' is not a runner testwalk knows; they are {string.Join(", ", Drivers.TierDriver.Builtins)} (for any other, `select`)");
            runner = new TierRunner(StringOf(runnerNode), GlobsOf(testsNode));
        }

        var selectArgs = ImmutableArray<string>.Empty;
        if (select is not null)
        {
            selectArgs = StringsOf(select, atLeast: 1);
            foreach (var arg in selectArgs) CheckPlaceholders(arg, select.Line, declared, tierNeeds, name, inSelect: true);
            if (!selectArgs.Any(a => a.Contains("{select}", StringComparison.Ordinal)))
                throw new TestPlanRefusedException(select.Line, "select names no '{select}', so a selection would reach the command nowhere");
        }
        string? join = null;
        if (selectJoin is not null)
        {
            if (select is null) throw new TestPlanRefusedException(selectJoin.Line, "select-join joins the items of a select this tier does not declare");
            join = StringOf(selectJoin);
        }

        var format = tierDriver is not null || models.Count > 0 ? TestReport.Junit
            : ReportNames.TryGetValue(StringOf(reports ?? throw Missing(node, $"tier '{name}'", "reports")), out var f)
            ? f
            : throw new TestPlanRefusedException(reports.Line, $"reports '{StringOf(reports)}' is not trx, junit or none");

        long? floorRate = null;
        if (floor is not null)
        {
            if (floor.Children.Count != 0 || floor.Args is not [long rate] || rate < 1)
                throw new TestPlanRefusedException(floor.Line, "floor takes one whole number of tests per second, at least 1 (`floor 1000`)");
            if (format == TestReport.None)
                throw new TestPlanRefusedException(floor.Line, "floor is measured from reports, and this tier declares reports \"none\"");
            floorRate = rate;
        }

        if (perCall is not null && format == TestReport.None)
            throw new TestPlanRefusedException(perCall.Line, "per-call is measured against each test's duration in its reports, and this tier declares reports \"none\"");

        if (namedOnly is not null && (namedOnly.Args.Count != 0 || namedOnly.Children.Count != 0))
            throw new TestPlanRefusedException(namedOnly.Line, "named-only takes no value");

        if (queryCost is not null && (queryCost.Args.Count != 0 || queryCost.Children.Count != 0))
            throw new TestPlanRefusedException(queryCost.Line, "query-cost takes no value: its lines are the runner's");

        BundleLimit? bundleLimit = null;
        if (bundle is not null)
        {
            var pair = StringsOf(bundle, atLeast: 2, atMost: 2);
            bundleLimit = new BundleLimit(InsideRepository(pair[0], "bundle", bundle.Line), SizeOf(pair[1], bundle.Line));
        }
        var playwrightDirectory = playwright is null ? null : InsideRepository(StringOf(playwright), "playwright", playwright.Line);

        foreach (var (_, value) in tierEnv) CheckPlaceholders(value, node.Line, declared, tierNeeds, name, inSelect: false, inEnv: true, batch: tierDriver is not null || models.Count > 0);
        foreach (var build in tierBuilds)
            foreach (var arg in build.Argv) CheckPlaceholders(arg, build.Line, declared, tierNeeds, name, inSelect: false);
        static ImmutableArray<PathGlob> GlobsOf(KdlNode? globs) => globs is null ? [] :
            [.. StringsOf(globs, atLeast: 1).Select(p => PathGlob.TryParse(p, out var why) ?? throw new TestPlanRefusedException(globs.Line, $"{globs.Name}: {why}"))];
        if (fast is not null && (fast.Children.Count != 0 || fast.Args is not [bool]))
            throw new TestPlanRefusedException(fast.Line, "fast takes #true or #false (`fast #true`): whether `testwalk fast` runs the tier whole when the change reaches it");
        if (fast is { Args: [true] } && models.Count > 0)
            throw new TestPlanRefusedException(fast.Line, $"tier '{name}' runs model checks, whose static ones `testwalk fast` always runs; leave `fast` out");

        return new TestTier(name, node.Line, runCommand, selectArgs, join, format, floorRate,
            budget is null ? null : DurationOf(budget),
            tierNeeds, namedOnly is not null,
            routeP95 is null ? null : SpanOf(routeP95),
            perCall is null ? null : SpanOf(perCall),
            bundleLimit, playwrightDirectory, tolerance is null ? fileTolerance : ToleranceOf(tolerance), queryCost is not null)
        {
            Driver = tierDriver,
            FlakeRetries = retries,
            BatchTarget = target,
            BatchStall = stallAfter,
            Slots = slotCount,
            Models = models.ToImmutable(),
            Marks = new(GlobsOf(alone), GlobsOf(sideBySide)),
            Watch = GlobsOf(watch),
            Env = tierEnv.ToImmutable(),
            Builds = tierBuilds.ToImmutable(),
            Fast = fast is { Args: [true] },
            Runner = runner,
        };
    }

    // A directory a tier names on disk: relative to the repository's root and never above it.
    private static string InsideRepository(string directory, string node, int line) =>
        Path.IsPathRooted(directory) || directory.Replace('\\', '/').Split('/').Contains("..")
            ? throw new TestPlanRefusedException(line, $"{node} '{directory}' is not a directory inside the repository: give it relative to the repository's root, with no '..'")
            : directory;

    /// <summary>
    /// Refuses a placeholder in <paramref name="arg"/> that does not stand there: one that is not a
    /// placeholder, names a service the file does not declare (or, in a tier, one the tier does not
    /// need), is <c>{reports}</c> outside a tier or <c>{select}</c> outside a tier's select, or carries
    /// a secret anywhere but an <c>env</c> value (<paramref name="inEnv"/>).
    /// </summary>
    private static void CheckPlaceholders(string arg, int line, IReadOnlySet<TestService> declared, IReadOnlyCollection<TestService> available,
        string? tier, bool inSelect, bool inEnv = false, bool batch = false)
    {
        foreach (Match match in Placeholder().Matches(arg))
        {
            var name = match.Groups[1].Value;
            if (Batching.BatchPlace.Placeholders.Contains(name))
            {
                if (!batch)
                    throw new TestPlanRefusedException(line, $"'{{{name}}}' names a batch, which only a driver tier's driver arguments, a models tier's checks and those tiers' env values have");
                continue;
            }
            if (!Placeholders.TryGetValue(name, out var service))
                throw new TestPlanRefusedException(line,
                    $"'{{{name}}}' is not a placeholder; they are {string.Join(", ", Placeholders.Keys.Select(k => $"{{{k}}}"))}");
            if (!inEnv && SecretPlaceholders.TryGetValue(name, out var variable))
                throw new TestPlanRefusedException(line,
                    $"'{{{name}}}' is a secret, and a command line is readable by every process on the host while it runs; read {variable} from the environment, or pass it to serve as an env value");
            if (service is { } needed)
            {
                if (!declared.Contains(needed))
                    throw new TestPlanRefusedException(line, $"'{{{name}}}' names {NameOf(needed)}, which this file does not declare");
                if (!available.Contains(needed))
                    throw new TestPlanRefusedException(line,
                        $"'{{{name}}}' names {NameOf(needed)}, which tier '{tier}' does not need; add \"{NameOf(needed)}\" to its needs");
            }
            else if (tier is null)
                throw new TestPlanRefusedException(line, $"'{{{name}}}' stands only in a tier's run and select");
            else if (name == "select" && !inSelect)
                throw new TestPlanRefusedException(line, "'{select}' stands only in a tier's select, which is appended only when there is a selection");
        }
    }

    /// <summary>The first placeholder-shaped name in <paramref name="arg"/>, or null.</summary>
    private static string? PlaceholderIn(string arg) => Placeholder().Match(arg) is { Success: true } m ? m.Groups[1].Value : null;

    private static string MajorOf(KdlNode node)
    {
        if (node.Args is not [string major] || !MajorVersion().IsMatch(major))
            throw new TestPlanRefusedException(node.Line, $"{node.Name} takes its major version as one quoted number (`{node.Name} \"18\" {{ ... }}`)");
        if (node.Children.Count == 0) throw new TestPlanRefusedException(node.Line, $"{node.Name} has no block");
        return major;
    }

    private static PlanCommand CommandOf(KdlNode node)
    {
        if (node.Children.Count != 0) throw new TestPlanRefusedException(node.Line, $"{node.Name} takes no block");
        return new PlanCommand(ArgsOf(node, atLeast: 1), node.Line);
    }

    private static ImmutableArray<string> StringsOf(KdlNode node, int atLeast, int atMost = int.MaxValue)
    {
        if (node.Children.Count != 0) throw new TestPlanRefusedException(node.Line, $"{node.Name} takes no block");
        return ArgsOf(node, atLeast, atMost);
    }

    private static ImmutableArray<string> ArgsOf(KdlNode node, int atLeast, int atMost = int.MaxValue)
    {
        if (node.Args.Any(a => a is not string { Length: > 0 }))
            throw new TestPlanRefusedException(node.Line, $"{node.Name} takes quoted non-empty strings only");
        if (node.Args.Count < atLeast)
            throw new TestPlanRefusedException(node.Line, atLeast == 1 ? $"{node.Name} needs a value" : $"{node.Name} needs {atLeast} values");
        if (node.Args.Count > atMost)
            throw new TestPlanRefusedException(node.Line, $"{node.Name} takes {(atMost == 1 ? "one value" : $"{atMost} values")}, not {node.Args.Count}");
        return [.. node.Args.Cast<string>()];
    }

    private static string StringOf(KdlNode node) => StringsOf(node, atLeast: 1, atMost: 1)[0];

    private static Duration DurationOf(KdlNode node)
    {
        var text = StringOf(node);
        return Duration.TryParse(text, out var duration)
            ? duration
            : throw new TestPlanRefusedException(node.Line, $"{node.Name} '{text}' is not a duration such as \"30s\", \"5m\" or \"1h30m\"");
    }

    // How many times its scaled line a time may reach before it is a finding rather than a warning.
    private static long ToleranceOf(KdlNode node) =>
        node.Children.Count == 0 && node.Args is [long times] && times >= 1
            ? times
            : throw new TestPlanRefusedException(node.Line, "tolerance takes one whole number of times its line, at least 1 (`tolerance 10`)");

    // A route's p95 and a test's time per call are milliseconds as often as seconds.
    private static TimeSpan SpanOf(KdlNode node)
    {
        var text = StringOf(node);
        if (Milliseconds().Match(text) is { Success: true } ms && long.Parse(ms.Groups[1].Value, CultureInfo.InvariantCulture) is > 0 and var n)
            return TimeSpan.FromTicks(n * TimeSpan.TicksPerMillisecond);
        return Duration.TryParse(text, out var duration)
            ? duration.Value
            : throw new TestPlanRefusedException(node.Line, $"{node.Name} '{text}' is not a duration such as \"50ms\", \"2s\" or \"1m\"");
    }

    private static long SizeOf(string text, int line)
    {
        if (Size().Match(text) is not { Success: true } m || long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) is not (> 0 and var n))
            throw new TestPlanRefusedException(line, $"'{text}' is not a size such as \"200kB\", \"2MB\" or \"5000B\"");
        return n * m.Groups[2].Value switch
        {
            "B" => 1,
            "kB" => 1000,
            _ => 1000 * 1000,
        };
    }

    private static TestPlanRefusedException Unknown(KdlNode node, string where, IEnumerable<string> known) =>
        new(node.Line, $"'{node.Name}' is not a node {where} takes; it takes {string.Join(", ", known)}");

    private static TestPlanRefusedException Missing(KdlNode node, string what, string child) =>
        new(node.Line, $"{what} has no `{child}`, which it requires");

    /// <summary>Refuses a second node of a name that means one thing, naming the first's line.</summary>
    private sealed class Once
    {
        private readonly Dictionary<string, int> _lines = new(StringComparer.Ordinal);

        public void Take(KdlNode node)
        {
            if (!_lines.TryAdd(node.Name, node.Line))
                throw new TestPlanRefusedException(node.Line, $"{node.Name} is given twice (first on line {_lines[node.Name]})");
        }
    }

    /// <summary>A placeholder's shape, <c>{name}</c> or <c>{service.name}</c>: what the reader checks and the runner replaces.</summary>
    [GeneratedRegex(@"\{([a-z][a-z_]*(?:\.[a-z_]+)?)\}")]
    internal static partial Regex Placeholder();

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]*$")]
    private static partial Regex TierName();

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex AppRoleName();

    [GeneratedRegex("^[0-9]{1,3}$")]
    private static partial Regex MajorVersion();

    [GeneratedRegex("^[A-Z_][A-Z0-9_]*$")]
    private static partial Regex EnvironmentName();

    [GeneratedRegex("^([0-9]{1,9})ms$")]
    private static partial Regex Milliseconds();

    [GeneratedRegex("^([0-9]{1,12})(B|kB|MB)$")]
    private static partial Regex Size();
}
