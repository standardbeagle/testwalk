using Testwalk.Reports;
using Testwalk.Engine;

namespace Testwalk.Tests;

[Trait("Tier", "Unit")]
public sealed class BundleSizeTests : IDisposable
{
    private readonly string _repo = Directory.CreateTempSubdirectory("worktrack-bundle-").FullName;

    public void Dispose() => Directory.Delete(_repo, recursive: true);

    private void Write(string relative, byte[] bytes)
    {
        var path = Path.Combine(_repo, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private static byte[] Noise(int length)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        return bytes;
    }

    // Noise does not compress and repetition does, so the order says the sizes are gzip's, not the files'.
    [Fact]
    public void The_js_and_css_under_the_directory_are_measured_gzipped_largest_first()
    {
        Write("dist/assets/app.js", Noise(4000));
        Write("dist/site.css", Noise(1500));
        Write("dist/vendor.js", new byte[200_000]);
        Write("dist/app.js.map", Noise(9000));
        Write("dist/index.html", Noise(9000));

        var measure = BundleSize.Measure(_repo, new BundleLimit("dist", 1));

        Assert.Equal(["assets/app.js", "site.css", "vendor.js"], measure.Files.Select(f => f.Path));
        Assert.InRange(measure.Files[0].GzipBytes, 4000, 4100);
        Assert.InRange(measure.Files[2].GzipBytes, 1, 1000);
        Assert.Equal(measure.Files.Sum(f => f.GzipBytes), measure.GzipBytes);
    }

    // A link back up the tree would make a walk that follows links endless.
    [Fact]
    public void A_link_inside_the_directory_is_not_followed()
    {
        Write("dist/app.js", Noise(100));
        Directory.CreateSymbolicLink(Path.Combine(_repo, "dist", "loop"), Path.Combine(_repo, "dist"));
        File.CreateSymbolicLink(Path.Combine(_repo, "dist", "alias.js"), Path.Combine(_repo, "dist", "app.js"));

        Assert.Equal(["app.js"], BundleSize.Measure(_repo, new BundleLimit("dist", 1)).Files.Select(f => f.Path));
    }

    [Fact]
    public void A_directory_that_is_missing_or_holds_no_bundle_is_unreadable()
    {
        Assert.Contains("bundle 'dist' is not a directory in the repository",
            Assert.Throws<CheckUnreadableException>(() => BundleSize.Measure(_repo, new BundleLimit("dist", 1))).Message);

        Write("dist/index.html", Noise(10));
        Assert.Contains("bundle 'dist' holds no .js or .css file",
            Assert.Throws<CheckUnreadableException>(() => BundleSize.Measure(_repo, new BundleLimit("dist", 1))).Message);
    }

    [Theory]
    [InlineData(999, "999 B")]
    [InlineData(1000, "1.0 kB")]
    [InlineData(212_345, "212.3 kB")]
    [InlineData(2_500_000, "2.50 MB")]
    public void A_size_prints_in_the_plan_s_units(long bytes, string text) => Assert.Equal(text, BundleSize.Size(bytes));
}
