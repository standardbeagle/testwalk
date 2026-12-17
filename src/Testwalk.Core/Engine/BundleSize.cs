using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using Testwalk.Reports;

namespace Testwalk.Engine;

/// <summary>One file of a bundle, by its path under the bundle's directory, and its size gzipped at level 6.</summary>
public sealed record BundleFile(string Path, long GzipBytes);

/// <summary>A bundle's files, largest first, and the sum of their gzip sizes.</summary>
public sealed record BundleMeasure(long GzipBytes, ImmutableArray<BundleFile> Files);

/// <summary>
/// Measures a tier's <c>bundle</c>: the <c>.js</c> and <c>.css</c> files under its directory, each
/// gzipped at level 6 (what <c>gzip -6</c> and most servers send) into a counter, never to disk.
///
/// <para>This is the one walk of a directory tree in v2's sources. Everything else that asks what a
/// repository holds asks git, but a bundle is the build's output, which is not tracked: there is
/// no index to read it from. The walk is bounded to the declared directory, and links are not
/// followed, so a link back up the tree cannot make it endless.</para>
/// </summary>
public static class BundleSize
{
    private const int GzipLevel = 6;

    private static readonly string[] Extensions = [".js", ".css"];

    /// <summary>Measures <paramref name="limit"/>'s directory under <paramref name="repo"/>.</summary>
    public static BundleMeasure Measure(string repo, BundleLimit limit)
    {
        var directory = Path.Combine(repo, limit.Directory);
        if (!Directory.Exists(directory))
            throw new CheckUnreadableException($"bundle '{limit.Directory}' is not a directory in the repository: the build that writes it has not run, or wrote it elsewhere");
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        var files = Directory.EnumerateFiles(directory, "*", options)
            .Where(f => Extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .Select(f => new BundleFile(Path.GetRelativePath(directory, f).Replace('\\', '/'), GzipBytes(f)))
            .OrderByDescending(f => f.GzipBytes).ThenBy(f => f.Path, StringComparer.Ordinal)
            .ToImmutableArray();
        if (files.IsEmpty)
            throw new CheckUnreadableException($"bundle '{limit.Directory}' holds no .js or .css file, so its size would judge nothing");
        return new BundleMeasure(files.Sum(f => f.GzipBytes), files);
    }

    /// <summary>A size as findings print it, in the units the plan writes (B, kB, MB; 1000 apart).</summary>
    public static string Size(long bytes) => bytes switch
    {
        < 1000 => bytes.ToString(CultureInfo.InvariantCulture) + " B",
        < 1000 * 1000 => (bytes / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " kB",
        _ => (bytes / 1000.0 / 1000.0).ToString("0.00", CultureInfo.InvariantCulture) + " MB",
    };

    private static long GzipBytes(string path)
    {
        var counter = new ByteCounter();
        using (var file = File.OpenRead(path))
        using (var gzip = new GZipStream(counter, new ZLibCompressionOptions { CompressionLevel = GzipLevel }, leaveOpen: true))
            file.CopyTo(gzip);
        return counter.Length;
    }

    // A sink that keeps only how many bytes were written to it.
    private sealed class ByteCounter : Stream
    {
        private long _length;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;

        public override long Position
        {
            get => _length;
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => _length += count;

        public override void Write(ReadOnlySpan<byte> buffer) => _length += buffer.Length;

        public override void Flush()
        {
            // Nothing is buffered: a count is all it holds.
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
