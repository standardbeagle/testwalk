using System.Runtime.CompilerServices;

namespace Testwalk.Tests;

/// <summary>
/// No run a test makes, in this process or one it starts, may show up in the BeagleTerm of the host the tests run on.
/// A test of the reporting itself turns it on for its own ground (<see cref="RunnerGround.Checks"/>).
/// </summary>
internal static class NoChecksFromTests
{
    [ModuleInitializer]
    internal static void Off() => System.Environment.SetEnvironmentVariable(Notify.CheckReporter.Variable, "off");
}
