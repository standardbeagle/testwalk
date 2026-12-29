using System.Collections.Immutable;

namespace Testwalk.Runs;

/// <summary>
/// What a run says when the host lacks something it needs: which program, and the one step that gets it. A first run on a
/// new machine meets these before anything else of testwalk's.
/// </summary>
public static class HostTools
{
    private static readonly ImmutableDictionary<string, string> Get = new Dictionary<string, string>
    {
        ["statewalk"] = "`dotnet tool install -g Statewalk` installs it, into ~/.dotnet/tools, which has to be on PATH",
        ["setsid"] = "it is part of util-linux: install the package `util-linux`",
        ["docker"] = "https://docs.docker.com/get-docker/ says how to install it",
        ["python3"] = "install Python 3 (the package `python3`, or https://www.python.org/downloads/)",
        ["node"] = "install Node.js: https://nodejs.org/",
        ["npx"] = "it comes with Node.js: https://nodejs.org/",
        ["dotnet"] = "install the .NET SDK: https://dotnet.microsoft.com/download",
        ["go"] = "install Go: https://go.dev/doc/install",
        ["cargo"] = "install Rust: https://rustup.rs/",
        ["ctest"] = "it comes with CMake: https://cmake.org/download/",
    }.ToImmutableDictionary(StringComparer.Ordinal);

    /// <summary>That <paramref name="program"/>, a bare name, is not on this host's PATH, and how to get it where testwalk knows.</summary>
    public static string NotOnPath(string program) =>
        $"'{program}' is not on this host's PATH" + (Get.TryGetValue(program, out var how) ? $"; {how}" : "");

    /// <summary>
    /// Why no run starts on this system, or null where one does: a run finds and ends what it started in a way of each
    /// system's own (<see cref="IRunProcesses"/>). <paramref name="system"/> is <c>linux</c>, <c>macos</c>, <c>windows</c> or another name.
    /// </summary>
    public static string? NoRunOn(string system) =>
        system is "linux" or "macos" or "windows" ? null : "testwalk runs tests on Linux, macOS and Windows. " + StatewalkRunsHere;

    private const string StatewalkRunsHere = "`testwalk init models` works here, and so does statewalk itself: `statewalk check` and `statewalk run --driver`";

    /// <summary>The user's home folder as <paramref name="environment"/> names it: <c>HOME</c>, or on Windows, which sets none, <c>USERPROFILE</c>.</summary>
    public static string? Home(Func<string, string?> environment) =>
        environment("HOME") is { Length: > 0 } home ? home : OperatingSystem.IsWindows() ? environment("USERPROFILE") : null;

    /// <summary>This system's name, as <see cref="NoRunOn"/> takes it.</summary>
    public static string ThisSystem =>
        OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsWindows() ? "windows" : "other";
}
