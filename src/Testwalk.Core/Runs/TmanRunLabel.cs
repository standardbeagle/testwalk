

namespace Testwalk.Runs;

/// <summary>
/// The docker label that gives a container to the tman run it was made in. tman removes a container
/// labelled <c>tman.run=&lt;id&gt;</c> (<c>docker rm -f -v</c>) once run <c>id</c> is no longer live,
/// whether it ended or its runner died, so a container a test starts itself cannot outlive the run
/// even when the test never reaches its own teardown. It is the backstop, not the teardown: whatever
/// starts a container still removes it when done.
/// <para>Only a container a run makes for itself carries it. The host's shared test services
/// (<c>testwalk services up</c>) belong to no run, so they carry none; what a run makes inside
/// them is the run's ledger's to undo (<c>testwalk reap</c>).</para>
/// </summary>
public static class TmanRunLabel
{
    public const string Key = "tman.run";

    /// <summary>The label for run <paramref name="runId"/>, as <c>docker run --label</c> takes it.</summary>
    public static string For(string? runId) => $"{Key}={runId ?? ""}";

    /// <summary>The label for the tman run this process is in (<c>TMAN_RUN_ID</c>), empty outside one.</summary>
    public static string Current => For(Environment.GetEnvironmentVariable("TMAN_RUN_ID"));
}
