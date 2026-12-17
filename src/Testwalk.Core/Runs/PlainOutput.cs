using System.Collections.Immutable;

namespace Testwalk.Runs;

/// <summary>
/// The variables that turn colour off in a process whose output worktrack reads: a command step, a
/// test run a check or a land gate starts, and every process <c>worktrack test</c> starts. A coloured
/// diff in a failing assertion put an escape character (0x1B), which XML 1.0 forbids, into a JUnit
/// report, and the report no longer parsed. Colour also
/// fills a finding a later turn reads with escape codes.
/// <para><c>NO_COLOR=1</c> is the cross-tool convention; <c>FORCE_COLOR=0</c> turns colour off in the
/// tools that read only it (Node's own <c>util</c> and the <c>supports-color</c>, <c>chalk</c> and
/// Playwright readers), and, being 0, does not make Node warn that it overrides <c>NO_COLOR</c>.
/// <c>CI</c> is not set: test runners and their configurations read it to change what runs (retries,
/// workers, <c>forbidOnly</c>, a frozen lockfile, snapshot writes refused), which is the project's
/// choice, not a reader's.</para>
/// <para>They are defaults: whatever a caller sets after them wins, and a project that wants colour
/// sets it in its own command (<c>env FORCE_COLOR=1 …</c>) or in a serve block's <c>env</c>.</para>
/// </summary>
public static class PlainOutput
{
    public static ImmutableDictionary<string, string> Variables { get; } =
        ImmutableDictionary<string, string>.Empty.Add("NO_COLOR", "1").Add("FORCE_COLOR", "0");

    /// <summary><see cref="Variables"/> with <paramref name="variables"/> over them: a caller's value wins a name both set.</summary>
    public static ImmutableDictionary<string, string> Under(IReadOnlyDictionary<string, string>? variables) =>
        Variables.SetItems(variables ?? ImmutableDictionary<string, string>.Empty);
}
