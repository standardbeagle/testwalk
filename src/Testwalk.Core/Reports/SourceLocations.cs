using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Testwalk.Reports;

/// <summary>A place in the repository: the file's absolute path, and the line and column when the text gave them.</summary>
public sealed record SourceLocation(string File, int? Line, int? Column = null);

/// <summary>One line a compiler, linter or type checker printed about a place: <paramref name="Location"/> is null when the file it names is not in the repository.</summary>
public sealed record CompilerLine(SourceLocation? Location, bool Error, string? Code, string Message);

/// <summary>
/// Finds where in the repository a failure is, from what its report or its command printed: the frames of a stack
/// trace (.NET's <c>in F.cs:line 12</c>, JavaScript's <c>(F.ts:12:5)</c>) and the <c>file:line</c> most runners
/// print. Only a file that exists inside the repository is ever an answer, and never one an install put there, so
/// a place found here opens. Never a verdict: a failure with no place found is reported without one.
/// </summary>
public sealed partial class SourceLocations(string repo)
{
    // A failure's text is read only this far: the frame that matters is near the top.
    private const int MaxText = 64 * 1024;

    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo));

    /// <summary>
    /// Where <paramref name="test"/> failed: the first frame in the test's own file, when its report names one; else
    /// the first frame in the repository; else the place the report itself gives. Null when nothing names a place.
    /// </summary>
    public SourceLocation? Of(TestCaseResult test)
    {
        var own = test.SourceFile is { } named ? Resolve(named, null) : null;
        SourceLocation? first = null;
        foreach (var frame in Frames($"{test.Message}\n{test.Trace}", own))
        {
            if (own is null || frame.File == own) return frame;
            first ??= frame;
        }
        if (own is not null && test.SourceLine is { } line) return new SourceLocation(own, line);
        return first ?? (own is null ? null : new SourceLocation(own, null));
    }

    private IEnumerable<SourceLocation> Frames(string text, string? testFile)
    {
        if (text.Length > MaxText) text = text[..MaxText];
        foreach (Match match in Frame().Matches(text))
            if (Resolve(match.Groups["file"].Value, testFile) is { } file)
                yield return new SourceLocation(file, Number(match.Groups["line"]), Number(match.Groups["col"]));
    }

    /// <summary>
    /// The errors and warnings <paramref name="printed"/> holds in the shapes compilers print: MSBuild's and tsc's
    /// <c>F.cs(12,5): error CS1002: ; expected</c>, gcc's and clang's <c>f.c:12:5: error: ...</c>, and go's
    /// <c>./f.go:12:5: undefined: x</c>. Each once, the errors first, at most <paramref name="max"/>.
    /// </summary>
    public ImmutableArray<CompilerLine> Compiler(string printed, int max)
    {
        var seen = new HashSet<CompilerLine>();
        foreach (var raw in ReportXml.Clean(printed).Split('\n'))
        {
            // A line this long is data, not a compiler's.
            if (raw.Length > 4096 || Compiled().Match(raw.TrimEnd()) is not { Success: true } match) continue;
            var severity = match.Groups["severity"].Value;
            var file = match.Groups["file"].Value;
            // Only go prints an error with no word for it; any other such line may be anything.
            if (severity.Length == 0 && !file.EndsWith(".go", StringComparison.Ordinal)) continue;
            var place = Resolve(file, null) is { } path ? new SourceLocation(path, Number(match.Groups["line"]), Number(match.Groups["col"])) : null;
            var message = Project().Replace(match.Groups["message"].Value, "");
            var line = new CompilerLine(place, severity != "warning", match.Groups["code"] is { Success: true } code ? code.Value : null,
                place is null ? $"{file}: {message}" : message);
            seen.Add(line);
        }
        return [.. seen.OrderBy(l => l.Error ? 0 : 1).Take(max)];
    }

    /// <summary>The file <paramref name="path"/> names in the repository: absolute, from its root, or from a directory above the test's file; null when none is there.</summary>
    private string? Resolve(string path, string? testFile)
    {
        path = path.Replace('\\', '/');
        // A deterministic .NET build writes the repository's root as /_/.
        if (path.StartsWith("/_/", StringComparison.Ordinal)) path = path[3..];
        if (path.Length == 0 || path.Contains('\0')) return null;
        if (Path.IsPathRooted(path)) return Inside(Path.GetFullPath(path));
        if (Inside(Path.GetFullPath(path, _root)) is { } fromRoot) return fromRoot;
        for (var at = Path.GetDirectoryName(testFile); at is not null && at.Length > _root.Length; at = Path.GetDirectoryName(at))
            if (Inside(Path.GetFullPath(path, at)) is { } beside) return beside;
        return null;
    }

    private string? Inside(string file) =>
        file.StartsWith(_root + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
        && !file.Contains($"{Path.DirectorySeparatorChar}node_modules{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && File.Exists(file) ? file : null;

    private static int? Number(Group group) =>
        group.Success && int.TryParse(group.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    // .NET's frame first, whose path may hold spaces; then a path with no space followed by :12, :12:5, (12) or (12,5).
    // The second starts only where a word does, so a long token is read once and not from each of its characters.
    // A path on Windows may begin with its drive, and in a URL a slash comes before that.
    [GeneratedRegex(@" in (?<file>[^\n]{1,1024}?):line (?<line>\d+)|(?<![^\s(\[""'<])(?:file://(?:/(?=[A-Za-z]:))?)?(?<file>(?:[A-Za-z]:[\\/])?[^\s:()\[\]""'<>|]+\.\w+)(?:\((?<line>\d+)(?:,(?<col>\d+))?\)|:(?<line>\d+)(?::(?<col>\d+))?)")]
    private static partial Regex Frame();

    [GeneratedRegex(@"^\s*(?<file>(?:[A-Za-z]:[\\/])?[^\s:(][^:(]*\.\w+)(?:\((?<line>\d+)(?:,(?<col>\d+)[\d,]*)?\)|:(?<line>\d+)(?::(?<col>\d+))?)\s*:\s+(?:(?:fatal )?(?<severity>error|warning)(?:\s+(?<code>[A-Za-z]+\d+))?\s*:\s*)?(?<message>\S.*)$")]
    private static partial Regex Compiled();

    // MSBuild ends each line with the project it was building.
    [GeneratedRegex(@"\s+\[[^\[\]]+proj(?:::[^\[\]]*)?\]$")]
    private static partial Regex Project();
}
