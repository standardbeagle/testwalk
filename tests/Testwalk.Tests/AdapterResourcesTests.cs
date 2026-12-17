using System.Reflection;
using Testwalk.Tests;

namespace Testwalk.Tests;

/// <summary>
/// The test adapters ship inside the `testwalk` executable for `testwalk init` to write into a
/// project (the .NET one as the Testwalk.Testing project, the TypeScript one as testwalk-testing).
/// </summary>
[Trait("Tier", "Unit")]
public sealed class AdapterResourcesTests
{
    private const string Sources = "src/Testwalk.Core/Engine/Adapters/";
    private const string ResourcePrefix = "Testwalk.Engine.Adapters/";

    private static readonly Assembly Host = Assembly.Load("Testwalk.Core");

    [Fact]
    public void Every_tracked_adapter_file_is_embedded_under_its_platform()
    {
        var tracked = RepoFiles.Files
            .Where(f => f.StartsWith(Sources, StringComparison.Ordinal))
            .Select(f => ResourcePrefix + f[Sources.Length..])
            .Order(StringComparer.Ordinal);
        var embedded = Host.GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);

        Assert.Equal(tracked, embedded);
        Assert.Contains(ResourcePrefix + "dotnet/Testwalk.Testing.csproj", embedded);
        Assert.Contains(ResourcePrefix + "ts/index.ts", embedded);
    }

    // init substitutes its own version and the hash of the rest of the file for the placeholders;
    // the runner refuses a copy whose first line names another version, and init refuses to
    // overwrite one whose rest no longer hashes to it, so both belong in the first line only.
    [Fact]
    public void Every_adapter_file_carries_the_version_and_hash_placeholders_in_its_first_line_only()
    {
        var missing = Host.GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            .Where(n =>
            {
                using var reader = new StreamReader(Host.GetManifestResourceStream(n)!);
                var (first, rest) = (reader.ReadLine() ?? "", reader.ReadToEnd());
                // The adapters as an earlier testwalk wrote them keep their placeholder's earlier name.
                var version = n.Contains("/legacy-", StringComparison.Ordinal) ? "{{worktrack-version}}" : Testwalk.Engine.TestAdapters.VersionPlaceholder;
                return !first.Contains(version, StringComparison.Ordinal) || !first.Contains("{{content-sha256}}", StringComparison.Ordinal)
                    || rest.Contains(version, StringComparison.Ordinal) || rest.Contains("{{content-sha256}}", StringComparison.Ordinal);
            })
            .ToArray();

        Assert.True(missing.Length == 0, "an adapter file without both placeholders in its first line, or with one below it:\n" + string.Join('\n', missing));
    }
}
