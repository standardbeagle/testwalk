using System.ComponentModel;
using System.Diagnostics;

namespace Testwalk.Runs;

/// <summary>
/// The one door every process in <c>src/</c> starts through, so a program is found the way a shell
/// standing in the process's working directory finds it. <see cref="Process.Start(ProcessStartInfo)"/>
/// does not: on Unix it looks for a relative program beside this executable and then in this
/// process's own current directory, and never in <see cref="ProcessStartInfo.WorkingDirectory"/>.
/// So a repo-relative script such as <c>./v2/test</c>, run for one commit's worktree, would run the
/// copy in whatever checkout the worker stands in and judge that tree instead. A bare name is
/// looked up on the PATH the process will have, never in either directory.
/// </summary>
public static class ProgramPath
{
    private const int NoSuchFile = 2;

    /// <summary>
    /// The executable file <paramref name="program"/> names for a process started in
    /// <paramref name="workingDirectory"/> with <paramref name="path"/>: a name holding a '/' (<see cref="IsPath"/>) is a
    /// path from that directory (an absolute one stands as written); a bare name is the first
    /// executable file of that name in a <paramref name="path"/> directory. On Windows the name may leave out its extension
    /// (<c>npx</c> is <c>npx.cmd</c>). Null when there is none.
    /// </summary>
    public static string? Resolve(string program, string workingDirectory, string? path)
    {
        if (IsPath(program)) return WithExtension(Path.GetFullPath(program, workingDirectory)).FirstOrDefault(IsExecutable);
        return (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(Path.IsPathFullyQualified)
            .SelectMany(dir => WithExtension(Path.Combine(dir, program)))
            .FirstOrDefault(IsExecutable);
    }

    /// <summary>Whether <paramref name="program"/> is a path rather than a bare name looked up on <c>PATH</c>.</summary>
    public static bool IsPath(string program) => program.Contains('/') || (OperatingSystem.IsWindows() && program.AsSpan().ContainsAny('\\', ':'));

    // What Windows can start without a shell of the caller's: a file is executable by its extension there.
    private static readonly string[] Extensions = [".exe", ".com", ".cmd", ".bat"];

    private static IEnumerable<string> WithExtension(string file) =>
        !OperatingSystem.IsWindows() || Extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase) ? [file] : Extensions.Select(e => file + e);

    /// <summary>
    /// Starts <paramref name="start"/> with its program resolved (<see cref="Resolve"/>) against its
    /// working directory (this process's when it names none, which is where the child then runs)
    /// and the PATH its environment gives the child. A program that names no executable file throws
    /// <see cref="Win32Exception"/> with ENOENT, as a failed exec does, so every caller's handling of
    /// a missing program covers it.
    /// </summary>
    public static Process Start(ProcessStartInfo start)
    {
        var directory = start.WorkingDirectory.Length > 0 ? Path.GetFullPath(start.WorkingDirectory) : Directory.GetCurrentDirectory();
        start.Environment.TryGetValue("PATH", out var path);
        var program = start.FileName;
        start.FileName = Resolve(program, directory, path)
            ?? throw new Win32Exception(NoSuchFile, IsPath(program)
                ? $"'{program}' is not an executable file in {directory}"
                : $"'{program}' is not an executable file on PATH");
        return OrphanReaper.Start(start) ?? throw new InvalidOperationException($"'{program}' started no process");
    }

    /// <summary>
    /// Whether <paramref name="file"/> can be run. <see cref="File.Exists"/> is true for a link whose target is gone,
    /// loops or lies in a folder without access, and reading its mode then throws: such a file is not executable.
    /// </summary>
    private static bool IsExecutable(string file)
    {
        try
        {
            return File.Exists(file) && (OperatingSystem.IsWindows() || (File.GetUnixFileMode(file) & UnixFileMode.UserExecute) != 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
