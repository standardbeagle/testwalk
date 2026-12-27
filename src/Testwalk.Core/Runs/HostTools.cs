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
    /// Why no run starts on this system, or null where one does: a run finds and ends what it started through <c>/proc</c>,
    /// which Linux alone has. <paramref name="system"/> is <c>linux</c>, <c>macos</c>, <c>windows</c> or another name.
    /// </summary>
    public static string? NoRunOn(string system) => system switch
    {
        "linux" => null,
        "windows" => "testwalk runs tests on Linux; on Windows, run it inside WSL2 (`wsl --install` sets it up). " + StatewalkRunsHere,
        "macos" => "testwalk runs tests on Linux; on a Mac, run it in a Linux container or virtual machine. " + StatewalkRunsHere,
        _ => "testwalk runs tests on Linux. " + StatewalkRunsHere,
    };

    private const string StatewalkRunsHere = "`testwalk init models` works here, and so does statewalk itself: `statewalk check` and `statewalk run --driver`";

    /// <summary>This system's name, as <see cref="NoRunOn"/> takes it.</summary>
    public static string ThisSystem =>
        OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsWindows() ? "windows" : "other";
}
