using Testwalk.Drivers.Builtin;

namespace Testwalk.Tests;

/// <summary>
/// A driver run names its tests in one argument (ctest's <c>-R</c>, gtest's <c>--gtest_filter</c>); past Linux's
/// MAX_ARG_STRLEN the tool does not start ("Argument list too long", lci-cpp's 2,932 CTest names). Runs are cut so
/// each argument fits.
/// </summary>
[Trait("Tier", "Unit")]
public sealed class ArgumentChunkTests
{
    [Fact]
    public void Thousands_of_names_are_cut_into_runs_that_each_fit_one_argument_in_order()
    {
        var names = Enumerable.Range(0, 3000).Select(i => $"Suite{i}/NameSplitterTest.SplitsCorrectly/{i}").ToArray();

        var chunks = ToolProcess.Chunks(names, n => n.Length + 1).ToArray();

        Assert.True(chunks.Length > 1);
        Assert.All(chunks, c => Assert.True(c.Sum(n => n.Length + 1) <= ToolProcess.ArgumentBudget));
        Assert.Equal(names, chunks.SelectMany(c => c));
    }

    [Fact]
    public void A_name_over_the_budget_runs_alone_and_few_names_are_one_run()
    {
        var huge = new string('x', ToolProcess.ArgumentBudget + 1);

        Assert.Equal([["a"], [huge], ["b"]], ToolProcess.Chunks(["a", huge, "b"], n => n.Length).Select(c => c.ToArray()));
        Assert.Single(ToolProcess.Chunks(["a", "b", "c"], n => n.Length));
        Assert.Empty(ToolProcess.Chunks([], n => n.Length));
    }
}
