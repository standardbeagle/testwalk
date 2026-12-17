using Testwalk.Engine;

namespace Testwalk.Tests;

[Trait("Tier", "Unit")]
public sealed class TierCommandTests
{
    private static readonly Dictionary<string, string> Values = new() { ["reports"] = "/tmp/r" };

    private static TestTier Tier(string body) =>
        TestPlanFile.Read($"tier \"unit\" {{\n  run \"runner\" \"--out={{reports}}/a.xml\"\n  reports \"junit\"\n{body}}}\n").Tiers.Single();

    [Fact]
    public void With_no_selection_the_run_is_expanded_and_the_select_is_not_appended()
    {
        var (argv, selection) = TierCommand.Expand(Tier("  select \"--filter\" \"{select}\"\n"), Values, []);

        Assert.Equal<string>(["runner", "--out=/tmp/r/a.xml"], argv);
        Assert.Equal(TierSelection.None, selection);
    }

    // A runner that reads one filter expression gets the items joined into it once.
    [Fact]
    public void With_select_join_the_items_are_joined_into_one_select()
    {
        var (argv, selection) = TierCommand.Expand(Tier("  select \"--filter\" \"{select}\"\n  select-join \"|\"\n"), Values, ["A", "B"]);

        Assert.Equal<string>(["runner", "--out=/tmp/r/a.xml", "--filter", "A|B"], argv);
        Assert.Equal(TierSelection.Selected, selection);
    }

    // A runner that takes one flag per test (xUnit v3's --filter-method) gets the flag repeated.
    [Fact]
    public void Without_select_join_the_select_is_repeated_for_each_item()
    {
        var (argv, _) = TierCommand.Expand(Tier("  select \"--filter-method\" \"{select}\"\n"), Values, ["A", "B"]);

        Assert.Equal<string>(["runner", "--out=/tmp/r/a.xml", "--filter-method", "A", "--filter-method", "B"], argv);
    }

    // A runner that takes test files as arguments gets each item as one.
    [Fact]
    public void A_bare_select_gives_each_item_as_its_own_argument()
    {
        var (argv, _) = TierCommand.Expand(Tier("  select \"{select}\"\n"), Values, ["a.test.ts", "b.test.ts"]);

        Assert.Equal<string>(["runner", "--out=/tmp/r/a.xml", "a.test.ts", "b.test.ts"], argv);
    }

    [Fact]
    public void A_tier_that_declares_no_select_runs_whole_for_a_selection()
    {
        var (argv, selection) = TierCommand.Expand(Tier(""), Values, ["A"]);

        Assert.Equal<string>(["runner", "--out=/tmp/r/a.xml"], argv);
        Assert.Equal(TierSelection.Whole, selection);
    }
}
