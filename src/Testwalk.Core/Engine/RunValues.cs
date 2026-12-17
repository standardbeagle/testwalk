using System.Collections.Immutable;

namespace Testwalk.Engine;

/// <summary>A secret the run holds, by what it is (<c>pg.app_password</c>): a finding names the name, never the value.</summary>
public sealed record RunSecret(string Name, string Value)
{
    // A value this short would match ordinary text, so the scan would accuse innocent files; every
    // generated secret is far longer, and one that is not is a provisioning bug.
    public const int MinLength = 12;

    /// <summary>
    /// The characters a held value may use: none that JSON (<c>+</c>, <c>&amp;</c>, quotes) or XML
    /// escapes, so a report holds the value as the very bytes the scan looks for.
    /// </summary>
    public const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~";
}

/// <summary>
/// The run's values, made once before the tiers and filled as each service comes up: the
/// placeholders by name (<c>app.port</c>, <c>pg.app_url</c>), the env contract variables each
/// service adds (given only to a tier that needs that service), and every secret the run holds,
/// which the credentials scan looks for in what the run leaves. A provisioner adds here and nowhere
/// else, so a tier's command, a tier's environment, the server's environment and the scan read one
/// set of values.
/// </summary>
public sealed class RunValues
{
    // Each replaced whole by a compare-and-swap: the Postgres and Keycloak setups add side by side,
    // and a scan on another thread (the server's exit) reads a set, never one being added to.
    private ImmutableDictionary<string, string> _placeholders = ImmutableDictionary.Create<string, string>(StringComparer.Ordinal);
    private ImmutableDictionary<TestService, ImmutableDictionary<string, string>> _variables = ImmutableDictionary<TestService, ImmutableDictionary<string, string>>.Empty;
    private ImmutableArray<RunSecret> _secrets = [];

    public RunValues(IEnumerable<RunSecret> held)
    {
        foreach (var secret in held) Hold(secret);
    }

    public ImmutableArray<RunSecret> Secrets => _secrets;

    /// <summary>Whether <paramref name="service"/> is up: its values are here.</summary>
    public bool Provides(TestService service) => _variables.ContainsKey(service);

    /// <summary>Adds what <paramref name="service"/>, now up, offers: its placeholders and its env contract variables.</summary>
    public void Provide(TestService service, IReadOnlyDictionary<string, string> placeholders, IReadOnlyDictionary<string, string> variables)
    {
        if (!ImmutableInterlocked.TryAdd(ref _variables, service, variables.ToImmutableDictionary(StringComparer.Ordinal)))
            throw new InvalidOperationException($"{TestPlanFile.NameOf(service)} is provided twice in one run");
        foreach (var (name, value) in placeholders)
        {
            if (!ImmutableInterlocked.TryAdd(ref _placeholders, name, value)) throw new InvalidOperationException($"the placeholder {{{name}}} is provided twice");
        }
    }

    /// <summary>Adds a secret the run made or read, so the scan looks for it everywhere the run left output.</summary>
    public void Hold(RunSecret secret)
    {
        if (secret.Value.Length < RunSecret.MinLength)
            throw new InvalidOperationException($"the secret {secret.Name} is shorter than {RunSecret.MinLength} characters; generate a longer one");
        if (secret.Value.Any(c => !RunSecret.Alphabet.Contains(c)))
            throw new InvalidOperationException($"the secret {secret.Name} holds a character a report may escape; generate it from {RunSecret.Alphabet}");
        ImmutableInterlocked.Update(ref _secrets, (held, added) => held.Add(added), secret);
    }

    /// <summary>The repository's root, the <c>{repo}</c> placeholder.</summary>
    public string? Repo { get; set; }

    /// <summary>Every placeholder value, with a tier's own <c>{reports}</c> when there is one, and <c>{repo}</c>.</summary>
    public IReadOnlyDictionary<string, string> Placeholders(string? reports)
    {
        var values = new Dictionary<string, string>(_placeholders, StringComparer.Ordinal);
        if (reports is not null) values["reports"] = reports;
        if (Repo is not null) values["repo"] = Repo;
        return values;
    }

    /// <summary>The env contract variables of the services <paramref name="needs"/> names, each of which must be up.</summary>
    public ImmutableDictionary<string, string> Variables(IEnumerable<TestService> needs)
    {
        var variables = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (var service in needs)
        {
            variables.AddRange(_variables.TryGetValue(service, out var offered)
                ? offered
                : throw new InvalidOperationException($"{TestPlanFile.NameOf(service)} is needed before it is up"));
        }
        return variables.ToImmutable();
    }
}
