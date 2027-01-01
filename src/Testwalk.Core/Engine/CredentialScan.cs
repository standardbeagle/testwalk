using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using Testwalk.Reports;

namespace Testwalk.Engine;

/// <summary>
/// Looks for every secret the run holds (<see cref="RunValues.Secrets"/>) in what the run leaves
/// behind: each process's output as the runner kept it (all it can ever quote), each tier's
/// reports and route records, and the logs at the top of the repository's <c>.tman/</c>, where
/// tman keeps the console of the command that ran this one. Only the logs: tman holds its
/// <c>&lt;alias&gt;.lock</c> there exclusively for as long as this run lives. A hit is a finding naming the place
/// and the secret's name; the value is never written anywhere, and <see cref="Redact(CheckResult)"/>
/// takes it out of the run's own answer, which may quote an output that held it.
///
/// <para>A secret is matched byte for byte. <see cref="RunValues.Hold"/> refuses one with a
/// character JSON or XML would escape, so the bytes a report holds are the bytes looked for.</para>
/// </summary>
public sealed class CredentialScan(RunValues values)
{
    private const int ChunkBytes = 64 * 1024;

    private readonly Lock _gate = new();
    private readonly List<(string Where, string Secret)> _hits = [];

    /// <summary>Looks in <paramref name="text"/>, which <paramref name="where"/> names.</summary>
    public void Text(string where, string text)
    {
        foreach (var secret in values.Secrets)
            if (text.Contains(secret.Value, StringComparison.Ordinal)) Hit(where, secret.Name);
    }

    /// <summary>Looks in every file at the top of <paramref name="directory"/> that <paramref name="pattern"/> matches, if it is there, each named by <paramref name="where"/>.</summary>
    public void FilesIn(string directory, string pattern, Func<string, string> where)
    {
        if (values.Secrets.IsEmpty || !Directory.Exists(directory)) return;
        foreach (var path in Directory.GetFiles(directory, pattern, SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal))
            File(where(Path.GetFileName(path)), path);
    }

    /// <summary>Looks in <paramref name="path"/>, if it is there, read in chunks so its size never matters.</summary>
    public void File(string where, string path)
    {
        if (values.Secrets.IsEmpty || !System.IO.File.Exists(path)) return;
        using var file = System.IO.File.OpenRead(path);
        foreach (var secret in In(file, Held)) Hit(where, secret);
    }

    /// <summary>
    /// Why <paramref name="path"/>, named <paramref name="name"/>, may not be kept after the run: it holds a secret, or what it holds cannot
    /// be looked into. Null when it may. A zip file (a Playwright trace) is looked into entry by entry. This is no finding of the run.
    /// </summary>
    public string? Withholds(string name, string path)
    {
        const string secret = "holding a secret", closed = "that cannot be checked for secrets";
        if (values.Secrets.IsEmpty) return null;
        if (values.Secrets.Any(s => name.Contains(s.Value, StringComparison.Ordinal))) return secret;
        using var file = System.IO.File.OpenRead(path);
        var held = In(file, [.. Held, EmbeddedZip]);
        if (held.Any(h => h != EmbeddedZip.Name)) return secret;
        if (!held.IsEmpty) return closed;
        file.Position = 0;
        switch (PackedAs(file))
        {
            case Packing.None: return null;
            case Packing.Other: return closed;
        }
        try
        {
            file.Position = 0;
            using var zip = new ZipArchive(file, ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                using (var start = entry.Open())
                    if (PackedAs(start) != Packing.None) return closed;
                using var content = entry.Open();
                if (!In(content, Held).IsEmpty) return secret;
            }
            return null;
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException)
        {
            return closed;
        }
    }

    // Playwright's HTML report carries its data so: a zip in base64, which shows none of what it holds.
    private static readonly RunSecret EmbeddedZip = new("", "data:application/zip;base64,");

    private ImmutableArray<RunSecret> Held => values.Secrets;

    private enum Packing { None, Zip, Other }

    // By its first bytes, never its name: gzip, zstd, xz, bzip2 and 7z hide a value as zip does, and only zip is opened.
    private static Packing PackedAs(Stream content)
    {
        Span<byte> first = stackalloc byte[4];
        first = first[..content.ReadAtLeast(first, first.Length, throwOnEndOfStream: false)];
        if (first.StartsWith("PK\x03\x04"u8)) return Packing.Zip;
        ReadOnlySpan<byte> gzip = [0x1f, 0x8b], zstd = [0x28, 0xb5, 0x2f, 0xfd], xz = [0xfd, 0x37, 0x7a, 0x58], sevenZip = [0x37, 0x7a, 0xbc, 0xaf];
        return first.StartsWith(gzip) || first.StartsWith(zstd) || first.StartsWith(xz) || first.StartsWith(sevenZip) || first.StartsWith("BZh"u8)
            ? Packing.Other
            : Packing.None;
    }

    /// <summary>The names of those of <paramref name="wanted"/> that <paramref name="content"/>, read to its end, holds.</summary>
    private static ImmutableArray<string> In(Stream content, ImmutableArray<RunSecret> wanted)
    {
        var secrets = wanted.Select(s => (s.Name, Bytes: Encoding.UTF8.GetBytes(s.Value))).ToArray();
        var found = new bool[secrets.Length];
        // Each chunk is read after the last (longest - 1) bytes of the one before, so a value split across two is still whole.
        var carry = secrets.Max(s => s.Bytes.Length) - 1;
        var buffer = new byte[carry + ChunkBytes];
        var kept = 0;
        int read;
        while ((read = content.Read(buffer, kept, ChunkBytes)) > 0)
        {
            var window = buffer.AsSpan(0, kept + read);
            for (var i = 0; i < secrets.Length; i++)
                found[i] |= window.IndexOf(secrets[i].Bytes) >= 0;
            kept = Math.Min(carry, window.Length);
            window[^kept..].CopyTo(buffer);
        }
        return [.. secrets.Where((_, i) => found[i]).Select(s => s.Name)];
    }

    /// <summary>One finding per place and secret, in the order they were found.</summary>
    public ImmutableArray<Finding> Findings()
    {
        lock (_gate)
            return
            [
                .. _hits.Select(h => new Finding("credentials", $"{h.Where} holds the secret {h.Secret}",
                    "find what printed or wrote it and stop it (a logged connection string, a dumped environment); the value is never quoted here")),
            ];
    }

    /// <summary><paramref name="result"/> with every secret's value replaced by its name.</summary>
    public CheckResult Redact(CheckResult result) => result switch
    {
        CheckResult.Fail fail => fail with { Findings = [.. fail.Findings.Select(f => f with { Message = Redact(f.Message), Fix = Redact(f.Fix) })] },
        CheckResult.Unreadable u => u with { Reason = Redact(u.Reason) },
        CheckResult.Vacuous v => v with { Reason = Redact(v.Reason) },
        CheckResult.Missing m => m with { Reason = Redact(m.Reason) },
        CheckResult.Stopped s => s with { Reason = Redact(s.Reason) },
        CheckResult.HostBusy b => b with { Findings = [.. b.Findings.Select(f => f with { Message = Redact(f.Message), Fix = Redact(f.Fix) })], Reason = Redact(b.Reason) },
        _ => result,
    };

    /// <summary><paramref name="text"/> with every secret's value replaced by its name.</summary>
    public string Redact(string text)
    {
        foreach (var secret in values.Secrets) text = text.Replace(secret.Value, $"<{secret.Name}>", StringComparison.Ordinal);
        return text;
    }

    // The server's output is scanned when it exits, which may be on another thread than the tiers'.
    private void Hit(string where, string secret)
    {
        lock (_gate)
            if (!_hits.Contains((where, secret))) _hits.Add((where, secret));
    }
}
