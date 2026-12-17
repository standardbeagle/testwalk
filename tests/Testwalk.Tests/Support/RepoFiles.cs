using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Testwalk.Tests;

/// <summary>
/// The repository's files as git sees them: tracked files plus untracked ones not ignored, so a new file
/// is checked before its first commit and build output never is.
/// </summary>
public static class RepoFiles
{
    private static readonly Lazy<string> RootLazy = new(FindRoot);
    private static readonly Lazy<IReadOnlyList<string>> FilesLazy = new(ListFiles);

    /// <summary>Absolute path of the repository (the directory holding Testwalk.slnx).</summary>
    public static string Root => RootLazy.Value;

    /// <summary>Every file, as a path relative to <see cref="Root"/> with '/' separators.</summary>
    public static IReadOnlyList<string> Files => FilesLazy.Value;

    public static string FullPath(string relative) => Path.Combine(Root, relative);

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Testwalk.slnx"))) return dir.FullName;
        }
        throw new InvalidOperationException($"no Testwalk.slnx above {AppContext.BaseDirectory}");
    }

    private static IReadOnlyList<string> ListFiles()
    {
        var git = new ProcessStartInfo("git", ["ls-files", "--cached", "--others", "--exclude-standard", "-z", "--", "."])
        {
            WorkingDirectory = Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(git) ?? throw new InvalidOperationException("git did not start");
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException($"git ls-files exited {process.ExitCode}: {process.StandardError.ReadToEnd()}");
        return [.. output.Split('\0', StringSplitOptions.RemoveEmptyEntries)];
    }
}

public static class Support
{
    /// <summary>The address Kestrel bound for <paramref name="app"/> once it started.</summary>
    public static Uri BoundAddress(WebApplication app) =>
        new(app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.Single());
}
