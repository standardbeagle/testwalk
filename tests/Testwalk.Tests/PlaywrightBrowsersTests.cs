using Testwalk.Reports;
using Testwalk.Engine;

namespace Testwalk.Tests;

/// <summary>
/// A Playwright tier's browser, end to end through the CLI. The project's own
/// <c>e2e/node_modules/.bin/playwright</c> is a fake that records each install and, unless told
/// otherwise, writes the shell's install marker into the store it was given.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class PlaywrightBrowsersTests
{
    private const string Revision = "1200";

    private const string Installs = """
        #!/bin/sh
        echo "$* gc=$PLAYWRIGHT_SKIP_BROWSER_GC store=$PLAYWRIGHT_BROWSERS_PATH" >> installs.txt
        mkdir -p "$PLAYWRIGHT_BROWSERS_PATH/chromium_headless_shell-1200"
        touch "$PLAYWRIGHT_BROWSERS_PATH/chromium_headless_shell-1200/INSTALLATION_COMPLETE"
        """;

    private static RunnerGround Ground(string installer = Installs, string pinned = "1.60.0", string installed = "1.60.0", string package = "@playwright/test")
    {
        var ground = RunnerGround.Create(RunnerGround.Tier("unit")
            + RunnerGround.Tier("e2e", "  playwright \"e2e\"\n")
            + RunnerGround.Tier("smoke", "  playwright \"e2e\"\n"));
        foreach (var tier in new[] { "unit", "e2e", "smoke" })
        {
            ground.Cases(tier, "a passed 0.01");
            ground.Write($"then-{tier}.sh", $"echo \"$PLAYWRIGHT_BROWSERS_PATH\" > browsers-{tier}.txt\n");
        }
        Directory.CreateDirectory(Path.Combine(ground.Repo, "e2e", "node_modules", ".bin"));
        Directory.CreateDirectory(Path.Combine(ground.Repo, "e2e", "node_modules", "playwright-core"));
        ground.Write("e2e/package.json", """{"devDependencies":{"PACKAGE":"^1.60.0"}}""".Replace("PACKAGE", package, StringComparison.Ordinal));
        ground.Write("e2e/package-lock.json", """{"packages":{"node_modules/PACKAGE":{"version":"PIN"}}}"""
            .Replace("PACKAGE", package, StringComparison.Ordinal).Replace("PIN", pinned, StringComparison.Ordinal));
        ground.Write("e2e/node_modules/playwright-core/package.json", $$"""{"version":"{{installed}}"}""");
        ground.Write("e2e/node_modules/playwright-core/browsers.json",
            $$"""{"browsers":[{"name":"chromium","revision":"1199"},{"name":"chromium-headless-shell","revision":"{{Revision}}"}]}""");
        ground.Write("e2e/node_modules/.bin/playwright", installer);
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("the fake installer is a POSIX shell script");
        File.SetUnixFileMode(Path.Combine(ground.Repo, "e2e/node_modules/.bin/playwright"),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return ground;
    }

    private static string Store(RunnerGround ground) => BrowserStore.StoreUnder(ground.Home);

    // Two tiers name one project: one install, collection off, and every tier, Playwright or not, sees the store.
    [Fact]
    public async Task A_missing_shell_is_installed_once_before_the_first_tier_that_names_it_and_every_tier_sees_the_store()
    {
        using var ground = Ground();

        var output = await ground.Run();

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal($"install chromium-headless-shell gc=1 store={Store(ground)}", Assert.Single(ground.Read("installs.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries)));
        Assert.Contains($"browsers  chromium-headless-shell {Revision} (playwright 1.60.0) installed", output.Stderr);
        foreach (var tier in new[] { "unit", "e2e", "smoke" })
            Assert.Equal(Store(ground), ground.Read($"browsers-{tier}.txt").Trim());

        var again = await ground.Run();

        Assert.True(again.Exit == 0, again.ToString());
        Assert.Contains($"browsers  chromium-headless-shell {Revision} (playwright 1.60.0) present", again.Stderr);
        Assert.Single(ground.Read("installs.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    // A project that drives browsers with the playwright library (a node harness) rather than the test runner pins it
    // the same way and installs through the same binary.
    [Fact]
    public async Task A_project_on_the_playwright_library_is_pinned_by_it()
    {
        using var ground = Ground(package: "playwright");

        var output = await ground.Run();

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Contains($"browsers  chromium-headless-shell {Revision} (playwright 1.60.0) installed", output.Stderr);
    }

    [Theory]
    [InlineData("#!/bin/sh\necho 'no route to cdn.playwright.dev' >&2\nexit 1\n", "'e2e/node_modules/.bin/playwright install chromium-headless-shell' failed")]
    [InlineData("#!/bin/sh\nexit 0\n", "'e2e/node_modules/.bin/playwright install chromium-headless-shell' exited 0 but")]
    public async Task An_install_that_leaves_no_whole_shell_is_missing_naming_the_command_and_no_playwright_tier_runs(string installer, string reason)
    {
        using var ground = Ground(installer);

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Missing, output.Exit);
        Assert.Contains(reason, output.Json.GetProperty("reason").GetString());
        Assert.True(ground.Exists("browsers-unit.txt"), "the tier before the first Playwright tier did not run");
        Assert.False(ground.Exists("argv-e2e.txt"), "a Playwright tier ran with no browser");
    }

    [Fact]
    public async Task Dependencies_of_another_version_than_the_pin_are_missing_and_nothing_is_installed()
    {
        using var ground = Ground(installed: "1.59.0");

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Missing, output.Exit);
        Assert.Contains("e2e pins Playwright 1.60.0 but its node_modules holds playwright-core 1.59.0; install the project's dependencies (npm ci --prefix e2e)",
            output.Json.GetProperty("reason").GetString());
        Assert.False(ground.Exists("installs.txt"));
    }

    // With no lockfile only an exact version pins; a range resolves to whatever the registry has.
    [Fact]
    public async Task Without_a_lockfile_a_range_pins_nothing_and_an_exact_version_does()
    {
        using var ground = Ground();
        File.Delete(Path.Combine(ground.Repo, "e2e", "package-lock.json"));

        var unpinned = await ground.Run();

        Assert.Equal(CheckExitCodes.Unreadable, unpinned.Exit);
        Assert.Contains("e2e pins no @playwright/test or playwright version", unpinned.Json.GetProperty("reason").GetString());

        ground.Write("e2e/package.json", """{"devDependencies":{"@playwright/test":"1.60.0"}}""");
        var pinned = await ground.Run();

        Assert.True(pinned.Exit == 0, pinned.ToString());
    }
}
