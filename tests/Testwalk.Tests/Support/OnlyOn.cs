namespace Testwalk.Tests;

/// <summary>A test of something only Linux has (<c>/proc</c>, the subreaper, the host's test services): skipped elsewhere, and shown as skipped.</summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute() => Skip = OperatingSystem.IsLinux() ? null : "Linux only";
}

/// <summary><see cref="LinuxFactAttribute"/> for a theory.</summary>
public sealed class LinuxTheoryAttribute : TheoryAttribute
{
    public LinuxTheoryAttribute() => Skip = OperatingSystem.IsLinux() ? null : "Linux only";
}

/// <summary>A test that needs a FIFO, a file mode or a signal: skipped on Windows, and shown as skipped.</summary>
public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute() => Skip = OperatingSystem.IsWindows() ? "not on Windows" : null;
}

/// <summary><see cref="UnixFactAttribute"/> for a theory.</summary>
public sealed class UnixTheoryAttribute : TheoryAttribute
{
    public UnixTheoryAttribute() => Skip = OperatingSystem.IsWindows() ? "not on Windows" : null;
}
