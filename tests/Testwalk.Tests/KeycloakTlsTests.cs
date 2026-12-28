using System.Formats.Tar;
using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Testwalk.Engine;

namespace Testwalk.Tests;

/// <summary>The certificate a test Keycloak is made with, and when a container's settings or certificate no longer do.</summary>
[Trait("Tier", "Unit")]
public sealed class KeycloakTlsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    private static readonly HostServiceImage Keycloak = HostServiceImage.All.Single(i => i.Kind == HostServiceKind.Keycloak);

    [Fact]
    public void The_certificate_is_the_name_s_signed_by_the_authority_and_only_its_own_key_is_kept_for_keycloak_alone()
    {
        var files = new Dictionary<string, (string Text, UnixFileMode Mode, int Uid)>();
        var (tar, until) = KeycloakTls.Files(Now);
        using (var reader = new TarReader(new MemoryStream(Encoding.ASCII.GetBytes(tar))))
        {
            while (reader.GetNextEntry() is { } entry)
                files.Add($"{KeycloakTls.Directory}/{entry.Name}", (new StreamReader(entry.DataStream!).ReadToEnd(), entry.Mode, entry.Uid));
        }

        Assert.Equal([KeycloakTls.CertificatePath, KeycloakTls.KeyPath, KeycloakTls.AuthorityPath], files.Keys);
        Assert.All(files.Values, f => Assert.Equal((UnixFileMode.UserRead, 1000), (f.Mode, f.Uid)));
        Assert.Equal([KeycloakTls.KeyPath], files.Where(f => f.Value.Text.Contains("PRIVATE KEY")).Select(f => f.Key));

        // Throws unless the key is the certificate's.
        using var certificate = X509Certificate2.CreateFromPem(files[KeycloakTls.CertificatePath].Text, files[KeycloakTls.KeyPath].Text);
        using var authority = X509Certificate2.CreateFromPem(files[KeycloakTls.AuthorityPath].Text);
        Assert.True(certificate.MatchesHostname(KeycloakTls.Host));
        Assert.Equal(until, certificate.NotAfter.ToUniversalTime());
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(authority);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationTime = Now.UtcDateTime;
        Assert.True(chain.Build(certificate), string.Join("; ", chain.ChainStatus.Select(s => s.StatusInformation)));
    }

    [Fact]
    public void A_keycloak_is_outdated_without_this_build_s_settings_or_once_its_certificate_is_near_its_end()
    {
        Assert.False(Keycloak.IsOutdated(Labels(Keycloak.ConfigDigest, Now.AddYears(1)), Now));
        Assert.True(Keycloak.IsOutdated(Labels("other", Now.AddYears(1)), Now));
        Assert.True(Keycloak.IsOutdated(Labels(Keycloak.ConfigDigest, Now.AddDays(30)), Now));
        Assert.True(Keycloak.IsOutdated(new Dictionary<string, string>(), Now));
    }

    [Fact]
    public void A_postgres_has_no_such_settings_and_is_never_outdated() => Assert.All(
        HostServiceImage.All.Where(i => i.Kind == HostServiceKind.Postgres),
        i => Assert.False(i.IsOutdated(new Dictionary<string, string>(), Now)));

    private static Dictionary<string, string> Labels(string digest, DateTimeOffset until) => new()
    {
        [HostServiceImage.ConfigLabel] = digest,
        [HostServiceImage.CertificateLabel] = until.ToString("O", CultureInfo.InvariantCulture),
    };
}
