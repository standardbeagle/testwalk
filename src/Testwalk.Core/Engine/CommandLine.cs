using System.Text.RegularExpressions;

namespace Testwalk.Engine;

/// <summary>
/// A process's command line as a finding may show it: on one line, cut to <see cref="MaxLength"/>, with what looks like
/// a secret replaced by <c>***</c>: the value given to a name such as <c>password</c>, <c>token</c> or <c>api-key</c>, an
/// <c>Authorization</c> value, and the password in a URL. It goes by those shapes, so a bare secret with no such name
/// beside it is not recognised; the run's own secrets are taken out by <see cref="CredentialScan"/>.
/// </summary>
public static partial class CommandLine
{
    public const int MaxLength = 200;

    public static string Shown(IEnumerable<string> arguments)
    {
        var line = Whitespace().Replace(string.Join(' ', arguments), " ").Trim();
        line = UrlPassword().Replace(line, "$1***@");
        line = NamedSecret().Replace(line, "$1***");
        return line.Length > MaxLength ? line[..MaxLength] + "..." : line;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"(\w://[^\s/:@]*:)[^\s/]*@")]
    private static partial Regex UrlPassword();

    // The name, what joins it to its value (=, : or a space), an authorization scheme, then the value, quoted or bare.
    [GeneratedRegex("""([\w.-]*(?:passw(?:or)?d|pwd|passphrase|secret|token|credential|authorization|api[-_]?key|access[-_]?key|private[-_]?key)[\w.-]*["']?(?:\s*[=:]\s*|\s+)(?:(?:bearer|basic)\s+)?)(?:"[^"]*"|'[^']*'|[^\s"';]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex NamedSecret();
}
