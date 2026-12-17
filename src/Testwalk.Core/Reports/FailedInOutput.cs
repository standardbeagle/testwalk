using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace Testwalk.Reports;

/// <summary>
/// The tests a run's console text names as failed, for when its reports could not be read. Never a
/// verdict and never a count: the run's exit is the verdict, and these names are only what a later
/// turn is told to look at, so it need not run the suite again to learn which tests failed. A gate
/// that decides on names (a land's red gate measured against the change's selection) reads the
/// reports' names alone (<see cref="TestRunOutput.FailedTests"/>), never these.
/// <para>The one reader of runner console formats, beside <see cref="TestReports"/>, the one reader
/// of their report formats. It knows the runners the adapters and the test plan's reports serve
/// (xUnit and vstest under <c>dotnet test</c>; Vitest, Playwright and <c>node --test</c>), each line
/// shape tagged with its runner; a runner it does not know names nothing here, and the finding
/// still quotes the end of the output.</para>
/// </summary>
public static partial class FailedInOutput
{
    /// <summary>The most names read; past it the output the finding quotes says the rest.</summary>
    public const int MaxNames = 50;

    /// <summary>The failed tests <paramref name="printed"/> names, in the order it names them, each once; empty when it names none a known runner prints.</summary>
    public static ImmutableArray<string> Names(string printed)
    {
        var names = new List<string>();
        foreach (var raw in ReportXml.Clean(printed).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            foreach (var shape in Shapes)
            {
                if (shape.Match(line) is not { Success: true } m) continue;
                var name = m.Groups["name"].Value.Trim();
                if (name.Length > 0 && !names.Contains(name)) names.Add(name);
                break;
            }
            if (names.Count == MaxNames) break;
        }
        return [.. names];
    }

    private static readonly Regex[] Shapes =
    [
        // TAP (node --test's tap reporter, and any TAP producer): "not ok 3 - name", a TODO or SKIP directive aside.
        TapNotOk(),
        // node --test's spec reporter: "✖ name (1.2ms)"; its "✖ failing tests:" heading names no test.
        NodeSpec(),
        // Playwright's list and line reporters: "  1) [chromium] › e2e/a.spec.ts:12:5 › suite › title ───".
        Playwright(),
        // Vitest: " FAIL  tests/a.test.ts > suite > name" and " × name 12ms".
        VitestFail(),
        VitestCross(),
        // xUnit's console runner (v2 and v3): "    Ns.Class.Method [FAIL]", or "[FAIL] Ns.Class.Method".
        XunitFail(),
        XunitFailFirst(),
        // vstest's console logger under dotnet test: "  Failed Ns.Class.Method [12 ms]".
        VstestFailed(),
    ];

    [GeneratedRegex(@"^\s*not ok \d+ - (?!.*\s#\s*(?i:TODO|SKIP)\b)(?<name>.+?)\s*$")]
    private static partial Regex TapNotOk();

    [GeneratedRegex(@"^\s*✖ (?!failing tests:)(?<name>.+?)(?: \([\d.]+m?s\))?$")]
    private static partial Regex NodeSpec();

    [GeneratedRegex(@"^\s*\d+\) (?<name>(?:\[[^\]]+\] › )?\S+:\d+:\d+ › .+?)\s*─*$")]
    private static partial Regex Playwright();

    [GeneratedRegex(@"^\s*FAIL\s+(?<name>\S+ > .+?)(?: \[.*\])?$")]
    private static partial Regex VitestFail();

    [GeneratedRegex(@"^\s*× (?<name>.+?)(?: \d+m?s)?$")]
    private static partial Regex VitestCross();

    [GeneratedRegex(@"^\s*(?:\[xUnit\.net [^\]]*\]\s*)?(?<name>\S.*?) \[FAIL\]$")]
    private static partial Regex XunitFail();

    [GeneratedRegex(@"^\s*\[FAIL\] (?<name>.+)$")]
    private static partial Regex XunitFailFirst();

    [GeneratedRegex(@"^\s*Failed (?<name>\S.*?) \[[<\d.,\s]+m?s\]$")]
    private static partial Regex VstestFailed();
}
