using System.Runtime.Versioning;
using Testwalk.Runs;

namespace Testwalk.Tests;

/// <summary>A PATH entry that cannot be looked at is passed over, as a shell does, and never ends the run.</summary>
[UnsupportedOSPlatform("windows")]
public sealed class ProgramPathTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly string _first;
    private readonly string _second;

    public ProgramPathTests()
    {
        _first = Directory.CreateDirectory(Path.Combine(_temp.Path, "first")).FullName;
        _second = Directory.CreateDirectory(Path.Combine(_temp.Path, "second")).FullName;
    }

    public void Dispose() => _temp.Dispose();

    [UnixFact]
    public void A_dead_link_before_a_good_program_finds_the_good_one()
    {
        DeadLink();
        var good = Program(_second);

        Assert.Equal(good, Resolve("tool"));
    }

    [UnixFact]
    public void A_dead_link_alone_names_no_program()
    {
        DeadLink();

        Assert.Null(Resolve("tool"));
    }

    [UnixFact]
    public void A_path_to_a_dead_link_names_no_program()
    {
        DeadLink();

        Assert.Null(Resolve("first/tool"));
    }

    [UnixFact]
    public void A_link_loop_before_a_good_program_finds_the_good_one()
    {
        File.CreateSymbolicLink(Path.Combine(_first, "tool"), Path.Combine(_first, "back"));
        File.CreateSymbolicLink(Path.Combine(_first, "back"), Path.Combine(_first, "tool"));
        var good = Program(_second);

        Assert.Equal(good, Resolve("tool"));
    }

    [UnixFact]
    public void A_link_into_a_folder_without_access_before_a_good_program_finds_the_good_one()
    {
        var locked = Directory.CreateDirectory(Path.Combine(_temp.Path, "locked")).FullName;
        File.CreateSymbolicLink(Path.Combine(_first, "tool"), Program(locked));
        var good = Program(_second);
        var mode = File.GetUnixFileMode(locked);
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            Assert.Equal(good, Resolve("tool"));
        }
        finally
        {
            File.SetUnixFileMode(locked, mode);
        }
    }

    // Windows goes by the extension, which a command line leaves out: npx is npx.cmd there.
    [Fact]
    public void A_program_named_without_its_extension_is_found_on_Windows_only()
    {
        var file = Path.Combine(_second, "tool.cmd");
        File.WriteAllText(file, "");

        Assert.Equal(OperatingSystem.IsWindows() ? file : null, Resolve("tool"));
    }

    private string? Resolve(string program) => ProgramPath.Resolve(program, _temp.Path, $"{_first}{Path.PathSeparator}{_second}");

    private void DeadLink() => File.CreateSymbolicLink(Path.Combine(_first, "tool"), Path.Combine(_temp.Path, "gone"));

    private static string Program(string directory)
    {
        var file = Path.Combine(directory, "tool");
        File.WriteAllText(file, "#!/bin/sh\n");
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return file;
    }
}
