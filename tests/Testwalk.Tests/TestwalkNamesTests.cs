using Testwalk.Engine;

namespace Testwalk.Tests;

/// <summary>
/// testwalk's own names (TESTWALK_*, ~/.config/testwalk, ~/.local/state/testwalk, testwalk-test-*), with the names it
/// was born with (WORKTRACK_*, worktrack2) kept working as aliases while callers and fleets still use them.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class TestwalkNamesRunTests
{
    private const string EnvTier = """
        tier "env" {
          run "sh" "-c" "test -n \"$TESTWALK_TEST_RUN\" && test \"$TESTWALK_TEST_RUN\" = \"$WORKTRACK_TEST_RUN\" && test \"$TESTWALK_TEST_TIER\" = env && test \"$WORKTRACK_TEST_TIER\" = env || { env | grep _TEST_; exit 1; }"
          reports "none"
        }
        """;

    // A tier's process gets the env contract under both names: adapters written for either read theirs.
    [Fact]
    public async Task A_tier_gets_the_env_contract_as_TESTWALK_and_as_WORKTRACK()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", EnvTier);

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 0, run.ToString());
    }

    [Theory]
    [InlineData("TESTWALK_TEST_REPORTS")]
    [InlineData("WORKTRACK_TEST_REPORTS")]
    public async Task A_caller_s_reports_directory_is_read_under_either_name(string variable)
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", "tier \"models\" {\n  statewalk \"check\" \"lamp.kdl\"\n}\n" + SampleGround.DrivenElsewhere("lamp.kdl"));
        var caller = Path.Combine(sample.Home, "caller");

        var run = await sample.RunAsync([], new() { [variable] = caller });

        Assert.True(run.Exit == 0, run.ToString());
        Assert.NotEmpty(Directory.EnumerateFiles(caller, "models-*.xml"));
    }

    // The fleet's ledgers sit under worktrack2's state directory: a reap still finds them there.
    [Fact]
    public async Task Reap_reads_the_ledgers_under_both_state_directories()
    {
        using var sample = new SampleGround("models");
        var legacy = Path.Combine(sample.Home, ".local", "state", "worktrack2", "test-runs");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "01legacyrun.json"), "not a ledger");

        var run = await sample.RunAsync(["reap"]);

        Assert.Contains(run.Lines, l => l.Contains(legacy) && l.Contains("01legacyrun"));
    }
}

[Trait("Tier", "Unit")]
public sealed class TestwalkNamesTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("testwalk-names-");

    public void Dispose() => _home.Delete(recursive: true);

    [Fact]
    public void The_services_file_is_testwalk_s_on_a_new_host_and_the_fleet_s_worktrack2_one_where_that_is_all_there_is()
    {
        Assert.Equal(Path.Combine(_home.FullName, ".config", "testwalk", "test-services.kdl"), HostServicesFile.PathUnder(_home.FullName));
        var legacy = Path.Combine(_home.FullName, ".config", "worktrack2", "test-services.kdl");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllText(legacy, "");
        Assert.Equal(legacy, HostServicesFile.PathUnder(_home.FullName));
    }

    [Fact]
    public void New_host_services_and_ledgers_get_testwalk_names()
    {
        Assert.Equal("testwalk-test-", ServicesCommand.DefaultPrefix);
        Assert.Equal(Path.Combine(_home.FullName, ".local", "state", "testwalk", "test-runs"), RunLedger.DirectoryUnder(_home.FullName));
        Assert.Equal("TESTWALK_TEST_RUN", RunLedger.RunVariable);
    }

    [Fact]
    public void Init_writes_the_testwalk_named_adapter_and_a_worktrack_named_copy_stays_current()
    {
        var repo = Path.Combine(_home.FullName, "repo");
        Directory.CreateDirectory(repo);
        File.WriteAllText(Path.Combine(repo, "global.json"), "{}");

        TestAdapters.Init(repo, "ts", TestAdapters.Version);
        Assert.True(File.Exists(Path.Combine(repo, "tests", "testwalk-testing", "index.ts")));
        Assert.DoesNotContain("WORKTRACK_", File.ReadAllText(Path.Combine(repo, "tests", "testwalk-testing", "index.ts")));

        // A copy an earlier testwalk wrote, under the old name, is still this runner's.
        using var stream = typeof(TestAdapters).Assembly.GetManifestResourceStream("Testwalk.Engine.Adapters/legacy-ts/index.ts")!;
        var legacy = Path.Combine(repo, "tests", "worktrack-testing", "index.ts");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllText(legacy, TestAdapters.Render(new StreamReader(stream).ReadToEnd(), "0.2.2"));
        Assert.Null(TestAdapters.Stale(repo));

        // One from other content (its first line names another hash) is stale, and the message says where init writes now.
        File.WriteAllText(legacy, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(legacy), "[0-9a-f]{64}", new string('0', 64)));
        Assert.Contains("worktrack-testing", TestAdapters.Stale(repo));
    }
}
