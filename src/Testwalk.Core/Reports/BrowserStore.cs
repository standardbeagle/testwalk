using System.Runtime.InteropServices;
using System.Text.Json;
using Testwalk.Git;
using Testwalk.Runs;

namespace Testwalk.Reports;

/// <summary>
/// The host's one store of Playwright browsers, under worktrack's own cache directory, so a browser
/// is installed once for every project, tier and check, and a sweep of Playwright's default cache
/// leaves it alone (a cleared <c>~/.cache/ms-playwright</c> once blocked
/// every UI check on a host for three hours). Garbage collection is off for
/// every install into it (<see cref="SkipCollectionVariable"/>): one version's install never removes
/// another's.
/// </summary>
public static class BrowserStore
{
    public const string PathVariable = "PLAYWRIGHT_BROWSERS_PATH";
    public const string SkipCollectionVariable = "PLAYWRIGHT_SKIP_BROWSER_GC";
    public const string Shell = "chromium-headless-shell";

    /// <summary>The host's store under <paramref name="home"/>.</summary>
    public static string StoreUnder(string home)
    {
        // A host that filled the store under testwalk's earlier name keeps it, rather than download every browser again.
        var own = Path.Combine(home, ".cache", "testwalk", "ms-playwright");
        var earlier = Runs.EarlierNames.Earlier(home, ".cache", "ms-playwright");
        return !Directory.Exists(own) && Directory.Exists(earlier) ? earlier : own;
    }

    /// <summary>Whether <paramref name="store"/> holds a whole install of the shell at <paramref name="revision"/> (Playwright writes the marker last).</summary>
    public static bool Installed(string store, string revision) =>
        File.Exists(Path.Combine(store, $"chromium_headless_shell-{revision}", "INSTALLATION_COMPLETE"));

    /// <summary>
    /// The store the visual check's own Playwright (the engine's pinned driver) launches from, with
    /// that driver's headless shell in it: installed by the bundled driver when the store lacks it,
    /// never by <c>npx</c>. <see cref="PathVariable"/>, when set, names the store instead of HOME's.
    /// A host with neither, or an install that fails or leaves no whole shell, is
    /// <see cref="CheckToolMissingException"/>: the host's setup, not the change.
    /// </summary>
    public static async Task<string> PrepareEngineShellAsync(CancellationToken ct)
    {
        var store = Environment.GetEnvironmentVariable(PathVariable) is { Length: > 0 } named ? named
            : HostTools.Home(Environment.GetEnvironmentVariable) is { Length: > 0 } home ? StoreUnder(home)
            : throw new CheckToolMissingException($"this host has no browser store: set HOME or {PathVariable}");
        var driver = Path.Combine(AppContext.BaseDirectory, ".playwright");
        var revision = EngineShellRevision(driver);
        if (Installed(store, revision)) return store;

        var install = await BoundedProcess.RunAsync(driver, [Node(driver), Path.Combine(driver, "package", "cli.js"), "install", Shell],
            BoundedProcess.DefaultMaxOutputBytes, ct, variables: new Dictionary<string, string>
            {
                [PathVariable] = store,
                [SkipCollectionVariable] = "1",
            });
        return install.ExitCode != 0
            ? throw new CheckToolMissingException($"installing {Shell} {revision} into {store} failed, {install.Cited("playwright-install")}")
            : Installed(store, revision) ? store
            : throw new CheckToolMissingException($"installing {Shell} {revision} exited 0 but {store} holds no whole one");
    }

    private static string EngineShellRevision(string driver)
    {
        var path = Path.Combine(driver, "package", "browsers.json");
        if (!File.Exists(path)) throw new CheckToolMissingException($"the engine's Playwright driver is not beside it ({path} is not there)");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("browsers").EnumerateArray()
            .Where(b => b.GetProperty("name").GetString() == Shell)
            .Select(b => b.GetProperty("revision").GetString()).FirstOrDefault() is { Length: > 0 } revision
            ? revision
            : throw new CheckUnreadableException($"{path} names no {Shell} revision");
    }

    // The node Playwright bundles for this platform, by its own directory names.
    private static string Node(string driver)
    {
        var arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        return OperatingSystem.IsWindows() ? Path.Combine(driver, "node", $"win32_{arch}", "node.exe")
            : Path.Combine(driver, "node", $"{(OperatingSystem.IsMacOS() ? "darwin" : "linux")}-{arch}", "node");
    }
}
