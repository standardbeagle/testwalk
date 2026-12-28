using System.Formats.Tar;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Testwalk.Engine;

/// <summary>
/// What lets the test Keycloak be its own https sign-in provider: a public-looking name that leads the container to itself, a
/// server certificate for that name, and the authority that signed it among those Keycloak trusts. A test can then have
/// Keycloak import an OIDC provider from an https issuer with no internet.
/// <para>Certificate and authority are made for one container and go straight into it (<see cref="Files"/>): the authority's key is
/// dropped once it has signed, and the server's is a file only Keycloak's user reads. Neither is written outside the
/// container, nor in an argv or a message.</para>
/// </summary>
public static class KeycloakTls
{
    /// <summary>
    /// The name, which only the container resolves (<c>--add-host</c>): under a domain of this project's own and with no DNS entry, since a
    /// product may refuse an issuer on a reserved name (<c>.test</c>, <c>.internal</c>) or with a port.
    /// </summary>
    public const string Host = "sso-provider.standardbeagle.com";

    /// <summary>The directory in the container <see cref="Files"/> unpacks in.</summary>
    public const string Directory = "/opt/keycloak/conf";

    public const string CertificatePath = $"{Directory}/{CertificateFile}";
    public const string KeyPath = $"{Directory}/{KeyFile}";

    /// <summary>The authority, in the directory Keycloak adds to the JVM's public ones when it starts.</summary>
    public const string AuthorityPath = $"{Directory}/{AuthorityFile}";

    private const string CertificateFile = "testwalk-tls.pem";
    private const string KeyFile = "testwalk-tls.key";
    private const string AuthorityFile = "truststores/testwalk-ca.pem";

    /// <summary>How long a certificate lasts: a new one needs a new container, which takes every realm in the old one with it.</summary>
    private const int Years = 10;

    // The user Keycloak's image runs as.
    private const int KeycloakUser = 1000;

    /// <summary>A new authority and server certificate as a tar for <c>docker cp -</c>, and when they expire. The tar holds a private key: it goes to docker's standard input and nowhere else.</summary>
    public static (string Tar, DateTimeOffset Until) Files(DateTimeOffset now)
    {
        // A day back, for a container whose clock is behind.
        var (from, until) = (now.AddDays(-1), now.AddYears(Years));
        using var authorityKey = RSA.Create(2048);
        var authorityRequest = new CertificateRequest("CN=testwalk test authority", authorityKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        authorityRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        authorityRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var authority = authorityRequest.CreateSelfSigned(from, until);

        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={Host}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(Host);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var certificate = request.Create(authority, from, until, RandomNumberGenerator.GetBytes(16));

        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Ustar, leaveOpen: true))
        {
            Add(writer, CertificateFile, certificate.ExportCertificatePem());
            Add(writer, KeyFile, key.ExportPkcs8PrivateKeyPem());
            Add(writer, AuthorityFile, authority.ExportCertificatePem());
        }
        // Names, octal numbers and PEM: a tar of ASCII alone, which docker's standard input takes as text.
        return (Encoding.ASCII.GetString(tar.ToArray()), until);
    }

    private static void Add(TarWriter writer, string name, string pem) => writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name)
    {
        Uid = KeycloakUser,
        Mode = UnixFileMode.UserRead,
        DataStream = new MemoryStream(Encoding.ASCII.GetBytes(pem + "\n")),
    });
}
