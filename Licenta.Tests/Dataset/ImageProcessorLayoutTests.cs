using Licenta.Core.Dataset;
using SkiaSharp;

namespace Licenta.Tests.Dataset;

/// <summary>
/// <see cref="ImageProcessor.Layout"/> is what the evaluation tells the ML server about each
/// working copy (where the picture is, how large its source was). It must agree with what
/// <see cref="ImageProcessor.TryPrepare"/> really built.
/// </summary>
public sealed class ImageProcessorLayoutTests
{
    private const int Work = DatasetRules.WorkSize;

    /// <summary>A channel value above this is picture, not the black padding (edges of a resampled image are blended).</summary>
    private const int NonBlack = 8;

    public static TheoryData<int, int, int?> Cases()
    {
        (int Width, int Height)[] sizes =
        [
            (512, 512), (1024, 768), (768, 1024), (1920, 1080), (1600, 1200), (4000, 3000),
            (3000, 100), (100, 3000), (20, 16), (16, 20), (333, 777), (513, 512), (512, 513), (12000, 16), (16, 12000), (200, 199),
        ];
        var data = new TheoryData<int, int, int?>();
        foreach (var (width, height) in sizes)
        {
            for (var i = 0; i < Regions.Length; i++)
            {
                data.Add(width, height, i == 0 ? null : i);
            }
        }

        return data;
    }

    private static readonly RegionOfInterest?[] Regions =
    [
        null,
        new RegionOfInterest(0, 0, 10000, 10000),
        new RegionOfInterest(1000, 2000, 5000, 4000),
        new RegionOfInterest(2500, 2500, 500, 500),
        new RegionOfInterest(0, 0, 5000, 10000),
        new RegionOfInterest(7000, 0, 3000, 10000),
        new RegionOfInterest(123, 4567, 8765, 500),
        new RegionOfInterest(9500, 9500, 500, 500),
    ];

    private static (int X, int Y, int Width, int Height)? NonBlackBounds(SKBitmap work)
    {
        Assert.Equal(Work, work.Width);
        Assert.Equal(Work, work.Height);
        int left = Work, top = Work, right = -1, bottom = -1;
        var pixels = work.GetPixelSpan();
        for (var y = 0; y < Work; y++)
        {
            for (var x = 0; x < Work; x++)
            {
                var p = ((y * Work) + x) * 4;
                if (pixels[p] > NonBlack || pixels[p + 1] > NonBlack || pixels[p + 2] > NonBlack)
                {
                    left = Math.Min(left, x);
                    top = Math.Min(top, y);
                    right = Math.Max(right, x);
                    bottom = Math.Max(bottom, y);
                }
            }
        }

        return right < 0 ? null : (left, top, right - left + 1, bottom - top + 1);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void The_content_of_the_working_copy_lies_exactly_in_the_reported_rectangle(int width, int height, int? regionIndex)
    {
        var roi = regionIndex is { } i ? Regions[i] : null;
        using var source = TestImages.Solid(width, height, TestImages.White);
        Assert.Equal(ImageRejection.None, ImageProcessor.TryPrepare(TestImages.Png(source), roi, out var prepared));
        using var work = TestImages.Decode(prepared!.WorkPng);

        var layout = ImageProcessor.Layout(roi, prepared.Width, prepared.Height);

        var bounds = NonBlackBounds(work);
        Assert.NotNull(bounds);
        Assert.Equal((layout.X, layout.Y, layout.Width, layout.Height), bounds.Value);

        // Inside the rectangle the picture is bright (only its outermost ring may be blended), outside it is black.
        var pixels = work.GetPixelSpan();
        for (var y = layout.Y + 1; y < layout.Y + layout.Height - 1; y++)
        {
            for (var x = layout.X + 1; x < layout.X + layout.Width - 1; x++)
            {
                Assert.True(pixels[(((y * Work) + x) * 4)] > 200, $"({x},{y}) inside {layout} is not bright.");
            }
        }

        Assert.InRange(layout.X, 0, Work - 1);
        Assert.InRange(layout.Y, 0, Work - 1);
        Assert.InRange(layout.X + layout.Width, 1, Work);
        Assert.InRange(layout.Y + layout.Height, 1, Work);

        // The rectangle is as large as the picture can be and is centred.
        Assert.True(layout.Width == Work || layout.Height == Work);
        Assert.InRange(layout.X - (Work - layout.X - layout.Width), -1, 1);
        Assert.InRange(layout.Y - (Work - layout.Y - layout.Height), -1, 1);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void The_source_size_is_the_size_in_pixels_of_the_part_that_was_used(int width, int height, int? regionIndex)
    {
        var roi = regionIndex is { } i ? Regions[i] : null;

        var layout = ImageProcessor.Layout(roi, width, height);

        if (roi is not { } region)
        {
            Assert.Equal((width, height), (layout.SourceWidth, layout.SourceHeight));
            return;
        }

        // The region is widened to whole pixels: from the floor of its left edge to the ceiling of its right edge.
        var left = (long)width * region.X / RegionOfInterest.Full;
        var right = (((long)width * (region.X + region.Width)) + RegionOfInterest.Full - 1) / RegionOfInterest.Full;
        var top = (long)height * region.Y / RegionOfInterest.Full;
        var bottom = (((long)height * (region.Y + region.Height)) + RegionOfInterest.Full - 1) / RegionOfInterest.Full;

        // The production code does this in single precision, so a region edge that falls exactly on a
        // pixel boundary can be pushed one pixel outwards by rounding (4000 x 3000, region 2500/500: 150 -> 151).
        Assert.InRange(layout.SourceWidth, right - left, (right - left) + 2);
        Assert.InRange(layout.SourceHeight, bottom - top, (bottom - top) + 2);
        Assert.InRange(layout.SourceWidth, 1, width);
        Assert.InRange(layout.SourceHeight, 1, height);
    }

    [Fact]
    public void The_layout_keeps_the_proportions_of_the_used_part()
    {
        var wide = ImageProcessor.Layout(null, 1600, 900);
        var tall = ImageProcessor.Layout(null, 900, 1600);
        var square = ImageProcessor.Layout(null, 300, 300);

        Assert.Equal(new WorkLayout(1600, 900, 0, 112, 512, 288), wide);
        Assert.Equal(new WorkLayout(900, 1600, 112, 0, 288, 512), tall);
        Assert.Equal(new WorkLayout(300, 300, 0, 0, 512, 512), square);
    }

    [Fact]
    public void A_region_of_interest_changes_the_layout_to_that_of_the_region()
    {
        // The left half of a 1000 x 1000 picture is 500 x 1000: tall, so centred horizontally.
        var layout = ImageProcessor.Layout(new RegionOfInterest(0, 0, 5000, 10000), 1000, 1000);

        Assert.Equal(new WorkLayout(500, 1000, 128, 0, 256, 512), layout);
    }

    [Fact]
    public void A_region_that_is_not_valid_is_ignored_like_the_import_ignores_it()
    {
        var invalid = new RegionOfInterest(0, 0, 100, 100);
        using var source = TestImages.Solid(800, 400, TestImages.White);
        Assert.Equal(ImageRejection.None, ImageProcessor.TryPrepare(TestImages.Png(source), invalid, out var prepared));
        using var work = TestImages.Decode(prepared!.WorkPng);

        var layout = ImageProcessor.Layout(invalid, 800, 400);

        Assert.Equal(ImageProcessor.Layout(null, 800, 400), layout);
        var bounds = NonBlackBounds(work);
        Assert.Equal((layout.X, layout.Y, layout.Width, layout.Height), bounds);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-5, -5)]
    public void A_picture_without_size_does_not_break_the_layout(int width, int height)
    {
        var layout = ImageProcessor.Layout(null, width, height);

        Assert.Equal(new WorkLayout(1, 1, 0, 0, 512, 512), layout);
    }

    [Fact]
    public void A_picture_with_a_region_gives_the_same_layout_as_the_bitmap_that_was_drawn()
    {
        // Quadrants: where the region begins in the working copy is where its colour begins.
        using var source = TestImages.Quadrants(1000, 500);
        var roi = new RegionOfInterest(5000, 0, 5000, 10000);
        Assert.Equal(ImageRejection.None, ImageProcessor.TryPrepare(TestImages.Png(source), roi, out var prepared));
        using var work = TestImages.Decode(prepared!.WorkPng);

        var layout = ImageProcessor.Layout(roi, prepared.Width, prepared.Height);

        // The right half is green on top and yellow below.
        var top = work.GetPixel(layout.X + (layout.Width / 2), layout.Y + 4);
        var bottom = work.GetPixel(layout.X + (layout.Width / 2), layout.Y + layout.Height - 5);
        Assert.True(TestImages.IsClose(top, TestImages.Green, 12), $"{top}");
        Assert.True(TestImages.IsClose(bottom, TestImages.Yellow, 12), $"{bottom}");
        Assert.Equal((500, 500), (layout.SourceWidth, layout.SourceHeight));
    }
}
