using Licenta.Core.Dataset;
using SkiaSharp;

namespace Licenta.Tests.Dataset;

public sealed class PerceptualHashTests
{
    /// <summary>The fingerprint the way import computes it: of the 512 x 512 working copy.</summary>
    private static ulong HashOf(byte[] encoded)
    {
        var rejection = ImageProcessor.TryPrepare(encoded, null, out var prepared);
        Assert.Equal(ImageRejection.None, rejection);
        return Assert.IsType<PreparedImage>(prepared).PerceptualHash;
    }

    private static ulong HashOfBitmap(SKBitmap bitmap)
    {
        using var rgba = new SKBitmap(new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        Assert.True(bitmap.CopyTo(rgba, SKColorType.Rgba8888));
        return PerceptualHash.Compute(rgba.GetPixelSpan(), bitmap.Width, bitmap.Height);
    }

    [Fact]
    public void Identical_pictures_have_distance_zero()
    {
        using var bitmap = TestImages.Pattern(400, 300, 1);
        var png = TestImages.Png(bitmap);

        Assert.Equal(0, PerceptualHash.Distance(HashOf(png), HashOf(png)));
        Assert.Equal(HashOfBitmap(bitmap), HashOfBitmap(bitmap));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void The_same_picture_saved_as_jpeg_at_another_quality_stays_within_the_near_duplicate_distance(int seed)
    {
        using var bitmap = TestImages.Pattern(640, 480, seed);
        var original = HashOf(TestImages.Png(bitmap));

        foreach (var quality in new[] { 95, 70, 40 })
        {
            var recompressed = HashOf(TestImages.Jpeg(bitmap, quality));

            Assert.True(
                PerceptualHash.Distance(original, recompressed) <= SplitPlanner.NearDuplicateBits,
                $"Seed {seed}, quality {quality}: distance {PerceptualHash.Distance(original, recompressed)}.");
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void The_same_picture_at_another_size_stays_within_the_near_duplicate_distance(int seed)
    {
        using var bitmap = TestImages.Pattern(800, 600, seed);
        var original = HashOf(TestImages.Png(bitmap));

        foreach (var (width, height) in new[] { (400, 300), (200, 150), (1600, 1200) })
        {
            using var resized = TestImages.Resize(bitmap, width, height);
            var distance = PerceptualHash.Distance(original, HashOf(TestImages.Png(resized)));

            Assert.True(distance <= SplitPlanner.NearDuplicateBits, $"Seed {seed}, {width}x{height}: distance {distance}.");
        }
    }

    [Fact]
    public void Clearly_different_pictures_are_far_apart()
    {
        var hashes = Enumerable.Range(100, 8)
            .Select(seed =>
            {
                using var bitmap = TestImages.Pattern(512, 512, seed);
                return HashOf(TestImages.Png(bitmap));
            })
            .ToArray();

        for (var i = 0; i < hashes.Length; i++)
        {
            for (var j = i + 1; j < hashes.Length; j++)
            {
                var distance = PerceptualHash.Distance(hashes[i], hashes[j]);
                Assert.True(distance > 2 * SplitPlanner.NearDuplicateBits, $"Pictures {i} and {j}: distance {distance}.");
            }
        }
    }

    [Fact]
    public void A_picture_and_its_mirror_image_are_completely_different()
    {
        using var ramp = TestImages.Gradient(512, 512, leftToRight: true);
        using var mirrored = TestImages.Gradient(512, 512, leftToRight: false);

        var left = HashOfBitmap(ramp);
        var right = HashOfBitmap(mirrored);

        // A ramp brighter to the right has no cell brighter than its right neighbour; the mirror has all 64.
        Assert.Equal(0UL, left);
        Assert.Equal(ulong.MaxValue, right);
        Assert.Equal(64, PerceptualHash.Distance(left, right));
    }

    [Fact]
    public void A_flat_picture_has_an_all_zero_fingerprint()
    {
        using var flat = TestImages.Solid(64, 64, new SKColor(120, 80, 40));

        Assert.Equal(0UL, HashOfBitmap(flat));
    }

    [Fact]
    public void Distance_counts_the_differing_bits()
    {
        Assert.Equal(0, PerceptualHash.Distance(0x1234UL, 0x1234UL));
        Assert.Equal(1, PerceptualHash.Distance(0UL, 1UL));
        Assert.Equal(64, PerceptualHash.Distance(0UL, ulong.MaxValue));
        Assert.Equal(PerceptualHash.Distance(5UL, 9UL), PerceptualHash.Distance(9UL, 5UL));
    }

    [Theory]
    [InlineData(8, 8)]
    [InlineData(9, 7)]
    [InlineData(1, 1)]
    [InlineData(0, 0)]
    public void A_picture_too_small_for_the_grid_is_refused(int width, int height)
    {
        var pixels = new byte[Math.Max(width * height * 4, 0)];

        Assert.Throws<ArgumentException>(() => PerceptualHash.Compute(pixels, width, height));
    }

    [Fact]
    public void A_buffer_shorter_than_the_picture_is_refused()
    {
        var pixels = new byte[(64 * 64 * 4) - 1];

        Assert.Throws<ArgumentException>(() => PerceptualHash.Compute(pixels, 64, 64));
    }

    [Fact]
    public void The_smallest_accepted_picture_has_a_fingerprint()
    {
        var pixels = new byte[9 * 8 * 4];

        Assert.Equal(0UL, PerceptualHash.Compute(pixels, 9, 8));
    }
}
