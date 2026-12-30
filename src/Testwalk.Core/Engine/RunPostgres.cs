using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Testwalk.Reports;
using Testwalk.Git;

namespace Testwalk.Engine;

/// <summary>
/// What the template a run cloned from is: its name, whether this run built it (ran the migrations)
/// or found it, and the wall clock of the build, which is the schema's, not the run's setup.
/// </summary>
/// <param name="Housekeeping">What the run's template prune, its drop of the project's old templates or its use stamp could not do, said in its step; null when all did their work.</param>
public sealed record PostgresTemplate(string Name, bool Built, TimeSpan BuildWall, string? Housekeeping = null);

/// <summary>The migrations exited non-zero: the template is not made and no tier runs.</summary>
public sealed class MigrationFailedException(string message) : Exception(message);

/// <summary>
/// A run's own Postgres database on the host service, cloned from the project's template for its
/// schema (DESIGN "Host test services"). The template is <c>wtt_tpl_&lt;project&gt;_&lt;hash&gt;</c>:
/// the project is the repository's root commit, so every worktree and clone of it shares one, and
/// the hash covers the blob ids of the files <c>schema</c> names as the working tree holds them (an
/// uncommitted migration counts), the <c>migrate</c> argv and the app role. An advisory lock on
/// the hash orders the runs: shared while one clones, exclusive while one builds, so a run never
/// clones a template another is still migrating, and a build into a temporary name renamed on the
/// migrations' exit 0 means a half-migrated template never exists under a template's name.
/// <para>Every database and role is in the run's ledger before it exists; its teardown drops them.</para>
/// </summary>
public sealed class RunPostgres(HostService service, PostgresPlan plan, string run, string repo, RunLedger ledger, TimeProvider time)
{
    /// <summary>The cluster-wide NOLOGIN group that owns every object the migrations make.</summary>
    public const string OwnerGroup = "wtt_owner";

    /// <summary>How many of a project's templates are kept: the newest, by when they were built.</summary>
    public const int TemplatesKept = 3;

    /// <summary>
    /// How many templates the host keeps across every project: the most recently used (a run stamps
    /// the template it clones, <see cref="UseStampPrefix"/>, the database's comment; one never stamped
    /// counts as used when it was built). <see cref="TemplatesKept"/> bounds a project only when that
    /// project builds again, so a project nobody runs any more kept its last three forever: one host's
    /// shared Postgres 18 held 23 templates of 11 projects, most untouched for weeks, and
    /// autovacuum visits every database. A count, not an age: durations are policy, and the cost of a
    /// template dropped too soon is one build of its migrations.
    /// </summary>
    public const int TemplatesKeptOnHost = 12;

    /// <summary>The comment a cloned template carries: <c>wtt-last-used=&lt;unix seconds&gt;</c>.</summary>
    public const string UseStampPrefix = "wtt-last-used=";

    /// <summary>The advisory lock a run holds while it prunes the host's templates: <c>wtt_drop</c> in ASCII.</summary>
    private const long DropLock = 0x7774745f64726f70;

    public string Database => PostgresAdmin.Identifier($"wtt_{run}");
    public string OwnerRole => PostgresAdmin.Identifier($"wtt_{run}_owner");
    public string AppRole => PostgresAdmin.Identifier($"wtt_{run}_app");
    private string MigrationRole => PostgresAdmin.Identifier($"wtt_{run}_migrate");
    private string BuildDatabase => PostgresAdmin.Identifier($"wtt_tmp_{run}");

    /// <summary>
    /// Makes the run's database and its two login roles, building the template first when no run
    /// has for this schema; <paramref name="migrate"/> runs the migrations with the placeholders and
    /// variables it is given, and returns their exit and output. The passwords are generated here.
    /// Everything runs on one pooled admin connection, the session that holds the template's lock,
    /// with the statements that can share a round trip sharing one: a login and a round trip are
    /// what a clone costs besides Postgres's own copy of the files.
    /// </summary>
    public async Task<(PostgresTemplate Template, PostgresLogin Owner, PostgresLogin App)> ProvisionAsync(
        Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>, Task<ProcessOutput>> migrate,
        Action<string, string> hold, CancellationToken ct)
    {
        var key = await SchemaKeyAsync(ct);
        var template = PostgresAdmin.Identifier($"wtt_tpl_{key.Project}_{key.Hash}");
        await using var session = await PostgresAdmin.Admin(service).OpenConnectionAsync(ct);
        try
        {
            var housekeeping = await PruneTemplatesAsync(session, template, ct);
            string? undropped = null;
            var built = false;
            var buildWall = TimeSpan.Zero;
            if (!await EnsureGroupsAndLockAsync(session, key.Lock, template, ct))
            {
                await LockAsync(session, "pg_advisory_unlock_shared", key.Lock, ct);
                await LockAsync(session, "pg_advisory_lock", key.Lock, ct);
                if (!await PostgresAdmin.DatabaseExistsAsync(session, template, ct))
                {
                    var started = time.GetTimestamp();
                    await BuildTemplateAsync(session, template, migrate, hold, ct);
                    buildWall = time.GetElapsedTime(started);
                    built = true;
                    undropped = await DropOldTemplatesAsync(session, key.Project, template, ct);
                }
                // Down to shared without a moment unlocked, so no build can start between.
                await LockAsync(session, "pg_advisory_lock_shared", key.Lock, ct);
                await LockAsync(session, "pg_advisory_unlock", key.Lock, ct);
            }

            var owner = new PostgresLogin(OwnerRole, PostgresAdmin.NewPassword());
            var app = new PostgresLogin(AppRole, PostgresAdmin.NewPassword());
            hold("pg.owner_password", owner.Password);
            hold("pg.app_password", app.Password);
            // Recorded first, so the teardown, in reverse, drops the database before the roles it names.
            ledger.Add(new LedgerRole(OwnerRole, service.Port));
            ledger.Add(new LedgerRole(AppRole, service.Port));
            ledger.Add(new LedgerDatabase(Database, service.Port));
            var appRole = PostgresAdmin.Identifier(plan.AppRole);
            await PostgresAdmin.ExecuteAsync(session,
                $"""
                CREATE ROLE {OwnerRole} LOGIN PASSWORD {PostgresAdmin.VerifierLiteral(owner.Password)} IN ROLE {OwnerGroup};
                ALTER ROLE {OwnerRole} SET role = {OwnerGroup};
                CREATE ROLE {AppRole} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE PASSWORD {PostgresAdmin.VerifierLiteral(app.Password)} IN ROLE {appRole};
                """, ct);
            // The run's owner role owns the database, not the group: an owner may connect, so a database
            // the group owned would admit every other run's owner role. CREATE DATABASE runs alone: it
            // refuses to run in the transaction a multi-statement command is.
            await PostgresAdmin.ExecuteAsync(session, $"CREATE DATABASE {Database} TEMPLATE {template} OWNER {OwnerRole} STRATEGY FILE_COPY", ct);
            await using (var grant = new NpgsqlBatch(session)
            {
                BatchCommands =
                {
                    new($"REVOKE ALL ON DATABASE {Database} FROM PUBLIC"),
                    new($"GRANT CONNECT ON DATABASE {Database} TO {OwnerRole}, {AppRole}"),
                    new("select pg_advisory_unlock_shared($1)") { Parameters = { new() { Value = key.Lock } } },
                },
            })
                await grant.ExecuteNonQueryAsync(ct);
            var unstamped = await StampUseAsync(session, template, ct);
            return (new PostgresTemplate(template, built, buildWall, string.Join("; ", new[] { housekeeping, undropped, unstamped }.OfType<string>()) is { Length: > 0 } said ? said : null),
                owner, app);
        }
        finally
        {
            // The connection goes back to the pool: a lock a failure left must not go with it.
            if (session.State == System.Data.ConnectionState.Open)
                await PostgresAdmin.ExecuteAsync(session, "select pg_advisory_unlock_all()", CancellationToken.None);
        }
    }

    /// <summary>The placeholders and the env contract variables the tiers get for the run's database.</summary>
    public (Dictionary<string, string> Placeholders, Dictionary<string, string> Variables) Values(PostgresLogin owner, PostgresLogin app) =>
        Values(Database, owner, app);

    private (Dictionary<string, string> Placeholders, Dictionary<string, string> Variables) Values(string database, PostgresLogin owner, PostgresLogin? app)
    {
        var port = service.Port.ToString(CultureInfo.InvariantCulture);
        var ownerUrl = PostgresAdmin.Url(service, database, owner.User, owner.Password);
        var placeholders = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["pg.host"] = HostService.Host,
            ["pg.port"] = port,
            ["pg.database"] = database,
            ["pg.owner_user"] = owner.User,
            ["pg.owner_password"] = owner.Password,
            ["pg.owner_url"] = ownerUrl,
        };
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TESTWALK_TEST_PG_HOST"] = HostService.Host,
            ["TESTWALK_TEST_PG_PORT"] = port,
            ["TESTWALK_TEST_PG_DATABASE"] = database,
            ["TESTWALK_TEST_PG_OWNER_USER"] = owner.User,
            ["TESTWALK_TEST_PG_OWNER_PASSWORD"] = owner.Password,
            ["TESTWALK_TEST_PG_OWNER_URL"] = ownerUrl,
        };
        if (app is not null)
        {
            placeholders["pg.app_user"] = app.User;
            placeholders["pg.app_password"] = app.Password;
            var appUrl = PostgresAdmin.Url(service, database, app.User, app.Password);
            placeholders["pg.app_url"] = appUrl;
            variables["TESTWALK_TEST_PG_APP_USER"] = app.User;
            variables["TESTWALK_TEST_PG_APP_PASSWORD"] = app.Password;
            variables["TESTWALK_TEST_PG_APP_URL"] = appUrl;
        }
        return (placeholders, variables);
    }

    /// <summary>
    /// The groups exist before anything is made in them: <see cref="OwnerGroup"/> and the plan's
    /// <c>app-role</c>, each NOLOGIN. Two runs may race to make one; the loser's error is the
    /// answer that it exists. A group that exists but can log in, or holds superuser, createrole or
    /// createdb, is refused: the run's roles would hold more than the group's grants. In the same
    /// round trip the session takes the template's lock shared; true when the template exists.
    /// </summary>
    private async Task<bool> EnsureGroupsAndLockAsync(NpgsqlConnection session, long lockKey, string template, CancellationToken ct)
    {
        string[] groups = [OwnerGroup, PostgresAdmin.Identifier(plan.AppRole)];
        await using var batch = new NpgsqlBatch(session);
        foreach (var group in groups)
            batch.BatchCommands.Add(new($"DO $$ BEGIN CREATE ROLE {group} NOLOGIN; EXCEPTION WHEN duplicate_object OR unique_violation THEN NULL; END $$"));
        batch.BatchCommands.Add(new("select string_agg(rolname, ', ' order by rolname) from pg_roles where rolname = any($1) and (rolcanlogin or rolsuper or rolcreaterole or rolcreatedb)")
            { Parameters = { new() { Value = groups } } });
        batch.BatchCommands.Add(new("select pg_advisory_lock_shared($1)") { Parameters = { new() { Value = lockKey } } });
        batch.BatchCommands.Add(new(PostgresAdmin.DatabaseExistsSql) { Parameters = { new() { Value = template } } });
        await using var rows = await batch.ExecuteReaderAsync(ct);
        await rows.ReadAsync(ct);
        var refused = rows.IsDBNull(0) ? null : rows.GetString(0);
        await rows.NextResultAsync(ct);
        await rows.NextResultAsync(ct);
        var exists = await rows.ReadAsync(ct);
        if (refused is not null)
            throw new CheckUnreadableException(
                $"the role {refused} on {service.Name} can log in or holds superuser, createrole or createdb; the runner makes it a NOLOGIN group with no attributes, so drop it or name another app-role");
        return exists;
    }

    /// <summary>
    /// Builds <paramref name="template"/>: a database the group owns, the migrations as a login role
    /// whose default role is the group (so the group owns what they make), then the template made
    /// from it by a rename once they exit 0. The login role goes before the rename: the template keeps
    /// no grant to a role that will not exist.
    /// </summary>
    private async Task BuildTemplateAsync(NpgsqlConnection admin, string template,
        Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>, Task<ProcessOutput>> migrate,
        Action<string, string> hold, CancellationToken ct)
    {
        var migration = new PostgresLogin(MigrationRole, PostgresAdmin.NewPassword());
        hold("pg.owner_password (migrate)", migration.Password);
        ledger.Add(new LedgerRole(MigrationRole, service.Port));
        ledger.Add(new LedgerDatabase(BuildDatabase, service.Port));
        await PostgresAdmin.ExecuteAsync(admin,
            $"""
            CREATE ROLE {MigrationRole} LOGIN PASSWORD {PostgresAdmin.VerifierLiteral(migration.Password)} IN ROLE {OwnerGroup};
            ALTER ROLE {MigrationRole} SET role = {OwnerGroup};
            """, ct);
        await PostgresAdmin.ExecuteAsync(admin, $"CREATE DATABASE {BuildDatabase} OWNER {OwnerGroup} STRATEGY FILE_COPY", ct);
        await PostgresAdmin.ExecuteAsync(admin,
            $"""
            REVOKE ALL ON DATABASE {BuildDatabase} FROM PUBLIC;
            GRANT CONNECT ON DATABASE {BuildDatabase} TO {MigrationRole};
            """, ct);
        // public belongs to pg_database_owner, which in a clone is the run's owner role; its sessions
        // act as the group (SET role), which would then be refused CREATE there. The group owns it.
        await using (var fresh = PostgresAdmin.DataSource(service, BuildDatabase))
            await PostgresAdmin.ExecuteAsync(fresh, $"ALTER SCHEMA public OWNER TO {OwnerGroup}", ct);

        var (placeholders, variables) = Values(BuildDatabase, migration, app: null);
        var output = await migrate(placeholders, variables);
        if (output.ExitCode != 0)
            throw new MigrationFailedException($"the migrations (line {plan.Migrate.Line}) exited {output.ExitCode}, so no template was made: {output.Cited("migrations")}");

        await using (var built = PostgresAdmin.DataSource(service, BuildDatabase))
        {
            // What the migrations made as the login role itself (a RESET ROLE) belongs to the group too.
            await PostgresAdmin.ExecuteAsync(built, $"REASSIGN OWNED BY {MigrationRole} TO {OwnerGroup}; DROP OWNED BY {MigrationRole}", ct);
        }
        await PostgresAdmin.ExecuteAsync(admin,
            $"""
            REVOKE ALL ON DATABASE {BuildDatabase} FROM {MigrationRole};
            SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{BuildDatabase}' AND pid <> pg_backend_pid();
            DROP ROLE {MigrationRole};
            """, ct);
        await PostgresAdmin.ExecuteAsync(admin, $"ALTER DATABASE {BuildDatabase} RENAME TO {template}", ct);
        await PostgresAdmin.ExecuteAsync(admin, $"ALTER DATABASE {template} WITH ALLOW_CONNECTIONS false IS_TEMPLATE true", ct);
    }

    /// <summary>
    /// Drops all but the newest <see cref="TemplatesKept"/> of the project's templates, each only
    /// when its own lock is free (no run is cloning or building it at this moment; one that is keeps
    /// it until a later build). <paramref name="current"/>, which the run just built, is always one of
    /// those kept: a template is as old as the start of its build, so others can be newer already,
    /// and its lock, which this session holds, would not stop the drop. Says what it could not drop.
    /// </summary>
    private static async Task<string?> DropOldTemplatesAsync(NpgsqlConnection session, string project, string current, CancellationToken ct)
    {
        try
        {
            var old = new List<string>();
            await using (var list = new NpgsqlCommand("select datname from pg_database where datname like $1 and datname <> $2 order by oid desc offset $3", session))
            {
                list.Parameters.AddWithValue($"wtt\\_tpl\\_{project}\\_%");
                list.Parameters.AddWithValue(current);
                list.Parameters.AddWithValue(TemplatesKept - 1);
                await using var rows = await list.ExecuteReaderAsync(ct);
                while (await rows.ReadAsync(ct)) old.Add(rows.GetString(0));
            }
            var kept = await TryDropTemplatesAsync(session, old, ct);
            return kept is [] ? null : $"old templates: {string.Join(", ", kept)}";
        }
        catch (PostgresException e)
        {
            return $"old templates not dropped ({e.SqlState} {e.MessageText})";
        }
    }

    /// <summary>
    /// Before a run looks for its template, drops every project's template but the
    /// <see cref="TemplatesKeptOnHost"/> most recently used and the run's own, which it is about to
    /// use, and every <c>wtt_tpl_</c> database that is not a template: a build killed between its
    /// rename and <c>IS_TEMPLATE true</c>, or a drop killed between <c>IS_TEMPLATE false</c> and the
    /// drop. A build or clone in progress holds the template's lock, so
    /// <see cref="TryDropTemplateAsync"/> leaves it. One run prunes at a time: the next one waits, then
    /// lists what is left, so none ends while a template it passed over is still being dropped. A
    /// failure never fails the run and stops at no template but its own: it is said in the run's
    /// Postgres step, and the next run prunes again.
    /// </summary>
    private static async Task<string?> PruneTemplatesAsync(NpgsqlConnection session, string current, CancellationToken ct)
    {
        var doomed = new List<string>();
        List<string> kept;
        try
        {
            // Bounded below the command timeout, which would end the run: a wait this long is said like any failure here, and the run goes on.
            await PostgresAdmin.ExecuteAsync(session, $"select set_config('lock_timeout', '20s', true); select pg_advisory_lock({DropLock.ToString(CultureInfo.InvariantCulture)})", ct);
            try
            {
                await using (var list = new NpgsqlCommand("""
                    with t as (
                        select datname, datistemplate,
                               coalesce(substring(shobj_description(oid, 'pg_database') from $2)::bigint,
                                        extract(epoch from (pg_stat_file('base/' || oid || '/PG_VERSION', true)).modification)::bigint) as used
                        from pg_database
                        where datname ~ '^wtt_tpl_[0-9a-f]{12}_[0-9a-f]{16}$')
                    select datname from t
                    where not datistemplate
                       or (datname <> $1
                           and datname not in (select datname from t where datistemplate order by used desc nulls last, datname limit $3))
                    order by datname
                    """, session))
                {
                    list.Parameters.AddWithValue(current);
                    list.Parameters.AddWithValue($"^{UseStampPrefix}([0-9]+)$");
                    list.Parameters.AddWithValue(TemplatesKeptOnHost);
                    await using var rows = await list.ExecuteReaderAsync(ct);
                    while (await rows.ReadAsync(ct)) doomed.Add(rows.GetString(0));
                }
                kept = await TryDropTemplatesAsync(session, doomed, ct);
            }
            finally
            {
                await LockAsync(session, "pg_advisory_unlock", DropLock, ct);
            }
            return kept is [] ? null : $"template prune: {string.Join(", ", kept)}";
        }
        catch (PostgresException e)
        {
            return $"template prune stopped ({e.SqlState} {e.MessageText})";
        }
    }

    /// <summary>
    /// Stamps <paramref name="template"/> as used now; says why not when it could not. Two runs
    /// cloning it at once may collide on the catalog row ("tuple concurrently updated"), and the
    /// other's stamp then says the same.
    /// </summary>
    private async Task<string?> StampUseAsync(NpgsqlConnection session, string template, CancellationToken ct)
    {
        try
        {
            await PostgresAdmin.ExecuteAsync(session,
                $"COMMENT ON DATABASE {template} IS '{UseStampPrefix}{time.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}'", ct);
            return null;
        }
        catch (PostgresException e)
        {
            return $"template use not stamped ({e.SqlState} {e.MessageText})";
        }
    }

    /// <summary>Drops each of <paramref name="names"/> as <see cref="TryDropTemplateAsync"/> does; one Postgres refuses to drop is returned with why, and stops none after it.</summary>
    private static async Task<List<string>> TryDropTemplatesAsync(NpgsqlConnection session, List<string> names, CancellationToken ct)
    {
        var kept = new List<string>();
        foreach (var name in names)
        {
            try
            {
                await TryDropTemplateAsync(session, name, ct);
            }
            catch (PostgresException e)
            {
                kept.Add($"{name} not dropped ({e.SqlState} {e.MessageText})");
            }
        }
        return kept;
    }

    /// <summary>Drops the template <paramref name="name"/> when its lock is free: no run is cloning or building it. One already gone is dropped.</summary>
    private static async Task TryDropTemplateAsync(NpgsqlConnection session, string name, CancellationToken ct)
    {
        var template = PostgresAdmin.Identifier(name);
        var lockKey = LockKeyOf(template[^16..]);
        await using var take = new NpgsqlCommand("select pg_try_advisory_lock($1)", session);
        take.Parameters.AddWithValue(lockKey);
        if (await take.ExecuteScalarAsync(ct) is not true) return;
        try
        {
            // DROP DATABASE refuses to run in a transaction block, which one multi-statement command is.
            await PostgresAdmin.ExecuteAsync(session, $"ALTER DATABASE {template} WITH IS_TEMPLATE false", ct);
            await PostgresAdmin.ExecuteAsync(session, $"DROP DATABASE IF EXISTS {template}", ct);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InvalidCatalogName)
        {
            // Gone since it was listed, which is what was wanted of it.
        }
        finally
        {
            await LockAsync(session, "pg_advisory_unlock", lockKey, ct);
        }
    }

    /// <summary>
    /// The template's key from git, never a walk of the disk: the root commit names the project; the
    /// files the <c>schema</c> globs match (tracked or not, as long as git does not ignore them, and
    /// present in the working tree) are hashed as the working tree holds them, so an edit not yet
    /// committed changes the key. Two git processes: one listing serves the tracked, the untracked
    /// and the deleted (<c>-t</c> tags each), and the contents are hashed here rather than by a
    /// third, <c>git hash-object</c>, since the key need only change when a file does.
    /// </summary>
    private async Task<(string Project, string Hash, long Lock)> SchemaKeyAsync(CancellationToken ct)
    {
        var rootsRead = GitRunner.RunAsync(repo, ["rev-list", "--max-parents=0", "HEAD"], ct);
        string[] pathspecs = [.. plan.Schema.Select(glob => $":(glob){glob}")];
        var listed = Split(await GitRunner.RunAsync(repo, ["ls-files", "-z", "-t", "--cached", "--others", "--deleted", "--exclude-standard", "--", .. pathspecs], ct));
        var roots = (await rootsRead).Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal).ToArray();
        if (roots is [])
            throw new CheckUnreadableException($"{repo} has no commit, so the runner cannot name its project's template");
        // "H " tracked, "? " untracked, "R " tracked and deleted from the working tree.
        var deleted = listed.Where(l => l.StartsWith("R ", StringComparison.Ordinal)).Select(l => l[2..]).ToHashSet(StringComparer.Ordinal);
        string[] files = [.. listed.Where(l => l.StartsWith("H ", StringComparison.Ordinal) || l.StartsWith("? ", StringComparison.Ordinal))
            .Select(l => l[2..]).Where(f => !deleted.Contains(f)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        if (files is [])
            throw new CheckUnreadableException(
                $"{Path.GetFileName(ModuleMap.PathIn(repo))} line {plan.Line}: schema {string.Join(' ', plan.Schema)} matches no file git sees, so no change to the migrations would ever rebuild the template");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"migrate\0{string.Join('\0', plan.Migrate.Argv)}\napp-role\0{plan.AppRole}\n"));
        foreach (var file in files)
        {
            var content = await File.ReadAllBytesAsync(Path.Combine(repo, file), ct);
            hash.AppendData(Encoding.UTF8.GetBytes($"{file}\0{content.Length}\0"));
            hash.AppendData(content);
        }
        var key = Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
        return (roots[0][..12], key, LockKeyOf(key));
    }

    private static long LockKeyOf(string hash16) => long.Parse(hash16, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    private static async Task LockAsync(NpgsqlConnection session, string function, long key, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"select {function}($1)", session);
        command.Parameters.AddWithValue(key);
        await command.ExecuteScalarAsync(ct);
    }

    private static string[] Split(string zeroSeparated) => zeroSeparated.Split('\0', StringSplitOptions.RemoveEmptyEntries);
}

/// <summary>A login role the run made, with the password it generated.</summary>
public sealed record PostgresLogin(string User, string Password);
