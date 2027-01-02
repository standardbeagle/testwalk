using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace Testwalk.Reports;

/// <summary>One report of a race detector: what it found, where, and its whole text.</summary>
/// <param name="Name">
/// What the result is called: the kind and the places, in an order of their own (<c>data race at a.go:5 and a.go:6</c>). Which
/// side the detector tells first, the addresses and the thread numbers differ from run to run; this does not.
/// </param>
/// <param name="Message">The same for a reader, with what each side did and in which function.</param>
/// <param name="Report">The report as it was printed.</param>
/// <param name="Functions">Every function its stacks name, from which a driver tells the test it belongs to.</param>
public sealed record RaceReport(string Name, string Message, string Report, ImmutableArray<string> Functions);

/// <summary>
/// The one reader of race detectors' reports in what a program printed: <c>go test -race</c>'s
/// (<c>WARNING: DATA RACE</c>) and ThreadSanitizer's (<c>WARNING: ThreadSanitizer: data race</c>, and its other kinds:
/// a lock-order inversion, a thread leak). The Go, GoogleTest and CTest drivers and <see cref="Engine.TierJudge"/> read
/// races here, so that a race is a failed result with a name wherever it was printed. A detector prints a report when it
/// sees the race, under whichever test prints at that moment: the stacks say whose it is, not the lines around it.
/// </summary>
public static partial class RaceReports
{
    /// <summary>
    /// The reports in <paramref name="printed"/>, in order. One told twice is there once; the same places reached from two tests
    /// are two. A heading with no stack under it is a line somebody printed, not a report.
    /// </summary>
    public static ImmutableArray<RaceReport> Read(string printed)
    {
        if (!Starts(printed)) return [];
        var races = new List<RaceReport>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        List<string>? report = null;
        void End()
        {
            if (report is not null && Parse(report) is var race && race.Functions.Length > 0 && seen.Add($"{race.Name}\n{string.Join('\n', race.Functions.Order(StringComparer.Ordinal))}")) races.Add(race);
            report = null;
        }
        foreach (var raw in printed.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var text = line.Trim();
            // Both close a report with the line of '=' that opened it. One whose program was killed has no end: the next one's start is.
            if (text.StartsWith(GoHead, StringComparison.Ordinal) || text.StartsWith(TsanHead, StringComparison.Ordinal))
            {
                End();
                report = [line];
            }
            else if (Rule().IsMatch(text)) End();
            else report?.Add(line);
        }
        End();
        return [.. races];
    }

    /// <summary>Whether a report begins somewhere in <paramref name="text"/>.</summary>
    public static bool Starts(string text) => text.Contains(GoHead, StringComparison.Ordinal) || text.Contains(TsanHead, StringComparison.Ordinal);

    /// <summary>
    /// Whether <paramref name="line"/> is a line of Go's report or a piece of one. On a busy machine go cuts a report, also within
    /// a line, and prints another test's lines between, so a test can hold any part of it. The line's shape is what
    /// counts, not that it stands within a report: a test's own failure can stand there too.
    /// </summary>
    public static bool IsPieceOfGo(string line) => GoPiece().IsMatch(line);

    private const string GoHead = "WARNING: DATA RACE";
    private const string TsanHead = "WARNING: ThreadSanitizer: ";


    private sealed record Frame(string Function, string? File, string? Line)
    {
        /// <summary>The file's name and line: the folders differ from checkout to checkout, and the report has the whole path.</summary>
        public string Place => File is null ? Function : $"{File[(File.LastIndexOfAny(['/', '\\']) + 1)..]}:{Line}";

        // A race in a map or a string is found in the runtime's or the library's code, and is the caller's.
        public bool Own => File is not null && !GoLibrary().IsMatch(Function) && !Function.StartsWith("std::", StringComparison.Ordinal)
            && !File.StartsWith("/usr/", StringComparison.Ordinal) && !File.Contains("/libsanitizer/", StringComparison.Ordinal) && !File.Contains("/compiler-rt/", StringComparison.Ordinal);
    }

    private static RaceReport Parse(List<string> report)
    {
        var head = report[0].Trim();
        var kind = head.StartsWith(TsanHead, StringComparison.Ordinal) ? head[TsanHead.Length..].Split(" (pid=")[0] : "data race";
        // A block is a heading and its stack, up to an empty line; the sides of a race are the blocks headed by an access.
        var sides = new List<(string Access, Frame At)>();
        var frames = new List<Frame>();
        string? access = null;
        var stack = new List<Frame>();
        void Close()
        {
            if (access is not null && stack.Count > 0) sides.Add((access, stack.FirstOrDefault(f => f.Own) ?? stack[0]));
            frames.AddRange(stack);
            stack.Clear();
            access = null;
        }
        for (var i = 1; i < report.Count; i++)
        {
            var line = report[i];
            if (line.Trim().Length == 0) Close();
            else if (Access().Match(line) is { Success: true } a)
            {
                Close();
                access = a.Groups["what"].Value.ToLowerInvariant();
            }
            else if (TsanFrame().Match(line) is { Success: true } t)
                stack.Add(new Frame(t.Groups["function"].Value, Group(t, "file"), Group(t, "line")));
            else if (GoFunction().Match(line) is { Success: true } f && i + 1 < report.Count && GoPlace().Match(report[i + 1]) is { Success: true } p)
            {
                stack.Add(new Frame(f.Groups["function"].Value, Group(p, "file"), Group(p, "line")));
                i++;
            }
        }
        Close();
        // No access: a kind that has none (a lock-order inversion), told by the first place of its own.
        var places = sides.Count > 0 ? sides.Select(s => s.At.Place) : frames.Where(f => f.Own).Take(1).Select(f => f.Place);
        var at = string.Join(" and ", places.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        var name = at.Length == 0 ? kind : $"{kind} at {at}";
        return new RaceReport(name,
            sides.Count == 0 ? name : $"{kind}: {string.Join(", ", sides.Select(s => $"{s.Access} at {s.At.Place} in {s.At.Function}"))}",
            string.Join('\n', report).TrimEnd(), [.. frames.Select(f => f.Function).Distinct(StringComparer.Ordinal)]);
    }

    private static string? Group(Match m, string name) => m.Groups[name] is { Success: true } g ? g.Value : null;

    // Go's own packages that a user's code races in: maps and slices, atomics, strings.
    [GeneratedRegex(@"^(?:runtime|internal/[\w/]+|sync/atomic|strings|bytes|maps|slices)\.")]
    private static partial Regex GoLibrary();

    [GeneratedRegex("^={10,}$")]
    private static partial Regex Rule();

    // Go: "Previous write at 0x00c000 by goroutine 7:". ThreadSanitizer: "  Atomic read of size 4 at 0x55 by thread T2 (mutexes: ...):".
    [GeneratedRegex(@"^\s*(?:Previous )?(?<what>(?:atomic )?(?:read|write))(?: of size \d+)? at 0x", RegexOptions.IgnoreCase)]
    private static partial Regex Access();

    // "    #0 Suite_Name_Test::TestBody() /src/a_test.cpp:4:62 (a_test+0x157b)", or "<null>" for a file that is not known.
    [GeneratedRegex(@"^\s*#\d+ (?<function>.+?) (?:<null>|(?<file>(?:[A-Za-z]:)?[^\s:]+):(?<line>\d+)(?::\d+)?)(?: \(\S.*)?$")]
    private static partial Regex TsanFrame();

    // An empty line, the rule, the heading, an access and its goroutine (cut apart or whole), a goroutine's origin, a function, its place.
    [GeneratedRegex(@"^(?:\s*|={10,}|WARNING: DATA RACE|(?:(?:Previous )?(?:atomic )?(?:read|write) at 0x[0-9a-f]+ by ?)?(?:(?:goroutine \d+|main goroutine):)?"
        + @"|Goroutine \d+ \(\w+\) created at:|  \[failed to restore the stack\]|  [^\s\[]+(?:\[.*\]\S*)?\(\)|      \S.*:\d+ \+0x[0-9a-f]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex GoPiece();

    [GeneratedRegex(@"^\s+(?<function>\S.*)\(\)$")]
    private static partial Regex GoFunction();

    [GeneratedRegex(@"^\s+(?<file>.+):(?<line>\d+) \+0x[0-9a-f]+$")]
    private static partial Regex GoPlace();
}
