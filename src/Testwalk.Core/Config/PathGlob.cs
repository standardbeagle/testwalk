using System.Text;
using System.Text.RegularExpressions;

namespace Testwalk.Config;

/// <summary>
/// A repository path pattern: <c>*</c> matches within one path segment, <c>?</c> one character of
/// one, and <c>**</c> any number of whole segments (<c>docs/**</c>, <c>**/*.md</c>). Paths are
/// relative to the repository root and use <c>/</c>, as git names them.
/// </summary>
public sealed class PathGlob
{
    private readonly Regex _regex;

    private PathGlob(string pattern, Regex regex)
    {
        Pattern = pattern;
        _regex = regex;
    }

    public string Pattern { get; }

    /// <summary>The glob, or why <paramref name="pattern"/> is not one: it must name a path inside the repository.</summary>
    public static PathGlob? TryParse(string pattern, out string? why)
    {
        why = pattern.Length == 0 ? "a glob is not empty"
            : pattern[0] == '/' || pattern.Contains('\\') ? $"'{pattern}' is not a repository path: write it relative to the root with '/'"
            : pattern.Split('/').Any(segment => segment is "" or "." or "..") ? $"'{pattern}' has an empty, '.' or '..' segment"
            : null;
        return why is null ? new PathGlob(pattern, new Regex(ToRegex(pattern), RegexOptions.CultureInvariant)) : null;
    }

    public bool Matches(string path) => _regex.IsMatch(path);

    public override string ToString() => Pattern;

    private static string ToRegex(string pattern)
    {
        var regex = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
            {
                var wholeSegment = i + 2 < pattern.Length && pattern[i + 2] == '/';
                regex.Append(wholeSegment ? "(?:.*/)?" : ".*");
                i += wholeSegment ? 2 : 1;
            }
            else
            {
                regex.Append(pattern[i] switch
                {
                    '*' => "[^/]*",
                    '?' => "[^/]",
                    var c => Regex.Escape(c.ToString()),
                });
            }
        }
        return regex.Append('$').ToString();
    }
}
