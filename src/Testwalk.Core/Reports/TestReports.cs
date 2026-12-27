using System.Collections.Immutable;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Testwalk.Config;

namespace Testwalk.Reports;

/// <summary>What became of one test: it passed, failed (or errored, timed out, aborted), or did not run.</summary>
public enum TestOutcome { Passed, Failed, Skipped }

/// <summary>
/// One test as a report records it: its name (TRX's <c>testName</c>; JUnit's class and name), the
/// name the running test knows itself by (<see cref="CaseName"/>), what became of it, how long it
/// took, null when the report gives no duration, and the report file it is in.
/// </summary>
/// <param name="CaseName">
/// The name a route record's <c>test</c> carries: TRX's <c>testName</c> (xUnit v3's
/// <c>TestDisplayName</c>), or JUnit's <c>name</c> without its <c>classname</c> (Vitest's
/// <c>currentTestName</c>, Playwright's title path less the file). Compared exactly.
/// </param>
public sealed record TestCaseResult(string Name, string CaseName, TestOutcome Outcome, TimeSpan? Duration, string File)
{
    /// <summary>What the report says of a failure (JUnit's failure message, TRX's error message); null when it says nothing.</summary>
    public string? Message { get; init; }

    /// <summary>What a failure's report says past its message: TRX's stack trace, the body of JUnit's failure; null for none.</summary>
    public string? Trace { get; init; }

    /// <summary>The source file the report itself puts the test in (JUnit's <c>file</c>, on the testcase or its failure), as written; null when it names none.</summary>
    public string? SourceFile { get; init; }

    /// <summary>The line in <see cref="SourceFile"/> the report itself gives, null when it gives none.</summary>
    public int? SourceLine { get; init; }
}

/// <summary>
/// The one reader of test reports: every test each report file of a format in a directory records.
/// Counting the tests that ran, naming the ones that failed, and measuring a tier's rate all read
/// this, so a report means the same thing to each of them. Each file is cleaned of what XML 1.0
/// forbids before it is parsed (<see cref="ReportXml"/>: a coloured diff in a failure message once
/// made a red suite's report unparseable). A report that still cannot be read is
/// <see cref="TestReportUnreadableException"/>: an answer guessed from a broken report is no answer,
/// and the reader decides on the run's exit instead.
/// </summary>
public static class TestReports
{
    /// <summary>The file pattern a format's reports are found by, at the top of a reports directory.</summary>
    public static string Pattern(TestReport format) => format switch
    {
        TestReport.Trx => "*.trx",
        TestReport.Junit => "*.xml",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "a format that leaves no report has no files"),
    };

    /// <summary>Every test the <paramref name="format"/> reports at the top of <paramref name="directory"/> record, file by file in name order.</summary>
    public static ImmutableArray<TestCaseResult> Read(TestReport format, string directory)
    {
        Func<XDocument, string, IEnumerable<TestCaseResult>> read = format switch
        {
            TestReport.Trx => TrxCases,
            TestReport.Junit => JunitCases,
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "a format that leaves no report records no test"),
        };
        var cases = ImmutableArray.CreateBuilder<TestCaseResult>();
        foreach (var path in Directory.GetFiles(directory, Pattern(format), SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal))
        {
            var file = Path.GetFileName(path);
            // Vitest opens its JUnit file as it starts and writes it only once tests ran, so a run
            // that found no test file leaves it empty (2.1.9). An empty JUnit file records no test;
            // whether that run passed is its exit's to say, and a crash before any test exits
            // non-zero. vstest writes a TRX whole when the run ends, so an empty one was never written.
            if (format == TestReport.Junit && new FileInfo(path).Length == 0) continue;
            XDocument report;
            try
            {
                report = ReportXml.Load(path);
            }
            catch (XmlException e)
            {
                throw new TestReportUnreadableException($"the test report {file} is not XML, even with what XML 1.0 forbids taken out: {e.Message}");
            }
            cases.AddRange(read(report, file));
        }
        return cases.ToImmutable();
    }

    // vstest's TRX: <Results><UnitTestResult testName="Ns.Class.Method" outcome="Passed" duration="00:00:00.0012345"/>.
    // Only the top-level results count: a data-driven parent nests its rows under <InnerResults>,
    // and its own outcome already says whether any row failed. A report with no <Counters> was
    // never finished (the run died while writing it), so its results are not the run's.
    private static IEnumerable<TestCaseResult> TrxCases(XDocument report, string file)
    {
        if (!report.Descendants().Any(e => e.Name.LocalName == "Counters"))
            throw new TestReportUnreadableException($"the TRX report {file} has no Counters: the run never finished writing it");
        foreach (var result in report.Descendants().Where(e => e.Name.LocalName == "UnitTestResult" && e.Parent?.Name.LocalName == "Results"))
        {
            var name = result.Attribute("testName")?.Value;
            if (string.IsNullOrEmpty(name)) throw new TestReportUnreadableException($"the TRX report {file} has a UnitTestResult with no testName");
            var outcome = TrxOutcome(result.Attribute("outcome")?.Value, file, name);
            TimeSpan? duration = null;
            if (result.Attribute("duration")?.Value is { } text)
                duration = TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var span) && span >= TimeSpan.Zero
                    ? span
                    : throw new TestReportUnreadableException($"the TRX report {file} gives {name} the duration '{text}', not a time span");
            string? ErrorInfo(string part) => Text(result.Descendants().FirstOrDefault(e => e.Name.LocalName == part && e.Parent?.Name.LocalName == "ErrorInfo")?.Value);
            yield return new TestCaseResult(name, name, outcome, duration, file) { Message = ErrorInfo("Message"), Trace = ErrorInfo("StackTrace") };
        }
    }

    // vstest's TestOutcome names; one this table does not know is not guessed at.
    private static TestOutcome TrxOutcome(string? outcome, string file, string name) => outcome switch
    {
        "Passed" or "PassedButRunAborted" or "Warning" or "Completed" => TestOutcome.Passed,
        "Failed" or "Error" or "Timeout" or "Aborted" or "Disconnected" => TestOutcome.Failed,
        "NotExecuted" or "NotRunnable" or "Inconclusive" or "Pending" or "InProgress" => TestOutcome.Skipped,
        _ => throw new TestReportUnreadableException($"the TRX report {file} gives {name} the outcome '{outcome}', which is not a vstest outcome"),
    };

    // JUnit XML: one <testcase> per test, its name the class's, if any, and the test's; a <failure>
    // or <error> child failed it, a <skipped> child says it did not run; time="0.012" is seconds.
    // node --test also writes, for a test file none of whose tests ran (a name filter skipped them
    // all), one passing <testcase> named for the file itself, which is not a test (FileLevel).
    private static IEnumerable<TestCaseResult> JunitCases(XDocument report, string file)
    {
        if (report.Root?.Name.LocalName is not ("testsuites" or "testsuite"))
            throw new TestReportUnreadableException($"the JUnit report {file} is rooted at <{report.Root?.Name.LocalName}>, not <testsuites> or <testsuite>");
        foreach (var testcase in report.Descendants().Where(e => e.Name.LocalName == "testcase" && !FileLevel(e)))
        {
            var (name, className) = (testcase.Attribute("name")?.Value, testcase.Attribute("classname")?.Value);
            if (string.IsNullOrEmpty(name)) throw new TestReportUnreadableException($"the JUnit report {file} has a testcase with no name");
            var fullName = string.IsNullOrEmpty(className) ? name : $"{className}.{name}";
            var children = testcase.Elements().Select(c => c.Name.LocalName).ToArray();
            var outcome = children.Any(c => c is "failure" or "error") ? TestOutcome.Failed
                : children.Contains("skipped") ? TestOutcome.Skipped
                : TestOutcome.Passed;
            TimeSpan? duration = null;
            if (testcase.Attribute("time")?.Value is { } text)
                duration = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0 && double.IsFinite(seconds)
                    ? TimeSpan.FromTicks((long)(seconds * TimeSpan.TicksPerSecond))
                    : throw new TestReportUnreadableException($"the JUnit report {file} gives {fullName} the time '{text}', not a number of seconds");
            var failure = testcase.Elements().FirstOrDefault(c => c.Name.LocalName is "failure" or "error");
            var skipped = testcase.Elements().FirstOrDefault(c => c.Name.LocalName == "skipped");
            // The failure's own place when it gives one (pytest's, node --test's), else its test's.
            var placed = failure?.Attribute("file") is not null ? failure : testcase;
            yield return new TestCaseResult(fullName, name, outcome, duration, file)
            {
                Message = Text((failure ?? skipped)?.Attribute("message")?.Value),
                Trace = Text(failure?.Value),
                SourceFile = Text(placed.Attribute("file")?.Value),
                SourceLine = int.TryParse(placed.Attribute("line")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var line) && line > 0 ? line : null,
            };
        }
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Whether a testcase stands for a test file that ran no test rather than for a test: it
    /// carries no result (no failure, error or skip; a file that did not load fails) and its name
    /// is the path of its own file, whole or as the command line named it (a suffix of the file's
    /// path on a <c>/</c>). A testcase with no <c>file</c> cannot be told from a test and counts.
    /// </summary>
    private static bool FileLevel(XElement testcase)
    {
        if (testcase.Elements().Any(c => c.Name.LocalName is "failure" or "error" or "skipped")) return false;
        if (testcase.Attribute("file")?.Value is not { Length: > 0 } path || testcase.Attribute("name")?.Value is not { Length: > 0 } name) return false;
        path = path.Replace('\\', '/');
        name = name.Replace('\\', '/');
        return path == name || path.EndsWith("/" + name.TrimStart('.', '/'), StringComparison.Ordinal);
    }
}
