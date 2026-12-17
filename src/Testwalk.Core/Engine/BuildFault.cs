using System.Text.RegularExpressions;

namespace Testwalk.Engine;

/// <summary>
/// Whether a failed build failed for the host (a lock another run held, the network, the disk), and so is worth one
/// more run on the same tree, or on its code, which a second run only repeats: BeagleTerm paid two ~40 s builds for one
/// compile error. A failure is the host's only when its output says so: a known lock, network or disk message, or a
/// line the build prints itself, <c>testwalk-host-fault: &lt;why&gt;</c>. A compiler's error anywhere in it is the code's,
/// whatever else it says.
/// </summary>
public static partial class BuildFault
{
    public const string Label = "testwalk-host-fault:";

    /// <summary>The host fault the output names, or null when the failure is the code's (or says nothing of the host).</summary>
    public static string? HostFault(string printed)
    {
        if (CodeError().IsMatch(printed)) return null;
        foreach (var line in printed.Split('\n'))
            if (line.TrimStart().StartsWith(Label, StringComparison.Ordinal)) return line.Trim()[Label.Length..].Trim();
        return HostMessage().Match(printed) is { Success: true } m ? m.Value.Trim() : null;
    }

    // C#, TypeScript, Rust, gcc/clang, Go, javac, MSBuild/NuGet's own package errors other than a feed that did not answer.
    [GeneratedRegex(@"error CS\d{4}|error TS\d+|error\[E\d{4}\]|: error:|undefined reference to|cannot find symbol|error MSB\d{4}|error NU1(?!301)\d{3}|\.go:\d+:\d+: ")]
    private static partial Regex CodeError();

    [GeneratedRegex(@"(Blocking waiting for file lock|waiting for (?:the )?lock|Text file busy|being used by another process|Resource temporarily unavailable|No space left on device|Could not resolve host|Temporary failure in name resolution|Name or service not known|Connection reset by peer|Connection refused|ECONNRESET|ETIMEDOUT|EAI_AGAIN|TLS handshake timeout|503 Service Unavailable|502 Bad Gateway|504 Gateway Time-?out|NU1301|Unable to load the service index|The SSL connection could not be established|net/http: request canceled)[^\n]*")]
    private static partial Regex HostMessage();
}
