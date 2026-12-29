using System.Globalization;
using System.Text.RegularExpressions;
using Npgsql;
using Testwalk.Reports;
using Testwalk.Engine;
using Xunit.Abstractions;

namespace Testwalk.Tests;

/// <summary>
/// A repository whose plan declares postgres, on the host's shared Postgres. The migrations are a
/// psql script that also counts its runs in the repository, so a test sees whether a run built the
/// template or cloned one. Its root commit names <c>project</c>, so the templates a class leaves on
/// the shared Postgres are its project's newest three and no more.
/// </summary>
public static partial class PostgresGround
{
    public const string Plan = """
        postgres "18" {
          migrate "sh" "migrate.sh" "{pg.database}"
          schema "migrations/**"
          app-role "it_app"
        }
        tier "db" {
          needs "postgres"
          run "sh" "tests.sh" "{reports}" "{pg.database}" "{pg.owner_user}"
          reports "junit"
        }
        """;

    // Counts its runs, then migrates as the owner the run gave it, reading the URL (and so the
    // password) from its environment, since the plan refuses it in an argv.
    private const string Migrate = """
        echo ran >> migrations-ran.txt
        for file in migrations/*.sql; do
          psql -q -X -v ON_ERROR_STOP=1 -d "$TESTWALK_TEST_PG_OWNER_URL" -f "$file" || exit 1
        done
        """;

    /// <summary>A committed ground of <paramref name="project"/> whose schema carries <paramref name="mark"/>: a new mark is a new template.</summary>
    public static async Task<RunnerGround> Create(string project, string mark)
    {
        var ground = RunnerGround.Create(Plan);
        await SharedTestServices.Serve(ground);
        ground.Write("migrate.sh", Migrate);
        ground.Write("migrations/001.sql", Schema(mark));
        ground.Cases("db", "a passed 0.01");
        ground.CommitAll(project);
        return ground;
    }

    public static string Schema(string mark) => $"""
        -- {mark}
        create table granted (id int);
        create table secret (id int);
        insert into secret values (1);
        grant select on granted to it_app;
        """;

    public static string NewMark() => Guid.NewGuid().ToString("N");

    public static int Migrations(RunnerGround ground) =>
        ground.Exists("migrations-ran.txt") ? ground.Read("migrations-ran.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length : 0;

    public static string Template(RunnerOutput run) => TemplateLine().Match(run.Stderr) is { Success: true } m ? m.Groups[1].Value
        : throw new InvalidOperationException($"the run's setup line names no template:\n{run}");

    public static string RunId(RunnerOutput run) => RunLine().Match(run.Stderr) is { Success: true } m ? m.Groups[1].Value
        : throw new InvalidOperationException($"the run printed no run line:\n{run}");

    public static string SetupLine(RunnerOutput run) => run.Stderr.Split('\n').Single(l => l.StartsWith("services", StringComparison.Ordinal));

    public static string Project(RunnerGround ground) => ground.Git("rev-list", "--max-parents=0", "HEAD").Trim()[..12];

    public static async Task<object?> Scalar(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        return await command.ExecuteScalarAsync();
    }

    public static async Task Execute(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The SQLSTATE Postgres refused <paramref name="sql"/> with; fails when it was allowed.</summary>
    public static async Task<string> Refused(NpgsqlDataSource source, string sql)
    {
        try
        {
            await Execute(source, sql);
        }
        catch (PostgresException e)
        {
            return e.SqlState;
        }
        Assert.Fail($"'{sql}' was allowed");
        return "";
    }

    [GeneratedRegex(@"from (wtt_tpl_[0-9a-f]+_[0-9a-f]+)")]
    private static partial Regex TemplateLine();

    [GeneratedRegex(@"(?m)^run ([0-9a-z]+) ")]
    private static partial Regex RunLine();
}

/// <summary>
/// Two runs of one repository's worktrees, started together on a schema no run has built, each
/// holding its tier: the class's facts are read off them while they hold their databases. A
/// clone is the run's own work, about 30 ms of Postgres's copy and drop; the facts beside it are a
/// login and a query each. Both are released, and their exits judged, when the class ends.
/// </summary>
public sealed class HeldPostgresRuns : IAsyncLifetime
{
    public RunnerGround A { get; private set; } = null!;
    public RunnerGround B { get; private set; } = null!;
    public HeldTier HeldA { get; private set; } = null!;
    public HeldTier HeldB { get; private set; } = null!;
    public HostService Postgres { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Postgres = await SharedTestServices.Postgres();
        var mark = PostgresGround.NewMark();
        A = await PostgresGround.Create(nameof(HeldPostgresRuns), mark);
        B = await PostgresGround.Create(nameof(HeldPostgresRuns), mark);
        // One repository's worktrees share its root commit, so its runs share its templates.
        B.Git("fetch", "-q", A.Repo, "main");
        B.Git("reset", "-q", "--hard", "FETCH_HEAD");
        B.Write("ledger-dir.txt", B.Ledgers);
        A.HoldTier("db");
        B.HoldTier("db");
        var runA = HostServicesFixture.Run(A);
        var runB = HostServicesFixture.Run(B);
        HeldA = await A.UntilHeld("db", runA);
        HeldB = await B.UntilHeld("db", runB);
    }

    public NpgsqlDataSource Login(Dictionary<string, string> env, string role, string? database = null) =>
        PostgresAdmin.DataSource(Postgres, database ?? env["TESTWALK_TEST_PG_DATABASE"],
            env[$"TESTWALK_TEST_PG_{role}_USER"], env[$"TESTWALK_TEST_PG_{role}_PASSWORD"]);

    public async Task DisposeAsync()
    {
        try
        {
            var (doneA, doneB) = (await HeldA.Release(), await HeldB.Release());
            if (doneA.Exit != 0 || doneB.Exit != 0)
                throw new InvalidOperationException($"a held Postgres run failed once released:\n{doneA}\n{doneB}");
            if (PostgresGround.Template(doneA) != PostgresGround.Template(doneB))
                throw new InvalidOperationException($"the two worktrees' runs cloned different templates:\n{doneA}\n{doneB}");
        }
        finally
        {
            A.Dispose();
            B.Dispose();
        }
    }
}

/// <summary>
/// What a run's own database is while the run holds it, read off two concurrent held runs
/// (<see cref="HeldPostgresRuns"/>) on the host's shared Postgres: the env contract names it, the
/// app role holds only its grants, the owner acts as the group, and neither run reaches the other.
/// </summary>
[Trait("Tier", "Integration")]
[Trait("Service", "postgres")]
public sealed class RunPostgresTests(HeldPostgresRuns runs) : IClassFixture<HeldPostgresRuns>
{
    private Dictionary<string, string> Env => runs.HeldA.Env;

    [Fact]
    public void Two_runs_started_together_on_a_new_schema_migrate_it_once()
    {
        Assert.Equal(1, PostgresGround.Migrations(runs.A) + PostgresGround.Migrations(runs.B));
    }

    [Fact]
    public void The_env_contract_and_the_placeholders_name_the_run_s_database_and_roles()
    {
        var run = Env["TESTWALK_TEST_RUN"];
        Assert.Equal($"wtt_{run}", Env["TESTWALK_TEST_PG_DATABASE"]);
        Assert.Equal($"wtt_{run}_owner", Env["TESTWALK_TEST_PG_OWNER_USER"]);
        Assert.Equal($"wtt_{run}_app", Env["TESTWALK_TEST_PG_APP_USER"]);
        Assert.Equal([Env["TESTWALK_TEST_PG_DATABASE"], Env["TESTWALK_TEST_PG_OWNER_USER"]], runs.A.Argv("db"));
    }

    // Npgsql reads no postgres:// URI, so the URL is taken apart as a URI reader would.
    [Theory]
    [InlineData("APP")]
    [InlineData("OWNER")]
    public async Task The_urls_in_the_env_contract_log_in_as_the_run_s_roles_on_its_database(string role)
    {
        var url = new Uri(Env[$"TESTWALK_TEST_PG_{role}_URL"]);
        var credentials = url.UserInfo.Split(':');
        await using var source = PostgresAdmin.DataSource(runs.Postgres with { Port = url.Port }, Uri.UnescapeDataString(url.AbsolutePath[1..]),
            Uri.UnescapeDataString(credentials[0]), Uri.UnescapeDataString(credentials[1]));

        Assert.Equal("postgres", url.Scheme);
        Assert.Equal(HostService.Host, url.Host);
        Assert.Equal(Env[$"TESTWALK_TEST_PG_{role}_USER"], await PostgresGround.Scalar(source, "select session_user"));
        Assert.Equal(Env["TESTWALK_TEST_PG_DATABASE"], await PostgresGround.Scalar(source, "select current_database()"));
    }

    [Fact]
    public async Task The_app_role_reads_what_it_was_granted_and_nothing_else()
    {
        await using var app = runs.Login(Env, "APP");

        Assert.Equal(0L, await PostgresGround.Scalar(app, "select count(*) from granted"));
        Assert.Equal("42501", await PostgresGround.Refused(app, "select * from secret"));
        Assert.Equal("42501", await PostgresGround.Refused(app, "create table mine (id int)"));
        Assert.Equal("42501", await PostgresGround.Refused(app, $"set role {RunPostgres.OwnerGroup}"));
    }

    [Fact]
    public async Task The_owner_role_reads_everything_and_creates_as_the_group()
    {
        await using var owner = runs.Login(Env, "OWNER");

        Assert.Equal(1L, await PostgresGround.Scalar(owner, "select count(*) from secret"));
        await PostgresGround.Execute(owner, "create table owned_by_group (id int)");
        Assert.Equal(RunPostgres.OwnerGroup, await PostgresGround.Scalar(owner, "select tableowner from pg_tables where tablename = 'owned_by_group'"));
    }

    [Theory]
    [InlineData("APP")]
    [InlineData("OWNER")]
    public async Task Neither_of_a_run_s_roles_reaches_the_other_run_s_database(string role)
    {
        await using var across = runs.Login(Env, role, database: runs.HeldB.Env["TESTWALK_TEST_PG_DATABASE"]);

        Assert.Equal("42501", await PostgresGround.Refused(across, "select 1"));
    }
}

/// <summary>
/// A run's template and teardown over whole runs on the host's shared Postgres: each test ends
/// with its runs ended. Building a template is the migrations' own work (a psql process and its
/// login, then a rename), which is why these are fewer and slower than the held facts.
/// </summary>
[Trait("Tier", "Integration")]
[Trait("Service", "postgres")]
public sealed class RunPostgresLifecycleTests(ITestOutputHelper output)
{
    private const string Project = nameof(RunPostgresLifecycleTests);

    [Fact]
    public async Task The_first_run_builds_the_template_the_next_clones_it_and_an_uncommitted_change_builds_another()
    {
        using var ground = await PostgresGround.Create(Project, PostgresGround.NewMark());

        var first = await HostServicesFixture.Run(ground);
        var second = await HostServicesFixture.Run(ground);
        ground.Write("migrations/002.sql", "create table added (id int);\n");
        var changed = await HostServicesFixture.Run(ground);

        Assert.True(first.Exit == 0, first.ToString());
        Assert.True(second.Exit == 0, second.ToString());
        Assert.True(changed.Exit == 0, changed.ToString());
        Assert.Contains("built now", first.Stderr);
        Assert.DoesNotContain("built now", second.Stderr);
        Assert.Equal(PostgresGround.Template(first), PostgresGround.Template(second));
        Assert.Contains("built now", changed.Stderr);
        Assert.NotEqual(PostgresGround.Template(second), PostgresGround.Template(changed));
        Assert.Equal(2, PostgresGround.Migrations(ground));
        output.WriteLine($"setup, template built: {PostgresGround.SetupLine(first)}");
        output.WriteLine($"setup, template cloned: {PostgresGround.SetupLine(second)}");
    }

    // A fixed schema in a project of its own: after the first run on a host the template is there,
    // and the run clones it. In the class's project the other tests' new templates would push it
    // out of the newest three, and every run here would build it again.
    [Fact]
    public async Task Teardown_drops_the_run_s_database_and_roles()
    {
        using var ground = await PostgresGround.Create($"{Project}.teardown", "teardown");

        var run = await HostServicesFixture.Run(ground);

        Assert.True(run.Exit == 0, run.ToString());
        var id = PostgresGround.RunId(run);
        var admin = PostgresAdmin.Admin(await SharedTestServices.Postgres());
        Assert.Equal(0L, await PostgresGround.Scalar(admin, $"select count(*) from pg_database where datname like 'wtt\\_%{id}%'"));
        Assert.Equal(0L, await PostgresGround.Scalar(admin, $"select count(*) from pg_roles where rolname like 'wtt\\_{id}%'"));
        Assert.Empty(Directory.GetFiles(ground.Ledgers));
    }

    // A project of its own, which no run ever builds a template for.
    [Fact]
    public async Task Migrations_that_fail_make_no_template_and_no_tier_runs()
    {
        using var ground = await PostgresGround.Create($"{Project}.fails", "fails");
        ground.Write("migrations/002.sql", "this is not sql;\n");
        ground.CommitAll($"{Project}.fails");

        var run = await HostServicesFixture.Run(ground);

        Assert.True(run.Exit == CheckExitCodes.Fail, run.ToString());
        Assert.Contains(run.Messages(), m => m.Contains("the migrations (line 2) exited", StringComparison.Ordinal));
        Assert.False(ground.Exists("env-db.txt"), "a tier ran on a database whose migrations failed");
        var id = PostgresGround.RunId(run);
        var admin = PostgresAdmin.Admin(await SharedTestServices.Postgres());
        Assert.Equal(0L, await PostgresGround.Scalar(admin,
            $"select count(*) from pg_database where datname like 'wtt\\_tpl\\_{PostgresGround.Project(ground)}%' or datname = 'wtt_tmp_{id}'"));
        Assert.Equal(0L, await PostgresGround.Scalar(admin, $"select count(*) from pg_roles where rolname = 'wtt_{id}_migrate'"));
    }

    // The older templates are arranged directly, as databases of the template's name: what the
    // rule reads is the name and the order Postgres made them in, and a build of each would be
    // a run's migrations three more times over.
    [Fact]
    public async Task A_project_keeps_its_newest_three_templates()
    {
        using var ground = await PostgresGround.Create($"{Project}.kept", PostgresGround.NewMark());
        var project = PostgresGround.Project(ground);
        var admin = PostgresAdmin.Admin(await SharedTestServices.Postgres());
        var older = Enumerable.Range(0, RunPostgres.TemplatesKept).Select(_ => $"wtt_tpl_{project}_{Guid.NewGuid():N}"[..(21 + 16)]).ToList();
        foreach (var name in older) await ArrangeTemplate(admin, name);

        var run = await HostServicesFixture.Run(ground);

        Assert.True(run.Exit == 0, run.ToString());
        var kept = new List<string>();
        await using (var list = admin.CreateCommand($"select datname from pg_database where datname like 'wtt\\_tpl\\_{project}%' order by oid"))
        await using (var rows = await list.ExecuteReaderAsync())
        {
            while (await rows.ReadAsync()) kept.Add(rows.GetString(0));
        }
        Assert.Equal([.. older[1..], PostgresGround.Template(run)], kept);
    }

    // Postgres orders templates by when their build began, so three made while this run's migrations are still running are all newer than its own.
    [Fact]
    public async Task A_run_keeps_the_template_it_built_when_three_newer_ones_were_made_meanwhile()
    {
        using var ground = await PostgresGround.Create($"{Project}.overtaken", PostgresGround.NewMark());
        ground.Write("migrate.sh", "touch migrating.txt\nwhile [ ! -e go.txt ]; do sleep 0.01; done\n" + ground.Read("migrate.sh"));
        var project = PostgresGround.Project(ground);
        var admin = PostgresAdmin.Admin(await SharedTestServices.Postgres());
        var newer = Enumerable.Range(0, RunPostgres.TemplatesKept).Select(_ => ProjectTemplate(project)).ToList();
        var running = HostServicesFixture.Run(ground);
        try
        {
            while (!running.IsCompleted && !ground.Exists("migrating.txt")) await Task.Delay(10);
            foreach (var name in newer) await ArrangeTemplate(admin, name);
        }
        finally
        {
            ground.Write("go.txt", "");
            await running;
        }

        var run = await running;

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Equal(string.Join(' ', [PostgresGround.Template(run), .. newer[1..]]), await PostgresGround.Scalar(admin,
            $"select string_agg(datname, ' ' order by oid) from pg_database where datname like 'wtt\\_tpl\\_{project}%'"));
    }

    // A session left on the oldest template makes Postgres refuse its drop, after the 5 s it waits for the session to go.
    [Fact]
    public async Task An_old_template_that_cannot_be_dropped_is_said_and_does_not_fail_the_run_that_built_a_new_one()
    {
        using var ground = await PostgresGround.Create($"{Project}.inuse", PostgresGround.NewMark());
        var project = PostgresGround.Project(ground);
        var service = await SharedTestServices.Postgres();
        var admin = PostgresAdmin.Admin(service);
        var older = Enumerable.Range(0, RunPostgres.TemplatesKept).Select(_ => ProjectTemplate(project)).ToList();
        try
        {
            await PostgresGround.Execute(admin, $"CREATE DATABASE {older[0]} STRATEGY FILE_COPY");
            await using var source = PostgresAdmin.DataSource(service, older[0]);
            await using var user = await source.OpenConnectionAsync();
            await PostgresGround.Execute(admin, $"ALTER DATABASE {older[0]} WITH ALLOW_CONNECTIONS false IS_TEMPLATE true");
            foreach (var name in older[1..]) await ArrangeTemplate(admin, name);

            var run = await HostServicesFixture.Run(ground);

            Assert.True(run.Exit == 0, run.ToString());
            Assert.Contains($"{older[0]} not dropped (55006", run.Stderr);
        }
        finally
        {
            await DropArranged(admin, older[0]);
        }
    }

    // Templates of projects no run of this class belongs to, arranged directly: a run of any project
    // prunes every project's templates down to the host's most recently used, which no per-project
    // rule did. The kept ones are stamped as used in 2100, so they outrank every real template on the
    // shared service and fill the host's count; the stale one is stamped 1970.
    [Fact]
    public async Task A_run_keeps_the_host_s_most_recently_used_templates_and_drops_the_rest_unless_locked()
    {
        using var ground = await PostgresGround.Create($"{Project}.prune", PostgresGround.NewMark());
        var admin = PostgresAdmin.Admin(await SharedTestServices.Postgres());
        var recent = Enumerable.Range(0, RunPostgres.TemplatesKeptOnHost).Select(_ => ForeignTemplate()).ToArray();
        var (stale, locked) = (ForeignTemplate(), ForeignTemplate());
        try
        {
            foreach (var name in recent) await ArrangeTemplate(admin, name, Year2100);
            await ArrangeTemplate(admin, stale, 1);
            await ArrangeTemplate(admin, locked, 1);
            // The template's lock is what a run cloning, building or dropping it holds.
            await using var holder = await admin.OpenConnectionAsync();
            await using (var take = new NpgsqlCommand($"select pg_advisory_lock(x'{locked[^16..]}'::bigint)", holder))
                await take.ExecuteNonQueryAsync();

            var run = await HostServicesFixture.Run(ground);

            Assert.True(run.Exit == 0, run.ToString());
            Assert.False(await Exists(admin, stale), $"{stale} is the host's least recently used template and survived a run:\n{run}");
            Assert.True(await Exists(admin, locked), $"{locked}'s lock was held and a run dropped it:\n{run}");
            var dropped = new List<string>();
            foreach (var name in recent)
                if (!await Exists(admin, name)) dropped.Add(name);
            Assert.True(dropped.Count == 0, $"a run dropped {string.Join(", ", dropped)}, among the host's {RunPostgres.TemplatesKeptOnHost} most recently used:\n{run}");
        }
        finally
        {
            foreach (var name in recent) await DropArranged(admin, name);
            await DropArranged(admin, stale);
            await DropArranged(admin, locked);
        }
    }

    // A rename that was never followed by IS_TEMPLATE true (the build was killed), or IS_TEMPLATE
    // false never followed by the drop: either way a database under a template's name that is not one.
    [Fact]
    public async Task A_run_drops_a_template_name_that_is_not_a_template()
    {
        using var ground = await PostgresGround.Create($"{Project}.halfbuilt", PostgresGround.NewMark());
        var admin = PostgresAdmin.Admin(await SharedTestServices.Postgres());
        var half = ForeignTemplate();
        try
        {
            await PostgresGround.Execute(admin, $"CREATE DATABASE {half} STRATEGY FILE_COPY");

            var run = await HostServicesFixture.Run(ground);

            Assert.True(run.Exit == 0, run.ToString());
            Assert.False(await Exists(admin, half), $"{half} is not a template and survived a run:\n{run}");
        }
        finally
        {
            await DropArranged(admin, half);
        }
    }

    // The first run is held in the middle of its drop by a comment not yet committed, whose lock on the database DROP waits for.
    [Fact]
    public async Task A_run_beside_one_that_is_dropping_a_template_ends_with_it_gone()
    {
        var mark = PostgresGround.NewMark();
        using var first = await PostgresGround.Create($"{Project}.beside", mark);
        using var second = await PostgresGround.Create($"{Project}.beside", mark);
        var admin = PostgresAdmin.Admin(await SharedTestServices.Postgres());
        var stale = ForeignTemplate();
        try
        {
            await PostgresGround.Execute(admin, $"CREATE DATABASE {stale} STRATEGY FILE_COPY");
            await using var holder = await admin.OpenConnectionAsync();
            await using var held = await HoldDatabase(holder, stale);
            var dropping = HostServicesFixture.Run(first);
            await Until(admin, DropWaits(stale), dropping);

            var beside = HostServicesFixture.Run(second);
            await Until(admin, "select exists(select from pg_locks where locktype = 'advisory' and not granted)", beside);
            var goneAtItsEnd = beside.ContinueWith(_ => Exists(admin, stale), TaskScheduler.Default).Unwrap();
            if (beside.IsCompleted) await goneAtItsEnd;
            await held.CommitAsync();
            var (a, b) = (await dropping, await beside);

            Assert.True(a.Exit == 0, a.ToString());
            Assert.True(b.Exit == 0, b.ToString());
            Assert.False(await goneAtItsEnd, $"{stale} was being dropped by one run and survived the run beside it:\n{b}");
        }
        finally
        {
            await DropArranged(admin, stale);
        }
    }

    // Three to drop, in the order the prune takes them: held at the first, the run finds the second gone and still drops the third.
    [Fact]
    public async Task A_template_that_is_gone_when_its_turn_comes_does_not_stop_the_prune()
    {
        using var ground = await PostgresGround.Create($"{Project}.gone", PostgresGround.NewMark());
        var admin = PostgresAdmin.Admin(await SharedTestServices.Postgres());
        string[] doomed = [.. Enumerable.Range(0, 3).Select(_ => ForeignTemplate()).Order(StringComparer.Ordinal)];
        try
        {
            foreach (var name in doomed) await PostgresGround.Execute(admin, $"CREATE DATABASE {name} STRATEGY FILE_COPY");
            await using var holder = await admin.OpenConnectionAsync();
            await using var held = await HoldDatabase(holder, doomed[0]);
            var running = HostServicesFixture.Run(ground);
            await Until(admin, DropWaits(doomed[0]), running);
            await PostgresGround.Execute(admin, $"DROP DATABASE IF EXISTS {doomed[1]}");
            await held.CommitAsync();

            var run = await running;

            Assert.True(run.Exit == 0, run.ToString());
            Assert.False(await Exists(admin, doomed[2]), $"{doomed[2]} is not a template and survived a run:\n{run}");
            Assert.DoesNotContain("template prune", run.Stderr);
        }
        finally
        {
            foreach (var name in doomed) await DropArranged(admin, name);
        }
    }

    // Judged on the service's own clock, the one a run's stamp is written by.
    [Fact]
    public async Task A_run_stamps_the_template_it_clones_as_used()
    {
        using var ground = await PostgresGround.Create($"{Project}.stamp", PostgresGround.NewMark());
        var admin = PostgresAdmin.Admin(await SharedTestServices.Postgres());
        var before = await ServiceNow(admin);

        var run = await HostServicesFixture.Run(ground);

        Assert.True(run.Exit == 0, run.ToString());
        var stamp = await PostgresGround.Scalar(admin,
            $"select shobj_description(oid, 'pg_database') from pg_database where datname = '{PostgresGround.Template(run)}'") as string;
        Assert.NotNull(stamp);
        Assert.StartsWith(RunPostgres.UseStampPrefix, stamp);
        Assert.InRange(long.Parse(stamp[RunPostgres.UseStampPrefix.Length..], CultureInfo.InvariantCulture), before - 1, await ServiceNow(admin) + 1);
    }

    private const long Year2100 = 4_102_444_800;

    private static async Task<long> ServiceNow(NpgsqlDataSource admin) =>
        Convert.ToInt64(await PostgresGround.Scalar(admin, "select extract(epoch from now())::bigint"), CultureInfo.InvariantCulture);

    /// <summary>A template name of a project no ground has: <c>wtt_tpl_</c>, 12 and 16 hex digits.</summary>
    private static string ForeignTemplate()
    {
        var hex = Guid.NewGuid().ToString("N");
        return $"wtt_tpl_{hex[..12]}_{hex[12..28]}";
    }

    /// <summary>A new template name of <paramref name="project"/>.</summary>
    private static string ProjectTemplate(string project) => $"wtt_tpl_{project}_{Guid.NewGuid().ToString("N")[..16]}";

    /// <summary>A template as a build leaves one, stamped as last used at <paramref name="usedUnix"/> when given.</summary>
    private static async Task ArrangeTemplate(NpgsqlDataSource admin, string name, long? usedUnix = null)
    {
        await PostgresGround.Execute(admin, $"CREATE DATABASE {name} STRATEGY FILE_COPY");
        await PostgresGround.Execute(admin, $"ALTER DATABASE {name} WITH ALLOW_CONNECTIONS false IS_TEMPLATE true");
        if (usedUnix is { } at)
            await PostgresGround.Execute(admin, $"COMMENT ON DATABASE {name} IS '{RunPostgres.UseStampPrefix}{at.ToString(CultureInfo.InvariantCulture)}'");
    }

    private static async Task<bool> Exists(NpgsqlDataSource admin, string name) =>
        await PostgresGround.Scalar(admin, $"select count(*) from pg_database where datname = '{name}'") is 1L;

    /// <summary>A transaction holding a lock on the database <paramref name="name"/>, which a drop of it waits for.</summary>
    private static async Task<NpgsqlTransaction> HoldDatabase(NpgsqlConnection holder, string name)
    {
        var held = await holder.BeginTransactionAsync();
        await using var comment = new NpgsqlCommand($"COMMENT ON DATABASE {name} IS 'held'", holder, held);
        await comment.ExecuteNonQueryAsync();
        return held;
    }

    private static string DropWaits(string name) =>
        $"select exists(select from pg_stat_activity where wait_event_type = 'Lock' and query like 'DROP DATABASE%{name}%')";

    /// <summary>Returns once <paramref name="condition"/> holds on the service or <paramref name="run"/> has ended.</summary>
    private static async Task Until(NpgsqlDataSource admin, string condition, Task run)
    {
        while (!run.IsCompleted && await PostgresGround.Scalar(admin, condition) is not true) await Task.Delay(10);
    }

    private static async Task DropArranged(NpgsqlDataSource admin, string name)
    {
        if (!await Exists(admin, name)) return;
        await PostgresGround.Execute(admin, $"ALTER DATABASE {name} WITH IS_TEMPLATE false");
        await PostgresGround.Execute(admin, $"DROP DATABASE IF EXISTS {name} WITH (FORCE)");
    }
}
