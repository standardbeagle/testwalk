using System.Collections.Immutable;

namespace Testwalk.Engine;

/// <summary>A run realm the sweep removed, or could not.</summary>
public sealed record SweptRealm(string Realm, int Port, string? Failure);

/// <summary>
/// The second line behind <see cref="LedgerReaper"/>, for run realms (<c>wtt-&lt;run&gt;</c>) no
/// ledger names any more. A run's ledger is the rule and is reaped first; but a ledger can be
/// lost while its realm lives on: a run under another HOME (a test's ground, whose temporary
/// directory goes with it) or a ledger deleted by hand. One host's shared Keycloak held one such
/// realm, and each realm costs the Keycloak memory and a share of every admin call.
/// A realm is removed only when its name is a run's (<c>wtt-</c> and a ULID, which carries the
/// run's start time), no ledger in this host's directory names that run, and the run started more
/// than <see cref="MinimumAge"/> ago: no run lasts a day, so a live run's realm is never taken.
/// </summary>
public static class RunRealmSweep
{
    public static readonly TimeSpan MinimumAge = TimeSpan.FromHours(24);

    /// <summary>
    /// How long the sweep waits on one Keycloak for everything it asks. The sweep is housekeeping before a run: a Keycloak
    /// that does not answer (stopped, overloaded, or a port a firewall drops rather than refuses) is reported and the run
    /// goes on, never held for the HTTP client's 100 s nor failed by it.
    /// </summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    private const string Prefix = "wtt-";

    /// <summary>Which of <paramref name="realms"/> are run realms of runs no ledger names that started over <see cref="MinimumAge"/> before <paramref name="now"/>.</summary>
    public static ImmutableArray<string> Stale(IEnumerable<string> realms, IReadOnlySet<string> ledgeredRuns, DateTimeOffset now) =>
    [
        .. realms.Where(realm => realm.StartsWith(Prefix, StringComparison.Ordinal)
            && realm[Prefix.Length..] is { Length: 26 } run
            && run == run.ToLowerInvariant()
            && Ulid.TryParse(run.ToUpperInvariant(), out var id)
            && !ledgeredRuns.Contains(run)
            && now - id.Time >= MinimumAge),
    ];

    /// <summary>The runs the ledgers in <paramref name="directory"/> belong to: each ledger is named for its run.</summary>
    public static IReadOnlySet<string> LedgeredRuns(string directory) => !Directory.Exists(directory)
        ? new HashSet<string>(StringComparer.Ordinal)
        : Directory.GetFiles(directory, "*.json", SearchOption.TopDirectoryOnly).Select(Path.GetFileNameWithoutExtension).OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>Removes the stale run realms of every Keycloak in <paramref name="services"/>; a Keycloak that cannot be asked is reported, not fatal.</summary>
    public static async Task<ImmutableArray<SweptRealm>> SweepAsync(string ledgers, ImmutableArray<HostService> services, DateTimeOffset now, CancellationToken ct,
        TimeSpan? within = null, string? earlierLedgers = null)
    {
        var wait = within ?? Deadline;
        var swept = ImmutableArray.CreateBuilder<SweptRealm>();
        foreach (var keycloak in services.Where(s => s.Kind == HostServiceKind.Keycloak))
        {
            var admin = new KeycloakAdmin(keycloak);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(wait);
            IReadOnlyList<string> realms;
            try
            {
                realms = await admin.RealmNamesAsync(deadline.Token);
            }
            catch (Exception e) when (e is KeycloakException or HttpRequestException || Unanswered(e, ct))
            {
                swept.Add(new SweptRealm("*", keycloak.Port, Why(e, ct, wait)));
                continue;
            }
            // Read after the realms: a run that starts in between has a fresh realm, which the age keeps.
            var ledgered = earlierLedgers is null ? LedgeredRuns(ledgers) : LedgeredRuns(ledgers).Concat(LedgeredRuns(earlierLedgers)).ToHashSet(StringComparer.Ordinal);
            foreach (var realm in Stale(realms, ledgered, now))
            {
                try
                {
                    await admin.DeleteRealmAsync(realm, deadline.Token);
                    swept.Add(new SweptRealm(realm, keycloak.Port, null));
                }
                catch (Exception e) when (e is KeycloakException or HttpRequestException || Unanswered(e, ct))
                {
                    swept.Add(new SweptRealm(realm, keycloak.Port, Why(e, ct, wait)));
                }
            }
        }
        return swept.ToImmutable();
    }

    // A call the deadline (or the HTTP client's own timeout) ended, not the caller's stop.
    private static bool Unanswered(Exception e, CancellationToken ct) => e is OperationCanceledException && !ct.IsCancellationRequested;

    private static string Why(Exception e, CancellationToken ct, TimeSpan wait) =>
        Unanswered(e, ct) ? $"it did not answer within {wait.TotalSeconds:0.#} s" : e.Message;
}
