namespace Testwalk.Runs;

/// <summary>
/// The names testwalk had before its own (it began as another project's test runner): the <c>WORKTRACK_*</c>
/// variables and the <c>worktrack2</c> directories. Callers and hosts that still use them keep working: every
/// variable testwalk reads is read under its earlier name when the new one is unset, every variable it hands a
/// process is handed under both, and the earlier directories are read beside the new ones.
/// </summary>
public static class EarlierNames
{
    public const string Prefix = "TESTWALK_";
    public const string EarlierPrefix = "WORKTRACK_";

    /// <summary>The directory name under <c>~/.config</c>, <c>~/.local/state</c> and <c>~/.cache</c> testwalk used before <c>testwalk</c>.</summary>
    public const string EarlierDirectory = "worktrack2";

    /// <summary><paramref name="name"/>'s earlier spelling (<c>TESTWALK_TEST_RUN</c> → <c>WORKTRACK_TEST_RUN</c>); null for any other name.</summary>
    public static string? Of(string name) => name.StartsWith(Prefix, StringComparison.Ordinal) ? EarlierPrefix + name[Prefix.Length..] : null;

    /// <summary>The value of <paramref name="name"/>, else of its earlier spelling; null when neither is set.</summary>
    public static string? Read(Func<string, string?> environment, string name) =>
        environment(name) is { Length: > 0 } value ? value
        : Of(name) is { } earlier && environment(earlier) is { Length: > 0 } old ? old
        : null;

    public static string? Read(string name) => Read(Environment.GetEnvironmentVariable, name);

    /// <summary><paramref name="variables"/>, each <c>TESTWALK_*</c> one also under its earlier name.</summary>
    public static IEnumerable<KeyValuePair<string, string>> WithEarlier(IEnumerable<KeyValuePair<string, string>> variables)
    {
        foreach (var variable in variables)
        {
            yield return variable;
            if (Of(variable.Key) is { } earlier) yield return new(earlier, variable.Value);
        }
    }

    /// <summary>The path <paramref name="parts"/> name under <paramref name="home"/>'s <paramref name="root"/> with the earlier directory in place of <c>testwalk</c>.</summary>
    public static string Earlier(string home, string root, params string[] parts) => Path.Combine([home, .. root.Split('/'), EarlierDirectory, .. parts]);
}
