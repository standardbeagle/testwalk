using System.Collections.Immutable;
using System.Text.Json.Nodes;

namespace Testwalk.Reports;

/// <summary>One thing a check found: where, what is wrong, and what to do about it.</summary>
public sealed record Finding(string Path, string Message, string Fix);

/// <summary>
/// The one shape every check answers with. <see cref="Pass"/> may still disclose findings that
/// did not refuse (a scope widening the reviewer judges); <see cref="Fail"/> refuses with at least
/// one finding; <see cref="Unreadable"/> says the check could not be answered (git failed, a tool
/// is missing), which is never a pass and never blamed on the change; <see cref="Vacuous"/> says
/// there was nothing to judge (no commit carries the task's trailer), which is never a pass either.
/// </summary>
public abstract record CheckResult
{
    private CheckResult() { }

    /// <summary>
    /// Files the check kept in the repository for a person or a later step to look at (a visual
    /// check's screenshots), as paths from the repository's root. They lie where the repository
    /// ignores, so keeping them never dirties the tree.
    /// </summary>
    public ImmutableArray<string> Kept { get; init; } = [];

    /// <summary>
    /// Findings the check measured that were already there on the integration tip, so the change is
    /// not charged with them: listed for the review, never a reason to fail (the visual check's).
    /// </summary>
    public ImmutableArray<Finding> Preexisting { get; init; } = [];

    /// <summary>
    /// What the check ran and measured, so a reader judges its verdict from the numbers it was given
    /// rather than measuring again: the tests check's command, selection and the runner's summary.
    /// </summary>
    public JsonObject? Measured { get; init; }

    /// <summary>The tests the run counted, in all and per tier (<c>passed</c>, <c>failed</c>, <c>skipped</c>); null for a check that counts none.</summary>
    public JsonObject? Tests { get; init; }

    /// <summary>
    /// The models the run checked, by what they say about the application (<c>driven</c>, <c>undriven</c>, <c>concept</c>, and each in
    /// <c>list</c>); null for a run without any.
    /// </summary>
    public JsonObject? Models { get; init; }

    public sealed record Pass(ImmutableArray<Finding> Disclosed) : CheckResult
    {
        public static Pass Clean { get; } = new(ImmutableArray<Finding>.Empty);
    }

    public sealed record Fail(ImmutableArray<Finding> Findings) : CheckResult;

    public record Unreadable(string Reason) : CheckResult;

    /// <summary>
    /// A test run's reports did not read, and its exit gave no other verdict: it exited 0, so nothing
    /// says its tests ran. Worktrack's own failure to read what a runner wrote, never the change's and
    /// never a pass: <c>environment.report_unreadable</c>, a worktrack fault run again uncounted
    /// (<see cref="Testwalk.Config.FaultKinds.IsWorktrackFault"/>). A run that exited non-zero is a
    /// red suite whatever its reports, and fails with the tests its output names instead
    /// (<see cref="FailedInOutput"/>).
    /// </summary>
    public sealed record ReportUnreadable(string Reason) : Unreadable(Reason);

    public sealed record Vacuous(string Reason) : CheckResult;

    /// <summary>A tool the check needs is not on this host (a browser, a serve command): the host's setup, never the change.</summary>
    public sealed record Missing(string Reason) : CheckResult;

    /// <summary>
    /// The check judged times the host's load stretched, not the change: its findings are times
    /// alone, slow again on a re-measure under a measured load (the test runner's). Never a pass,
    /// and never the change's: the step is retried when the host is quieter.
    /// </summary>
    public sealed record HostBusy(ImmutableArray<Finding> Findings, string Reason) : CheckResult;

    /// <summary>tman stopped a command the check ran (<see cref="Runs.TmanExit"/>): no answer, and the exit is passed on for the judge to read as tman's.</summary>
    public sealed record Stopped(int ExitCode, string Reason) : CheckResult;

    /// <summary>A pass when there is nothing to report, otherwise a fail.</summary>
    public static CheckResult FailingOn(IReadOnlyCollection<Finding> findings) =>
        findings.Count == 0 ? Pass.Clean : new Fail([.. findings]);
}

/// <summary>One exit code of a command and what it means, as <c>worktrack &lt;command&gt; --help</c> prints it.</summary>
public sealed record ExitMeaning(int Code, string Meaning);

/// <summary>The process exit code of `worktrack check`: the step machine reads it as the step's outcome.</summary>
public static class CheckExitCodes
{
    public const int Pass = 0;
    public const int Fail = 1;
    public const int Unreadable = 2;
    public const int Usage = 3;
    public const int Vacuous = 4;
    public const int Missing = 5;
    public const int HostBusy = 6;
    public const int ReportUnreadable = 7;

    /// <summary>What each code means; a code tman passes on (124 timeout, 125 stall, 126 resource cull) is its own.</summary>
    public static IReadOnlyList<ExitMeaning> Meanings { get; } =
    [
        new(Pass, "pass: the result JSON on stdout"),
        new(Fail, "fail: the findings in the result JSON on stdout"),
        new(Unreadable, "unreadable: git or a tool could not answer; never the change's fault"),
        new(Usage, "usage: the command line or the input document is malformed (stderr names the path)"),
        new(Vacuous, "vacuous: nothing was judged, such as no commit carrying the task's trailer; never a pass"),
        new(Missing, "missing: a tool the check needs is not installed on this host"),
        new(HostBusy, "host busy: slow under a measured load; retried when the host is quieter"),
        new(ReportUnreadable, "report unreadable: a test run exited 0 but its reports did not read; the runner's, never the change's, and never a pass"),
        new(124, "tman stopped a command the check ran: timeout"),
        new(125, "tman stopped a command the check ran: stall"),
        new(126, "tman stopped a command the check ran: resource cull"),
    ];

    public static int For(CheckResult result) => result switch
    {
        CheckResult.Pass => Pass,
        CheckResult.Fail => Fail,
        CheckResult.ReportUnreadable => ReportUnreadable,
        CheckResult.Unreadable => Unreadable,
        CheckResult.Vacuous => Vacuous,
        CheckResult.Missing => Missing,
        CheckResult.HostBusy => HostBusy,
        CheckResult.Stopped s => s.ExitCode,
        _ => throw new ArgumentOutOfRangeException(nameof(result), result, "not a check result"),
    };
}

/// <summary>
/// The check could not be answered: git failed, a command is missing, the repository is not what
/// the input says. Thrown from anywhere inside a check and turned into
/// <see cref="CheckResult.Unreadable"/> at the one place checks are run.
/// </summary>
public class CheckUnreadableException(string reason) : Exception(reason);

/// <summary>
/// The worker that holds the task's worktree could not be asked (none linked, the one linked gone mid-ask): the
/// environment's, never the task's. The engine waits out a back-off and asks again rather than judging the step on it.
/// </summary>
public sealed class WorkerUnavailableException(string reason) : CheckUnreadableException(reason);

/// <summary>
/// A test report did not read (<see cref="TestReports"/>): not XML once cleaned, or not the format
/// it claims. Apart from the other unreadables because a reader of a test run decides on the run's
/// exit first: a red suite stays red, and only a run that exited 0 is left with no verdict
/// (<see cref="CheckResult.ReportUnreadable"/>).
/// </summary>
public sealed class TestReportUnreadableException(string reason) : CheckUnreadableException(reason);

/// <summary>A tool the check needs is not installed on this host; turned into <see cref="CheckResult.Missing"/> where checks are run.</summary>
public sealed class CheckToolMissingException(string reason) : Exception(reason);

/// <summary>tman stopped a command the check ran; turned into <see cref="CheckResult.Stopped"/> where checks are run.</summary>
public sealed class CheckStoppedException(int exitCode, string reason) : Exception(reason)
{
    public int ExitCode { get; } = exitCode;
}

/// <summary>The check's input is malformed. Names the JSON path; becomes exit code <see cref="CheckExitCodes.Usage"/>.</summary>
public sealed class CheckInputException(string path, string message) : Exception($"{path}: {message}")
{
    public string Path { get; } = path;

    /// <summary>What is wrong at <see cref="Path"/>, without the path.</summary>
    public string Detail { get; } = message;
}
