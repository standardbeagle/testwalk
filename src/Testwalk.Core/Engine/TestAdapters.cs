using System.Collections.Immutable;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Testwalk.Engine;

/// <summary>An adapter platform: the name <c>init</c> takes and the directory, from the repository's root, it is written to.</summary>
public sealed record TestAdapter(string Platform, string Directory);

/// <summary><c>testwalk init</c> refused, and wrote nothing: the message says what to do.</summary>
public sealed class AdapterInitRefusedException(string message) : Exception(message);

/// <summary>
/// The adapters the executable carries (<c>Testing/Adapters/</c>, embedded), written into a
/// repository by <c>testwalk init</c> and checked by every <c>testwalk</c>.
///
/// <para>Each file's first line names the runner's version and the SHA-256 of the rest of the
/// file. The hash is what both check. A run compares it with the hash of the file this executable
/// carries: a copy init wrote from other content is refused, naming init, while one from another
/// build with the same content is current, so a redeploy (a new <c>+sha</c> in the version) stales
/// nothing. init compares it with the copy's own rest: one that still hashes to its first line is
/// init's own and is rewritten; one that does not was edited, and init refuses rather than
/// overwrite the edit. The version is for the reader.</para>
/// </summary>
public static class TestAdapters
{
    public const string VersionPlaceholder = "{{testwalk-version}}";

    // The placeholder's name in the adapters as an earlier testwalk wrote them, read as VersionPlaceholder.
    private const string EarlierVersionPlaceholder = "{{worktrack-version}}";
    public const string HashPlaceholder = "{{content-sha256}}";

    private const string ResourcePrefix = "Testwalk.Engine.Adapters/";
    private const string ExtensibilityPackage = "xunit.v3.extensibility.core";
    private const string PackagesProps = "Directory.Packages.props";

    public static ImmutableArray<TestAdapter> All { get; } =
        [new("dotnet", "tests/Testwalk.Testing"), new("ts", "tests/testwalk-testing")];

    /// <summary>
    /// The adapters as an earlier testwalk wrote them, under the names it had then. init no longer writes them; a copy of
    /// one still in a repository is current while it matches, so a project that has not moved runs unchanged.
    /// </summary>
    public static ImmutableArray<TestAdapter> Earlier { get; } =
        [new("legacy-dotnet", "tests/Worktrack.Testing"), new("legacy-ts", "tests/worktrack-testing")];

    /// <summary>This runner's version, the Host's informational version, as each copy's first line names it.</summary>
    public static string Version { get; } =
        typeof(TestAdapters).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    /// <summary>
    /// A usage message naming every adapter file under <paramref name="repo"/> whose first line
    /// names other content than the file this executable carries, or null when each one there names
    /// it (or none is there).
    /// </summary>
    public static string? Stale(string repo)
    {
        var stale = new List<string>();
        foreach (var adapter in All.Concat(Earlier))
        {
            var directory = Path.Combine(repo, adapter.Directory);
            if (!Directory.Exists(directory)) continue;
            var central = adapter.Platform is "dotnet" or "legacy-dotnet" ? CentralPackages(repo, directory) : null;
            foreach (var (file, template) in Templates(adapter))
            {
                var path = Path.Combine(directory, file);
                if (!File.Exists(path)) continue;
                var header = Header(template, File.ReadAllText(path));
                if (header?.Hash != Sha256(Rest(Shipped(template, file, central))))
                    stale.Add($"{adapter.Directory}/{file} ({(header is null ? "no version in its first line" : $"from {header.Version}")})");
            }
            if (stale.Count > 0)
                return $"the adapter in {adapter.Directory} is not this runner's ({Version}): {string.Join(", ", stale)}; run `testwalk init {adapter.Platform.Replace("legacy-", "", StringComparison.Ordinal)}` to refresh it"
                    + (adapter.Platform.StartsWith("legacy-", StringComparison.Ordinal) ? $" (init writes it as {All.First(a => adapter.Platform.EndsWith(a.Platform, StringComparison.Ordinal)).Directory}; move your tests' references to it)" : "");
        }
        return null;
    }

    /// <summary>
    /// Writes <paramref name="platform"/>'s adapter into <paramref name="repo"/> at
    /// <paramref name="version"/>, and, for .NET under central package management, its package's
    /// version into <c>Directory.Packages.props</c>. Every refusal is decided before anything is
    /// written. Returns a line per file it wrote.
    /// </summary>
    public static ImmutableArray<string> Init(string repo, string platform, string version)
    {
        var adapter = All.FirstOrDefault(a => a.Platform == platform)
            ?? throw new AdapterInitRefusedException($"init takes {string.Join(" or ", All.Select(a => a.Platform))}, not '{platform}'");
        var directory = Path.Combine(repo, adapter.Directory);

        var writes = new List<(string Path, string Text, string Line)>();
        var edited = new List<string>();
        var central = adapter.Platform == "dotnet" ? CentralPackages(repo, directory) : null;
        foreach (var (file, template) in Templates(adapter))
        {
            var path = Path.Combine(directory, file);
            var shown = $"{adapter.Directory}/{file}";
            var text = Render(Shipped(template, file, central), version);
            if (!File.Exists(path))
                writes.Add((path, text, $"wrote {shown}"));
            else if (Unedited(template, File.ReadAllText(path)))
                writes.Add((path, text, $"refreshed {shown}"));
            else
                edited.Add(shown);
        }
        if (edited.Count > 0)
            throw new AdapterInitRefusedException(
                $"{string.Join(", ", edited)} {(edited.Count == 1 ? "was" : "were")} edited since init wrote {(edited.Count == 1 ? "it" : "them")} (the rest no longer hashes to the first line); move the change out, delete the file, and run init again");
        if (central is { } props && PackageVersionAdded(props) is { } added)
            writes.Add((props.Path, added, $"added {ExtensibilityPackage} to {Path.GetRelativePath(repo, props.Path).Replace('\\', '/')}"));

        Directory.CreateDirectory(directory);
        foreach (var (path, text, _) in writes) WriteWhole(path, text);
        return [.. writes.Select(w => w.Line)];
    }

    /// <summary>
    /// <paramref name="template"/> with <see cref="VersionPlaceholder"/> replaced by
    /// <paramref name="version"/> and <see cref="HashPlaceholder"/> by the SHA-256 of everything
    /// after its first line.
    /// </summary>
    public static string Render(string template, string version)
    {
        var text = template.Replace(VersionPlaceholder, version, StringComparison.Ordinal).Replace(EarlierVersionPlaceholder, version, StringComparison.Ordinal);
        var split = text.IndexOf('\n', StringComparison.Ordinal) + 1;
        return text[..split].Replace(HashPlaceholder, Sha256(text[split..]), StringComparison.Ordinal) + text[split..];
    }

    // The template init writes for file: under central management the project drops its Version.
    private static string Shipped(string template, string file, CentralProps? central) =>
        central is null || !file.EndsWith(".csproj", StringComparison.Ordinal) ? template : WithoutVersion(template);

    // Everything after the first line, which is what the header's hash covers. The version stands
    // only in the first line, so the rest, and its hash, is the same in every build.
    private static string Rest(string template)
    {
        var rest = template[(template.IndexOf('\n', StringComparison.Ordinal) + 1)..];
        if (rest.Contains(VersionPlaceholder, StringComparison.Ordinal))
            throw new InvalidOperationException($"an adapter template names {VersionPlaceholder} after its first line, so its hash would differ per build");
        return rest;
    }

    private sealed record CopyHeader(string Version, string Hash);

    // The first line read against the template's own, its placeholders the parts read out.
    private static CopyHeader? Header(string template, string text)
    {
        var first = template[..template.IndexOf('\n', StringComparison.Ordinal)];
        var pattern = "^" + Regex.Escape(first)
            .Replace(Regex.Escape(VersionPlaceholder), @"(?<version>\S+)", StringComparison.Ordinal)
            .Replace(Regex.Escape(HashPlaceholder), "(?<hash>[0-9a-f]{64})", StringComparison.Ordinal) + "$";
        var line = text.IndexOf('\n', StringComparison.Ordinal) is var end and >= 0 ? text[..end] : text;
        return Regex.Match(line, pattern, RegexOptions.CultureInvariant) is { Success: true } m
            ? new CopyHeader(m.Groups["version"].Value, m.Groups["hash"].Value)
            : null;
    }

    private static bool Unedited(string template, string text) =>
        Header(template, text) is { } header && header.Hash == Sha256(text[(text.IndexOf('\n', StringComparison.Ordinal) + 1)..]);

    private static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static IEnumerable<(string File, string Template)> Templates(TestAdapter adapter)
    {
        var prefix = $"{ResourcePrefix}{adapter.Platform}/";
        var assembly = typeof(TestAdapters).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            yield return (name[prefix.Length..], reader.ReadToEnd().Replace(EarlierVersionPlaceholder, VersionPlaceholder, StringComparison.Ordinal));
        }
    }

    private sealed record CentralProps(string Path, XDocument Document);

    // MSBuild uses the nearest Directory.Packages.props above the project; init looks no higher
    // than the repository's root. Central management makes a PackageReference's Version an error
    // (NU1008), so the adapter's project drops it and the props carry the package's version.
    private static CentralProps? CentralPackages(string repo, string directory)
    {
        var root = Path.GetFullPath(repo);
        for (var at = Path.GetFullPath(directory); ; at = Path.GetDirectoryName(at)!)
        {
            var path = Path.Combine(at, PackagesProps);
            if (File.Exists(path))
            {
                var document = XDocument.Load(path, LoadOptions.PreserveWhitespace);
                var managed = document.Descendants().Any(e => e.Name.LocalName == "ManagePackageVersionsCentrally"
                    && string.Equals(e.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase));
                return managed ? new CentralProps(path, document) : null;
            }
            if (string.Equals(at, root, StringComparison.Ordinal) || Path.GetDirectoryName(at) is null) return null;
        }
    }

    private static string WithoutVersion(string template)
    {
        const string pinned = $"<PackageReference Include=\"{ExtensibilityPackage}\" Version=\"1.0.0\" />";
        if (!template.Contains(pinned, StringComparison.Ordinal))
            throw new InvalidOperationException($"the .NET adapter's project no longer references {ExtensibilityPackage} as init expects");
        return template.Replace(pinned, $"<PackageReference Include=\"{ExtensibilityPackage}\" />", StringComparison.Ordinal);
    }

    // The props with a PackageVersion for the adapter's package beside the repository's xunit.v3 one,
    // at that version; null when it already has one. The version is the repository's own: a guess
    // older than xunit.v3's would, under transitive pinning, downgrade the package the tests run on.
    private static string? PackageVersionAdded(CentralProps props)
    {
        var versions = props.Document.Descendants().Where(e => e.Name.LocalName == "PackageVersion").ToArray();
        if (versions.Any(e => string.Equals((string?)e.Attribute("Include"), ExtensibilityPackage, StringComparison.OrdinalIgnoreCase)))
            return null;
        var xunit = versions.FirstOrDefault(e => (string?)e.Attribute("Include") is { } name && (string?)e.Attribute("Version") is { Length: > 0 }
                && (name.Equals("xunit.v3", StringComparison.OrdinalIgnoreCase) || name.StartsWith("xunit.v3.mtp-", StringComparison.OrdinalIgnoreCase)))
            ?? throw new AdapterInitRefusedException(
                $"{props.Path} manages package versions centrally but declares no PackageVersion for xunit.v3, so init cannot tell which {ExtensibilityPackage} to pin; add <PackageVersion Include=\"{ExtensibilityPackage}\" Version=\"<your xunit.v3 version>\" /> and run init again");
        var indent = xunit.PreviousNode is XText { Value: var space } && space.LastIndexOf('\n') is var nl and >= 0 ? space[nl..] : "\n    ";
        xunit.AddAfterSelf(new XText(indent), new XElement(xunit.Name.Namespace + "PackageVersion",
            new XAttribute("Include", ExtensibilityPackage), new XAttribute("Version", (string)xunit.Attribute("Version")!)));
        return props.Document.Declaration is null
            ? props.Document.ToString(SaveOptions.DisableFormatting)
            : props.Document.Declaration + props.Document.ToString(SaveOptions.DisableFormatting);
    }

    // Written beside, then moved over: a reader sees the old file or the new one, never half of one.
    private static void WriteWhole(string path, string text)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temporary, text);
        File.Move(temporary, path, overwrite: true);
    }
}
