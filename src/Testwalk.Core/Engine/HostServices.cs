using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Testwalk.Config;

namespace Testwalk.Engine;

/// <summary>A kind of shared test service a host runs: one per major version, shared by every project and run on the host.</summary>
public enum HostServiceKind { Postgres, Keycloak }

/// <summary>
/// One of this host's test services as its file records it: the container that runs it, the
/// loopback port it publishes, and the admin account the runner provisions each run's database or
/// realm with. The password is generated on the host and lives only in the file (mode 0600).
/// </summary>
public sealed record HostService(HostServiceKind Kind, string Major, string Container, int Port, string AdminUser, string AdminPassword)
{
    /// <summary>Every host service binds loopback only.</summary>
    public const string Host = "127.0.0.1";

    /// <summary>The CPU limit the host's owner wrote into the file; null follows the machine (<see cref="ServiceCpu"/>).</summary>
    public int? Cpus { get; init; }

    /// <summary>How the file and the messages name it: <c>postgres 18</c>.</summary>
    public string Name => $"{HostServicesFile.NameOf(Kind)} {Major}";
}

/// <summary>The services file could not be read, or names a service twice: nothing is provisioned from a file that does not say one thing.</summary>
public sealed class HostServicesFileException(string message) : Exception(message);

/// <summary>
/// <c>~/.config/testwalk/test-services.kdl</c>: this host's test services, written by
/// <c>testwalk services up</c> and read by every run. One block per service:
/// <code>
/// postgres "18" {
///   container "testwalk-test-pg18"
///   port 54321
///   admin-user "postgres"
///   admin-password "..."
/// }
/// </code>
/// The owner may add <c>cpus 4</c>, the service's CPU limit, which <c>up</c> keeps.
/// It holds admin passwords, so its directory is 0700 and the file 0600, it is written to a
/// temporary name and renamed (a reader never sees half of it), and nothing prints it.
/// </summary>
public static class HostServicesFile
{
    private static readonly IReadOnlyDictionary<string, HostServiceKind> Kinds = new Dictionary<string, HostServiceKind>
    {
        ["postgres"] = HostServiceKind.Postgres,
        ["keycloak"] = HostServiceKind.Keycloak,
    };

    private const string CpusField = "cpus";

    private static readonly string[] Required = ["container", "port", "admin-user", "admin-password"];

    private static readonly string[] Fields = [.. Required, CpusField];

    /// <summary>The file under <paramref name="home"/>.</summary>
    /// <para>testwalk's own, <c>~/.config/testwalk/test-services.kdl</c>, unless only the one under its earlier name is
    /// there (a host whose services were made before), which is then the host's: read, and written by
    /// <c>services up</c>, so both names' readers see one set of services.</para>
    public static string PathUnder(string home)
    {
        var own = Path.Combine(home, ".config", "testwalk", "test-services.kdl");
        var earlier = EarlierPathUnder(home);
        return !File.Exists(own) && File.Exists(earlier) ? earlier : own;
    }

    /// <summary>The services file under testwalk's earlier name.</summary>
    public static string EarlierPathUnder(string home) => Runs.EarlierNames.Earlier(home, ".config", "test-services.kdl");

    /// <summary>The name a kind is written with in the file and in messages (<c>postgres</c>).</summary>
    public static string NameOf(HostServiceKind kind) => Kinds.First(p => p.Value == kind).Key;

    /// <summary>The services <paramref name="path"/> records; none when there is no such file.</summary>
    public static ImmutableArray<HostService> Read(string path)
    {
        if (!File.Exists(path)) return [];
        IReadOnlyList<KdlNode> nodes;
        try
        {
            nodes = Kdl.Parse(File.ReadAllText(path));
        }
        catch (KdlSyntaxException e)
        {
            throw new HostServicesFileException($"{path}: {e.Message}");
        }
        var services = ImmutableArray.CreateBuilder<HostService>();
        foreach (var node in nodes)
        {
            if (!Kinds.TryGetValue(node.Name, out var kind) || node.Args is not [string { Length: > 0 } major])
                throw new HostServicesFileException($"{path} line {node.Line}: expected `postgres \"<major>\" {{ ... }}` or `keycloak \"<major>\" {{ ... }}`");
            var values = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var child in node.Children)
            {
                if (!Fields.Contains(child.Name) || child.Args is not [var value] || child.Children.Count != 0 || !values.TryAdd(child.Name, value))
                    throw new HostServicesFileException($"{path} line {child.Line}: '{child.Name}' is not one of {string.Join(", ", Fields)} given once with one value");
            }
            if (Required.FirstOrDefault(f => !values.ContainsKey(f)) is { } absent)
                throw new HostServicesFileException($"{path} line {node.Line}: {node.Name} {major} has no {absent}");
            if (values["port"] is not long port || port is < 1 or > 65535 || values["container"] is not string container
                || values["admin-user"] is not string user || values["admin-password"] is not string password)
                throw new HostServicesFileException($"{path} line {node.Line}: {node.Name} {major} needs a port number and string container, admin-user and admin-password");
            int? cpus = null;
            if (values.TryGetValue(CpusField, out var limit))
                cpus = limit is long and >= 1 and <= int.MaxValue ? (int)(long)limit
                    : throw new HostServicesFileException($"{path} line {node.Line}: {node.Name} {major} needs a whole number of at least 1 as {CpusField}");
            var service = new HostService(kind, major, container, (int)port, user, password) { Cpus = cpus };
            if (services.Any(s => s.Kind == kind && s.Major == major))
                throw new HostServicesFileException($"{path} line {node.Line}: {service.Name} is named twice");
            services.Add(service);
        }
        return services.ToImmutable();
    }

    /// <summary>Writes <paramref name="services"/> to <paramref name="path"/>: directory 0700, a 0600 temporary file renamed over it.</summary>
    public static void Write(string path, IEnumerable<HostService> services)
    {
        // 0600 is a Unix mode, and the services are Linux's alone (their lease reads /proc).
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("the host's test services file is written on Linux only");
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var text = new StringBuilder("// Written by `testwalk services up`. It holds admin passwords: keep it 0600 and never print it.\n");
        foreach (var s in services)
        {
            text.Append(CultureInfo.InvariantCulture, $"{NameOf(s.Kind)} {Quote(s.Major)} {{\n");
            text.Append(CultureInfo.InvariantCulture, $"  container {Quote(s.Container)}\n");
            text.Append(CultureInfo.InvariantCulture, $"  port {s.Port}\n");
            text.Append(CultureInfo.InvariantCulture, $"  admin-user {Quote(s.AdminUser)}\n");
            text.Append(CultureInfo.InvariantCulture, $"  admin-password {Quote(s.AdminPassword)}\n");
            if (s.Cpus is { } cpus) text.Append(CultureInfo.InvariantCulture, $"  {CpusField} {cpus}\n");
            text.Append("}\n");
        }
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        }))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(text.ToString());
        }
        // A temporary left by an earlier writer kept its mode; this one is 0600 whatever it was.
        File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temporary, path, overwrite: true);
    }

    private static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
