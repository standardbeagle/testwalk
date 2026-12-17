using System.Collections.Immutable;
using Testwalk.Config;

namespace Testwalk.Reports;

/// <summary>The names a test run and its caller share (worktrack's tests check reads them too).</summary>
public static class TestRun
{
    /// <summary>The directory a caller hands the run for its tiers' reports, as JUnit.</summary>
    public const string ReportsVariable = "WORKTRACK_TEST_REPORTS";

    /// <summary>The file the run writes to <see cref="ReportsVariable"/> with what it measured and judged.</summary>
    public const string SummaryFile = "summary.json";

    /// <summary>The result the summary names a run whose tiers' reports did not read (<see cref="CheckResult.ReportUnreadable"/>).</summary>
    public const string ReportUnreadableResult = "report_unreadable";

    /// <summary>The result the summary names a run slow only under a measured load.</summary>
    public const string HostBusyResult = "host_busy";

    /// <summary>The tests <paramref name="directory"/>'s reports say failed, summed over every report file of <paramref name="format"/> in it.</summary>
    public static ImmutableArray<string> FailedTests(TestReport format, string directory) =>
        [.. TestReports.Read(format, directory).Where(t => t.Outcome == TestOutcome.Failed).Select(t => t.Name)];

    /// <summary>The tests the reports in <paramref name="directory"/> say ran; skipped tests did not run.</summary>
    public static int TestsRun(TestReport format, string directory) =>
        TestReports.Read(format, directory).Count(t => t.Outcome != TestOutcome.Skipped);
}
