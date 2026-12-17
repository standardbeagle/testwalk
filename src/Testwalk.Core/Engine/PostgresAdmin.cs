using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Testwalk.Engine;

/// <summary>
/// The host Postgres as its superuser sees it: connections, identifiers and passwords as the run's
/// provisioning and teardown need them. A password reaches the server only as a SCRAM verifier
/// computed here, so even a server that logs every statement never logs a password.
/// </summary>
public static class PostgresAdmin
{
    /// <summary>Postgres truncates a longer identifier; every name the runner makes stays inside it.</summary>
    public const int MaxIdentifierBytes = 63;

    /// <summary>The database the admin connects to for everything but a template's build.</summary>
    public const string AdminDatabase = "postgres";

    // A login is the dearest call a run makes of the service (a backend started and a SCRAM exchange,
    // 4096 rounds of PBKDF2 on each side); one pool per service and admin serves the run's
    // provisioning, its teardown and every run after it in this process.
    private static readonly ConcurrentDictionary<(int Port, string User, string Password), NpgsqlDataSource> AdminPools = new();

    /// <summary>
    /// The service's admin on <see cref="AdminDatabase"/>, pooled for the life of the process and
    /// never disposed by a caller. Only connections to the admin database are pooled: an idle
    /// connection left to a database would keep a rename or a drop of it waiting.
    /// </summary>
    public static NpgsqlDataSource Admin(HostService service) =>
        AdminPools.GetOrAdd((service.Port, service.AdminUser, service.AdminPassword),
            key => Create(key.Port, AdminDatabase, key.User, key.Password, pooling: true));

    /// <summary>A data source on <paramref name="database"/> as the service's admin, unpooled (a template's build).</summary>
    public static NpgsqlDataSource DataSource(HostService service, string database) =>
        DataSource(service, database, service.AdminUser, service.AdminPassword);

    /// <summary>A data source on <paramref name="database"/> as <paramref name="user"/>, unpooled.</summary>
    public static NpgsqlDataSource DataSource(HostService service, string database, string user, string password) =>
        Create(service.Port, database, user, password, pooling: false);

    private static NpgsqlDataSource Create(int port, string database, string user, string password, bool pooling) =>
        NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder
        {
            Host = HostService.Host,
            Port = port,
            Database = database,
            Username = user,
            Password = password,
            Pooling = pooling,
            // A drop waits on Postgres's own five seconds for exiting backends; that is the slowest call here.
            CommandTimeout = 30,
        });

    /// <summary><paramref name="name"/> as an identifier, refusing one the runner did not make safe (lower case, digits, '_', at most 63 bytes).</summary>
    public static string Identifier(string name) =>
        name.Length is > 0 and <= MaxIdentifierBytes && name.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_') && name[0] is not (>= '0' and <= '9')
            ? name
            : throw new ArgumentException($"'{name}' is not an identifier the runner makes (lower case, digits and '_', at most {MaxIdentifierBytes} bytes)", nameof(name));

    /// <summary>A generated password: 64 hex characters, which need no quoting in a URL or a connection string.</summary>
    public static string NewPassword() => RandomNumberGenerator.GetHexString(64, lowercase: true);

    /// <summary>
    /// The SCRAM-SHA-256 verifier Postgres stores for <paramref name="password"/> (RFC 5802 and
    /// Postgres's <c>scram_build_secret</c>, a 16-byte salt), as a quoted literal for
    /// <c>PASSWORD</c>. Postgres keeps a verifier given in that form as it is, so the password
    /// itself never reaches the server.
    /// </summary>
    /// <remarks>
    /// One iteration, not Postgres's 4096. The count is key stretching: it slows a guesser who holds
    /// the verifier, which matters for a password a person chose. Every password given here is
    /// <see cref="NewPassword"/>'s 256 random bits, which no guesser enumerates at any count, while
    /// the count is paid in full on every role made (here, and again by the server, which runs the
    /// derivation once on <c>CREATE ROLE</c>: 7 ms at 4096 on a dev machine, 0.2 ms at 1) and by the
    /// client on every login.
    /// </remarks>
    public static string VerifierLiteral(string password)
    {
        const int Iterations = 1;
        var salt = RandomNumberGenerator.GetBytes(16);
        var salted = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);
        var storedKey = SHA256.HashData(HMACSHA256.HashData(salted, "Client Key"u8));
        var serverKey = HMACSHA256.HashData(salted, "Server Key"u8);
        return $"'SCRAM-SHA-256${Iterations}:{Convert.ToBase64String(salt)}${Convert.ToBase64String(storedKey)}:{Convert.ToBase64String(serverKey)}'";
    }

    /// <summary>A <c>postgres://</c> URI for <paramref name="user"/> on <paramref name="database"/>, its credentials URL-encoded.</summary>
    public static string Url(HostService service, string database, string user, string password) =>
        $"postgres://{Uri.EscapeDataString(user)}:{Uri.EscapeDataString(password)}@{HostService.Host}:{service.Port}/{Uri.EscapeDataString(database)}";

    /// <summary>Runs <paramref name="sql"/> on <paramref name="source"/>, one statement or several with no parameters.</summary>
    public static async Task ExecuteAsync(NpgsqlDataSource source, string sql, CancellationToken ct)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Runs <paramref name="sql"/> on <paramref name="connection"/>, one statement or several with no parameters, in one round trip.</summary>
    public static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Whether a query with one text parameter returns a row.</summary>
    public static async Task<bool> ExistsAsync(NpgsqlConnection connection, string sql, string parameter, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(parameter);
        return await command.ExecuteScalarAsync(ct) is not null;
    }

    /// <summary>Whether database <paramref name="name"/> exists.</summary>
    public static Task<bool> DatabaseExistsAsync(NpgsqlConnection connection, string name, CancellationToken ct) =>
        ExistsAsync(connection, DatabaseExistsSql, name, ct);

    /// <summary>Whether role <paramref name="name"/> exists.</summary>
    public static Task<bool> RoleExistsAsync(NpgsqlConnection connection, string name, CancellationToken ct) =>
        ExistsAsync(connection, RoleExistsSql, name, ct);

    /// <summary>Whether database <paramref name="name"/> exists, on a connection of its own from <paramref name="source"/>.</summary>
    public static async Task<bool> DatabaseExistsAsync(NpgsqlDataSource source, string name, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        return await DatabaseExistsAsync(connection, name, ct);
    }

    /// <summary>Whether role <paramref name="name"/> exists, on a connection of its own from <paramref name="source"/>.</summary>
    public static async Task<bool> RoleExistsAsync(NpgsqlDataSource source, string name, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        return await RoleExistsAsync(connection, name, ct);
    }

    public const string DatabaseExistsSql = "select 1 from pg_database where datname = $1";

    public const string RoleExistsSql = "select 1 from pg_roles where rolname = $1";
}
