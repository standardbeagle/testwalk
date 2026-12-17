using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using Testwalk.Reports;

namespace Testwalk.Engine;

/// <summary>The Playwright a tier's project pins, as its installed <c>playwright-core</c> confirms, and that version's headless shell revision.</summary>
public sealed record PlaywrightPin(string Version, string Revision);

/// <summary>
/// The browsers a Playwright tier runs on. Every tier gets <see cref="BrowserStore.PathVariable"/>, one store per
/// host (<see cref="BrowserStore.StoreUnder"/>), so a browser is installed once for every project and run. A tier
/// that declares <c>playwright "&lt;dir&gt;"</c> names the project directory holding its
/// <c>package.json</c>; before the first such tier the runner reads the version that project pins
/// and installs that version's headless shell when the store lacks it.
///
/// <para>The install runs the project's own <c>node_modules/.bin/playwright</c>, never
/// <c>npx playwright</c>: npx fetches whatever Playwright the registry has when the local one is
/// missing, which would install a browser for a version the project does not run. Browser garbage
/// collection is off for it (<see cref="BrowserStore.SkipCollectionVariable"/>): an install for one project's
/// version never removes another's.</para>
/// </summary>
public static partial class PlaywrightBrowsers
{
    // The test runner, or the library a project drives browsers with itself (a harness in node, a crawler); both
    // install through the same node_modules/.bin/playwright and pin the same playwright-core.
    private static readonly string[] Packages = ["@playwright/test", "playwright"];

    private const string Pinned = "@playwright/test or playwright";

    /// <summary>The command that installs the shell for <paramref name="directory"/>'s Playwright.</summary>
    public static ImmutableArray<string> InstallCommand(string directory) => [$"{directory}/node_modules/.bin/playwright", "install", BrowserStore.Shell];

    /// <summary>
    /// The version <paramref name="directory"/> pins (its <c>package-lock.json</c>, else an exact
    /// version in its <c>package.json</c>), checked against the <c>playwright-core</c> installed
    /// there, and that version's shell revision. No pin is <see cref="CheckUnreadableException"/>;
    /// dependencies missing or of another version are <see cref="CheckToolMissingException"/>, the
    /// host's setup.
    /// </summary>
    public static PlaywrightPin Read(string repo, string directory)
    {
        var project = Path.Combine(repo, directory);
        var pinned = LockedVersion(project, directory) ?? DeclaredVersion(project, directory)
            ?? throw new CheckUnreadableException(
                $"{directory} pins no {Pinned} version: give it a package-lock.json, or an exact version (\"1.60.0\") in its package.json");

        var core = Path.Combine(project, "node_modules", "playwright-core");
        var installed = File.Exists(Path.Combine(core, "package.json"))
            ? Json(Path.Combine(core, "package.json"), $"{directory}/node_modules/playwright-core/package.json").TryGetProperty("version", out var v) ? v.GetString() : null
            : null;
        if (installed != pinned)
            throw new CheckToolMissingException(
                $"{directory} pins Playwright {pinned} but its node_modules holds playwright-core {installed ?? "not at all"}; install the project's dependencies (npm ci --prefix {directory}) in a build step");

        var browsers = Json(Path.Combine(core, "browsers.json"), $"{directory}/node_modules/playwright-core/browsers.json");
        var revision = browsers.TryGetProperty("browsers", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(b => b.TryGetProperty("name", out var n) && n.GetString() == BrowserStore.Shell)
                .Select(b => b.TryGetProperty("revision", out var r) ? r.GetString() : null).FirstOrDefault()
            : null;
        return new PlaywrightPin(pinned, revision is { Length: > 0 }
            ? revision
            : throw new CheckUnreadableException($"{directory}/node_modules/playwright-core/browsers.json names no {BrowserStore.Shell} revision"));
    }

    private static string? LockedVersion(string project, string directory)
    {
        var path = Path.Combine(project, "package-lock.json");
        if (!File.Exists(path)) return null;
        var root = Json(path, $"{directory}/package-lock.json");
        if (!root.TryGetProperty("packages", out var packages)) return null;
        foreach (var package in Packages)
        {
            if (packages.TryGetProperty($"node_modules/{package}", out var entry)
                && entry.TryGetProperty("version", out var version) && version.GetString() is { Length: > 0 } text)
                return text;
        }
        return null;
    }

    // A range ("^1.60.0") pins nothing: what it resolves to is what the lockfile says.
    private static string? DeclaredVersion(string project, string directory)
    {
        var path = Path.Combine(project, "package.json");
        if (!File.Exists(path)) throw new CheckUnreadableException($"{directory} has no package.json, so it is not the Playwright project `playwright` names");
        var root = Json(path, $"{directory}/package.json");
        foreach (var package in Packages)
        foreach (var group in new[] { "devDependencies", "dependencies" })
        {
            if (root.TryGetProperty(group, out var dependencies) && dependencies.TryGetProperty(package, out var version)
                && version.GetString() is { } text && ExactVersion().IsMatch(text))
                return text;
        }
        return null;
    }

    private static JsonElement Json(string path, string shown)
    {
        if (!File.Exists(path)) throw new CheckToolMissingException($"{shown} is not there; install the project's dependencies in a build step");
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.Clone();
        }
        catch (JsonException e)
        {
            throw new CheckUnreadableException($"{shown} is not JSON: {e.Message}");
        }
    }

    [GeneratedRegex(@"^[0-9]+\.[0-9]+\.[0-9]+$")]
    private static partial Regex ExactVersion();
}
