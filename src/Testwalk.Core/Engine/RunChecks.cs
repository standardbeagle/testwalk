using System.Collections.Immutable;
using Testwalk.Notify;
using Testwalk.Reports;

namespace Testwalk.Engine;

/// <summary>
/// One run's checks in BeagleTerm (<see cref="CheckReporter"/>): one for the builds, when there are any, and one per tier,
/// each begun as it starts and ended with its verdict. A setup step that fails (a service, a browser, the server) ends the check of the tier it was for,
/// since that tier is what did not run. Every text told is redacted of the run's secrets.
///
/// <para>A tier's check is ended when the next begins, and the last one's at the run's end, because the run itself may
/// still fail with every tier green (its budget, a leaked credential, a survivor of its teardown): the last check
/// then carries that, so a red run never reads as green.</para>
/// </summary>
public sealed class RunChecks(CheckReporter reporter, RunLedger ledger, CredentialScan scan, string repo, ImmutableArray<string> selection, Reach? reach = null)
{
    private readonly SourceLocations _places = new(repo);
    private readonly HashSet<Finding> _told = [];
    private OpenCheck? _builds;
    private (TestTier Tier, OpenCheck Check)? _tier;
    private (TierVerdict Verdict, CheckResult? Setup)? _ended;

    public void BuildsStarted() => _builds = reporter.Begin(new CheckStart("build", "testwalk build", "testwalk"), ledger.CheckOpened);

    /// <summary>The builds ended with <paramref name="result"/>, having printed <paramref name="printed"/>.</summary>
    public void BuildsEnded(CheckResult result, string printed)
    {
        if (_builds is not { } check) return;
        _builds = null;
        var lines = Compiler(printed, passed: result is CheckResult.Pass);
        // The compiler's own errors say what the build's finding would only quote.
        var findings = lines.Any(l => l.Severity == "error") ? [] : Findings(result, []);
        reporter.End(check, new CheckEnd(result is CheckResult.Pass, CheckExitCodes.For(result), 0, 0, 0, [.. findings, .. lines], []), ledger.CheckClosed);
    }

    /// <summary><paramref name="tier"/> is next, its setup included; the tier before it is told.</summary>
    public void TierStarted(TestTier tier)
    {
        if (_tier is { } current && current.Tier == tier) return;
        TellTier([], null);
        var command = Drivers.Shell.Join(["testwalk", .. reach?.Argv ?? [], "--tier", tier.Name, .. selection.IsEmpty ? [] : (string[])["--select", .. selection]]);
        _tier = (tier, reporter.Begin(new CheckStart("test", $"testwalk {tier.Name}", scan.Redact(command)), ledger.CheckOpened));
    }

    /// <summary>The tier under way ended; <paramref name="setup"/> is what broke under it, if anything did (the server it needed).</summary>
    public void TierEnded(TierVerdict verdict, CheckResult? setup = null) => _ended = (verdict, setup);

    /// <summary>The tier under way never ran: <paramref name="result"/> is the setup step that failed.</summary>
    public void SetupFailed(CheckResult result)
    {
        if (_tier is not { } current) return;
        TierEnded(new TierVerdict(current.Tier, TierSelection.None, new TierMeasure(0, 0, 0, TimeSpan.Zero, null, TimeSpan.Zero), result));
    }

    /// <summary>The run ended with <paramref name="result"/>, or was <paramref name="interrupted"/>: the last tier is told, with what only the run found.</summary>
    public void RunEnded(CheckResult result, bool interrupted)
    {
        if (interrupted) TellTier([], null);
        else TellTier(result is CheckResult.Fail fail ? fail.Findings : [], result);
    }

    private void TellTier(ImmutableArray<Finding> runFindings, CheckResult? run)
    {
        if (_tier is not { } current || _ended is not var (verdict, setup)) return;
        (_tier, _ended) = (null, null);
        var result = setup is not null && verdict.Result is CheckResult.Pass ? setup : verdict.Result;
        var failures = verdict.Failures;
        var diagnostics = new List<CheckDiagnostic>(Findings(verdict.Result, failures));
        if (setup is not null) diagnostics.AddRange(Findings(setup, []));
        // What no tier found: the run's own findings, or an answer (a selection that ran nothing) that no tier gave.
        CheckDiagnostic[] own = [.. runFindings.Where(f => !_told.Contains(f)).Select(f => Diagnostic(f, "error"))];
        diagnostics.AddRange(own);
        if (result is CheckResult.Pass && run is not (null or CheckResult.Pass))
        {
            result = run;
            if (own.Length == 0) diagnostics.AddRange(Findings(run, []));
        }
        // No test to blame: the command's own errors, if it printed any, say where.
        if (failures.IsEmpty && result is CheckResult.Fail fail) diagnostics.AddRange(Compiler(string.Join('\n', fail.Findings.Select(f => f.Message))));
        diagnostics.AddRange(verdict.Warnings.Select(w => new CheckDiagnostic("warning", scan.Redact(w))));
        diagnostics.AddRange(verdict.Disclosed.Select(f => Diagnostic(f, "info")));

        var m = verdict.Measure;
        reporter.End(current.Check, new CheckEnd(result is CheckResult.Pass, CheckExitCodes.For(result), m.Ran - m.Failed, Math.Max(m.Failed, failures.Length), m.Skipped,
            [.. diagnostics.Distinct()],
            [.. failures.Take(CheckReporter.MaxFailedTests).Select(t => new CheckFailedTest(scan.Redact(t.Name), t.Message is { } why ? scan.Redact(why) : null, _places.Of(t)))]), ledger.CheckClosed);
    }

    /// <summary>What <paramref name="result"/> says, less the findings that only name one of <paramref name="failures"/>.</summary>
    private IEnumerable<CheckDiagnostic> Findings(CheckResult result, ImmutableArray<TestCaseResult> failures)
    {
        var findings = result switch
        {
            CheckResult.Fail f => f.Findings,
            CheckResult.HostBusy b => b.Findings,
            _ => [],
        };
        foreach (var finding in findings) _told.Add(finding with { Message = scan.Redact(finding.Message), Fix = scan.Redact(finding.Fix) });
        var reason = result switch
        {
            CheckResult.Unreadable u => u.Reason,
            CheckResult.Vacuous v => v.Reason,
            CheckResult.Missing m => m.Reason,
            CheckResult.Stopped s => s.Reason,
            _ => null,
        };
        if (reason is not null) return [new CheckDiagnostic("error", scan.Redact(reason))];
        var names = failures.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        return [.. findings.Where(f => !NamesTest(f, names)).Select(f => Diagnostic(f, "error"))];
    }

    // A failed test's finding reads "<name> failed", then why (TierJudge, TestRunner.Unparsed).
    private static bool NamesTest(Finding finding, HashSet<string> names)
    {
        for (var at = finding.Message.IndexOf(" failed", StringComparison.Ordinal); at >= 0; at = finding.Message.IndexOf(" failed", at + 1, StringComparison.Ordinal))
            if (names.Contains(finding.Message[..at])) return true;
        return false;
    }

    private CheckDiagnostic Diagnostic(Finding finding, string severity) => new(severity, scan.Redact($"{finding.Path}: {finding.Message}"));

    /// <summary>What a compiler said in <paramref name="printed"/>. A command that <paramref name="passed"/> had no error, whatever a line of it looks like, so only its warnings.</summary>
    private ImmutableArray<CheckDiagnostic> Compiler(string printed, bool passed = false) =>
        [.. _places.Compiler(printed, int.MaxValue).Where(l => !passed || !l.Error).Take(CheckReporter.MaxDiagnostics).Select(l =>
            new CheckDiagnostic(l.Error ? "error" : "warning", scan.Redact(l.Message), l.Location, l.Code))];
}
