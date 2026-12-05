using Licenta.Core.Dataset;
using SkiaSharp;

namespace Licenta.Tests.Dataset;

public sealed class ImageProcessorTests
{
    private static ImageRejection Prepare(byte[] content, RegionOfInterest? roi, out PreparedImage? prepared) =>
        ImageProcessor.TryPrepare(content, roi, out prepared);

    private static PreparedImage Accept(byte[] content, RegionOfInterest? roi = null)
    {
        var rejection = Prepare(content, roi, out var prepared);
        Assert.Equal(ImageRejection.None, rejection);
        return Assert.IsType<PreparedImage>(prepared);
    }

    private static SKColor PixelAt(SKBitmap bitmap, int x, int y) => bitmap.GetPixel(x, y);

    private static void AssertColor(SKBitmap bitmap, int x, int y, SKColor expected, int tolerance = 12)
    {
        var actual = PixelAt(bitmap, x, y);
        Assert.True(TestImages.IsClose(actual, expected, tolerance), $"Pixel ({x},{y}) is {actual}, expected about {expected}.");
    }

    // ----- format detection from the content -----

    [Theory]
    [InlineData(SKEncodedImageFormat.Png, ImageFormat.Png)]
    [InlineData(SKEncodedImageFormat.Jpeg, ImageFormat.Jpeg)]
    [InlineData(SKEncodedImageFormat.Webp, ImageFormat.Webp)]
    public void Each_accepted_format_is_detected_from_the_content(SKEncodedImageFormat encoded, ImageFormat expected)
    {
        using var bitmap = TestImages.Quadrants(120, 80);

        var prepared = Accept(TestImages.Encode(bitmap, encoded, 95));

        Assert.Equal(expected, prepared.Format);
        Assert.Equal(120, prepared.Width);
        Assert.Equal(80, prepared.Height);
    }

    [Fact]
    public void A_bmp_is_accepted()
    {
        using var bitmap = TestImages.Quadrants(64, 48);

        var prepared = Accept(TestImages.Bmp(bitmap));

        Assert.Equal(ImageFormat.Bmp, prepared.Format);
        Assert.Equal(64, prepared.Width);
        Assert.Equal(48, prepared.Height);
    }

    [Fact]
    public void A_gif_is_rejected_as_an_unknown_format()
    {
        Assert.Equal(ImageRejection.UnknownFormat, Prepare(TestImages.TinyGif, null, out var prepared));
        Assert.Null(prepared);
    }

    [Fact]
    public void Random_bytes_are_rejected_as_an_unknown_format()
    {
        var bytes = new byte[5000];
        new Random(1).NextBytes(bytes);

        Assert.Equal(ImageRejection.UnknownFormat, Prepare(bytes, null, out var prepared));
        Assert.Null(prepared);
    }

    [Fact]
    public void Text_that_looks_like_an_image_name_is_not_an_image()
    {
        Assert.Equal(ImageRejection.UnknownFormat, Prepare("photo.jpg"u8.ToArray(), null, out _));
        Assert.Equal(ImageRejection.UnknownFormat, Prepare("<svg xmlns='http://www.w3.org/2000/svg' width='64' height='64'/>"u8.ToArray(), null, out _));
    }

    [Fact]
    public void An_empty_file_is_rejected_for_its_size()
    {
        Assert.Equal(ImageRejection.FileSize, Prepare([], null, out var prepared));
        Assert.Null(prepared);
    }

    [Fact]
    public void A_file_over_the_byte_limit_is_rejected_for_its_size_without_being_decoded()
    {
        var huge = new byte[DatasetRules.MaxImageFileBytes + 1];

        Assert.Equal(ImageRejection.FileSize, Prepare(huge, null, out var prepared));
        Assert.Null(prepared);
    }

    [Fact]
    public void A_null_content_is_an_argument_error()
    {
        Assert.Throws<ArgumentNullException>(() => ImageProcessor.TryPrepare(null!, null, out _));
    }

    // ----- corrupt and dimension limits -----

    [Theory]
    [InlineData(SKEncodedImageFormat.Png)]
    [InlineData(SKEncodedImageFormat.Jpeg)]
    public void A_truncated_file_is_corrupt(SKEncodedImageFormat format)
    {
        using var noise = TestImages.Noise(300, 300, 5);
        var whole = TestImages.Encode(noise, format, 90);
        var truncated = whole[..(whole.Length * 6 / 10)];

        Assert.Equal(ImageRejection.Corrupt, Prepare(truncated, null, out var prepared));
        Assert.Null(prepared);
    }

    [Fact]
    public void A_picture_of_15_pixels_is_too_small()
    {
        using var narrow = TestImages.Solid(15, 100, TestImages.Red);
        using var low = TestImages.Solid(100, 15, TestImages.Red);

        Assert.Equal(ImageRejection.Dimensions, Prepare(TestImages.Png(narrow), null, out _));
        Assert.Equal(ImageRejection.Dimensions, Prepare(TestImages.Png(low), null, out _));
    }

    [Fact]
    public void A_picture_of_16_pixels_is_the_smallest_accepted()
    {
        using var bitmap = TestImages.Solid(16, 16, TestImages.Green);

        var prepared = Accept(TestImages.Png(bitmap));

        Assert.Equal(16, prepared.Width);
        Assert.Equal(16, prepared.Height);
    }

    [Theory]
    [InlineData(12001, 16)]
    [InlineData(16, 12001)]
    [InlineData(30000, 20)]
    [InlineData(6400, 6400)]
    [InlineData(8000, 5001)]
    public void A_header_that_claims_too_large_a_picture_is_rejected_before_any_pixel_is_decoded(int width, int height)
    {
        // A small valid PNG whose header was rewritten to claim a huge size: if the sizes were not
        // checked first, decoding would try to allocate gigabytes.
        using var small = TestImages.Solid(32, 32, TestImages.Red);
        var forged = TestImages.WithPngSize(TestImages.Png(small), width, height);

        Assert.Equal(ImageRejection.Dimensions, Prepare(forged, null, out var prepared));
        Assert.Null(prepared);
    }

    [Fact]
    public void A_real_picture_just_over_the_side_limit_is_rejected()
    {
        using var wide = TestImages.Solid(12001, 16, TestImages.Blue);

        Assert.Equal(ImageRejection.Dimensions, Prepare(TestImages.Png(wide), null, out _));
    }

    // ----- output -----

    [Theory]
    [InlineData(200, 100)]
    [InlineData(100, 200)]
    [InlineData(512, 512)]
    [InlineData(1000, 1000)]
    [InlineData(2000, 40)]
    [InlineData(40, 2000)]
    [InlineData(16, 16)]
    public void The_working_copy_is_always_a_valid_512_by_512_png(int width, int height)
    {
        using var bitmap = TestImages.Pattern(width, height, 3);

        var prepared = Accept(TestImages.Png(bitmap));

        using var data = SKData.CreateCopy(prepared.WorkPng);
        using var codec = SKCodec.Create(data);
        Assert.NotNull(codec);
        Assert.Equal(SKEncodedImageFormat.Png, codec.EncodedFormat);
        Assert.Equal(512, codec.Info.Width);
        Assert.Equal(512, codec.Info.Height);
        using var decoded = TestImages.Decode(prepared.WorkPng);
        Assert.Equal(512, decoded.Width);
        Assert.Equal(512, decoded.Height);
    }

    [Theory]
    [InlineData(12000, 16)]
    [InlineData(16, 12000)]
    public void The_thinnest_allowed_pictures_still_give_a_valid_working_copy(int width, int height)
    {
        using var bitmap = TestImages.Solid(width, height, TestImages.White);

        var prepared = Accept(TestImages.Png(bitmap));

        using var work = TestImages.Decode(prepared.WorkPng);
        Assert.Equal(512, work.Width);
        Assert.Equal(512, work.Height);
        Assert.Equal(width, prepared.Width);
        Assert.Equal(height, prepared.Height);

        // A single row (or column) of the picture is visible, in the middle.
        var visible = Enumerable.Range(253, 6).Count(i => work.GetPixel(256, i).Red > 200 || work.GetPixel(i, 256).Red > 200);
        Assert.InRange(visible, 1, 3);
        Assert.True(TestImages.IsClose(work.GetPixel(2, 2), TestImages.Black, 0));
    }

    [Fact]
    public void A_bmp_that_claims_a_huge_size_is_not_decoded()
    {
        using var small = TestImages.Solid(32, 32, TestImages.Red);
        var forged = TestImages.Bmp(small);
        BitConverter.TryWriteBytes(forged.AsSpan(18), 100_000);
        BitConverter.TryWriteBytes(forged.AsSpan(22), 100_000);

        var rejection = Prepare(forged, null, out var prepared);

        Assert.NotEqual(ImageRejection.None, rejection);
        Assert.Null(prepared);
    }

    [Fact]
    public void A_truncated_webp_is_corrupt_or_unknown_but_never_accepted()
    {
        using var noise = TestImages.Noise(300, 300, 2);
        var whole = TestImages.Encode(noise, SKEncodedImageFormat.Webp, 95);

        var rejection = Prepare(whole[..(whole.Length / 2)], null, out var prepared);

        Assert.NotEqual(ImageRejection.None, rejection);
        Assert.Null(prepared);
    }

    [Fact]
    public void A_wide_picture_is_centred_with_black_bars_above_and_below()
    {
        using var bitmap = TestImages.Solid(200, 100, TestImages.Red);

        var prepared = Accept(TestImages.Png(bitmap));

        using var work = TestImages.Decode(prepared.WorkPng);

        // 200 x 100 scaled to 512 x 256: rows 128..383 hold the picture.
        AssertColor(work, 256, 20, TestImages.Black, 0);
        AssertColor(work, 256, 125, TestImages.Black, 0);
        AssertColor(work, 256, 131, TestImages.Red);
        AssertColor(work, 256, 256, TestImages.Red);
        AssertColor(work, 256, 380, TestImages.Red);
        AssertColor(work, 256, 387, TestImages.Black, 0);
        AssertColor(work, 256, 500, TestImages.Black, 0);
        AssertColor(work, 2, 256, TestImages.Red);
        AssertColor(work, 509, 256, TestImages.Red);
    }

    [Fact]
    public void A_tall_picture_is_centred_with_black_bars_left_and_right()
    {
        using var bitmap = TestImages.Solid(100, 200, TestImages.Blue);

        var prepared = Accept(TestImages.Png(bitmap));

        using var work = TestImages.Decode(prepared.WorkPng);

        AssertColor(work, 20, 256, TestImages.Black, 0);
        AssertColor(work, 125, 256, TestImages.Black, 0);
        AssertColor(work, 131, 256, TestImages.Blue);
        AssertColor(work, 256, 256, TestImages.Blue);
        AssertColor(work, 380, 256, TestImages.Blue);
        AssertColor(work, 387, 256, TestImages.Black, 0);
        AssertColor(work, 500, 256, TestImages.Black, 0);
        AssertColor(work, 256, 2, TestImages.Blue);
        AssertColor(work, 256, 509, TestImages.Blue);
    }

    [Fact]
    public void A_square_picture_fills_the_whole_working_copy()
    {
        using var bitmap = TestImages.Solid(300, 300, TestImages.Green);

        var prepared = Accept(TestImages.Png(bitmap));

        using var work = TestImages.Decode(prepared.WorkPng);
        foreach (var (x, y) in new[] { (0, 0), (511, 0), (0, 511), (511, 511), (256, 256) })
        {
            AssertColor(work, x, y, TestImages.Green);
        }
    }

    [Fact]
    public void A_small_picture_is_enlarged_not_left_small()
    {
        using var bitmap = TestImages.Solid(32, 32, TestImages.Yellow);

        var prepared = Accept(TestImages.Png(bitmap));

        using var work = TestImages.Decode(prepared.WorkPng);
        AssertColor(work, 1, 1, TestImages.Yellow);
        AssertColor(work, 510, 510, TestImages.Yellow);
    }

    [Fact]
    public void Transparency_ends_up_on_black()
    {
        using var transparent = TestImages.Solid(64, 64, SKColors.Transparent);
        using var half = TestImages.Solid(64, 64, new SKColor(255, 0, 0, 128));

        using var fromTransparent = TestImages.Decode(Accept(TestImages.Png(transparent)).WorkPng);
        using var fromHalf = TestImages.Decode(Accept(TestImages.Png(half)).WorkPng);

        AssertColor(fromTransparent, 256, 256, TestImages.Black, 2);
        Assert.Equal(255, PixelAt(fromTransparent, 256, 256).Alpha);

        // Half red over black: about (128, 0, 0), fully opaque.
        var middle = PixelAt(fromHalf, 256, 256);
        Assert.InRange(middle.Red, 110, 146);
        Assert.Equal(0, middle.Green);
        Assert.Equal(0, middle.Blue);
        Assert.Equal(255, middle.Alpha);
    }

    // ----- region of interest -----

    [Fact]
    public void The_region_of_interest_selects_the_expected_quadrant()
    {
        using var bitmap = TestImages.Quadrants(1000, 1000);
        var png = TestImages.Png(bitmap);

        var cases = new (RegionOfInterest Roi, SKColor Expected)[]
        {
            (new RegionOfInterest(0, 0, 5000, 5000), TestImages.Red),
            (new RegionOfInterest(5000, 0, 5000, 5000), TestImages.Green),
            (new RegionOfInterest(0, 5000, 5000, 5000), TestImages.Blue),
            (new RegionOfInterest(5000, 5000, 5000, 5000), TestImages.Yellow),
        };

        foreach (var (roi, expected) in cases)
        {
            using var work = TestImages.Decode(Accept(png, roi).WorkPng);
            foreach (var (x, y) in new[] { (3, 3), (508, 3), (3, 508), (508, 508), (256, 256) })
            {
                AssertColor(work, x, y, expected);
            }
        }
    }

    [Fact]
    public void The_region_is_cut_after_the_picture_is_turned_upright_and_keeps_its_proportions()
    {
        using var bitmap = TestImages.Quadrants(1000, 1000);

        // The top half of the picture, full width: 1000 x 500, so 512 x 256 with bars.
        var prepared = Accept(TestImages.Png(bitmap), new RegionOfInterest(0, 0, 10000, 5000));

        using var work = TestImages.Decode(prepared.WorkPng);
        AssertColor(work, 256, 50, TestImages.Black, 0);
        AssertColor(work, 256, 460, TestImages.Black, 0);
        AssertColor(work, 100, 256, TestImages.Red);
        AssertColor(work, 400, 256, TestImages.Green);
        Assert.Equal(1000, prepared.Width);
        Assert.Equal(1000, prepared.Height);
    }

    [Fact]
    public void An_invalid_region_is_ignored_and_the_whole_picture_is_used()
    {
        using var bitmap = TestImages.Quadrants(400, 400);
        var png = TestImages.Png(bitmap);

        using var work = TestImages.Decode(Accept(png, new RegionOfInterest(int.MaxValue, 0, 500, 500)).WorkPng);

        AssertColor(work, 3, 3, TestImages.Red);
        AssertColor(work, 508, 3, TestImages.Green);
        AssertColor(work, 3, 508, TestImages.Blue);
        AssertColor(work, 508, 508, TestImages.Yellow);
    }

    [Fact]
    public void A_minimal_region_on_a_small_picture_does_not_fail()
    {
        using var bitmap = TestImages.Quadrants(16, 16);

        var rejection = Prepare(TestImages.Png(bitmap), new RegionOfInterest(9500, 9500, 500, 500), out var prepared);

        Assert.Equal(ImageRejection.None, rejection);
        Assert.NotNull(prepared);
    }

    // ----- EXIF orientation -----

    [Fact]
    public void The_exif_orientation_is_applied_and_the_reported_size_is_the_upright_one()
    {
        // Stored 200 x 100: red on the left, blue on the right. Orientation 6 means the picture
        // must be turned a quarter clockwise to be upright: 100 x 200, red on top, blue below.
        using var stored = TestImages.Solid(200, 100, TestImages.Red);
        using (var canvas = new SKCanvas(stored))
        using (var paint = new SKPaint { Color = TestImages.Blue })
        {
            canvas.DrawRect(100, 0, 100, 100, paint);
        }

        var jpeg = TestImages.WithExifOrientation(TestImages.Jpeg(stored, 95), 6);

        var prepared = Accept(jpeg);

        Assert.Equal(100, prepared.Width);
        Assert.Equal(200, prepared.Height);
        using var work = TestImages.Decode(prepared.WorkPng);
        AssertColor(work, 256, 40, TestImages.Red, 30);
        AssertColor(work, 256, 470, TestImages.Blue, 30);
        AssertColor(work, 20, 256, TestImages.Black, 0);
    }

    [Fact]
    public void Without_an_orientation_the_size_is_the_stored_one()
    {
        using var stored = TestImages.Solid(200, 100, TestImages.Red);

        var prepared = Accept(TestImages.Jpeg(stored, 95));

        Assert.Equal(200, prepared.Width);
        Assert.Equal(100, prepared.Height);
    }

    // ----- fingerprint through the pipeline -----

    [Fact]
    public void The_fingerprint_is_that_of_the_working_copy()
    {
        using var bitmap = TestImages.Pattern(400, 300, 11);

        var prepared = Accept(TestImages.Png(bitmap));

        using var work = TestImages.Decode(prepared.WorkPng);
        using var rgba = new SKBitmap(new SKImageInfo(512, 512, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        Assert.True(work.CopyTo(rgba, SKColorType.Rgba8888));
        Assert.Equal(PerceptualHash.Compute(rgba.GetPixelSpan(), 512, 512), prepared.PerceptualHash);
    }

    // ----- camera frames -----

    [Fact]
    public void A_camera_frame_survives_the_round_trip_through_png()
    {
        const int Width = 32;
        const int Height = 24;
        var bgra = new byte[Width * Height * 4];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var p = ((y * Width) + x) * 4;
                bgra[p] = (byte)(x * 7);       // blue
                bgra[p + 1] = (byte)(y * 9);   // green
                bgra[p + 2] = 100;             // red
                bgra[p + 3] = 255;
            }
        }

        var png = ImageProcessor.EncodeFrame(new CameraFrame(Width, Height, bgra));

        Assert.NotNull(png);
        using var decoded = TestImages.Decode(png);
        Assert.Equal(Width, decoded.Width);
        Assert.Equal(Height, decoded.Height);
        foreach (var (x, y) in new[] { (0, 0), (31, 0), (0, 23), (31, 23), (10, 5) })
        {
            var color = decoded.GetPixel(x, y);
            Assert.Equal(100, color.Red);
            Assert.Equal((byte)(y * 9), color.Green);
            Assert.Equal((byte)(x * 7), color.Blue);
        }
    }

    [Fact]
    public void An_encoded_frame_can_be_imported_like_a_file()
    {
        var frame = new CameraFrame(64, 48, new byte[64 * 48 * 4]);

        var png = ImageProcessor.EncodeFrame(frame);

        Assert.NotNull(png);
        var prepared = Accept(png);
        Assert.Equal(ImageFormat.Png, prepared.Format);
        Assert.Equal(64, prepared.Width);
        Assert.Equal(48, prepared.Height);
    }

    [Theory]
    [InlineData(32, 24, 32 * 24 * 4 - 1)]
    [InlineData(32, 24, 32 * 24 * 4 + 1)]
    [InlineData(32, 24, 0)]
    [InlineData(32, 24, 32 * 24 * 3)]
    public void A_frame_whose_buffer_has_the_wrong_length_is_refused(int width, int height, int length)
    {
        Assert.Null(ImageProcessor.EncodeFrame(new CameraFrame(width, height, new byte[length])));
    }

    [Theory]
    [InlineData(15, 24)]
    [InlineData(24, 15)]
    [InlineData(0, 0)]
    [InlineData(-4, 4)]
    [InlineData(12001, 16)]
    public void A_frame_with_an_unacceptable_size_is_refused(int width, int height)
    {
        Assert.Null(ImageProcessor.EncodeFrame(new CameraFrame(width, height, new byte[Math.Max(0, Math.Min(width * height * 4, 1 << 20))])));
    }

    public static TheoryData<int, int, bool> FrameShapes
    {
        get
        {
            var data = new TheoryData<int, int, bool>();
            foreach (var (width, height) in new[] { (640, 480), (480, 640), (48, 32), (32, 48), (512, 512), (1500, 900), (900, 1500), (2000, 1100) })
            {
                data.Add(width, height, false);
                data.Add(width, height, true);
            }

            return data;
        }
    }

    /// <summary>
    /// What the models were trained on is the working copy of an imported file; the live camera path
    /// skips the encode and decode in between and must give the very same pixels.
    /// </summary>
    [Theory]
    [MemberData(nameof(FrameShapes))]
    public void A_frame_gives_the_same_working_copy_pixels_as_the_import_of_its_png(int width, int height, bool withRoi)
    {
        var bgra = new byte[width * height * 4];
        var random = new Random(width * 31 + height);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var p = ((y * width) + x) * 4;

                // Noise on top of a gradient and a few hard edges: resampling shows differences in all of them.
                bgra[p] = (byte)((x * 255 / width) ^ random.Next(0, 40));
                bgra[p + 1] = (byte)((y * 255 / height) + random.Next(0, 30));
                bgra[p + 2] = (byte)(((x / 16) + (y / 16)) % 2 == 0 ? 220 : random.Next(0, 256));
                bgra[p + 3] = 255;
            }
        }

        var frame = new CameraFrame(width, height, bgra);
        RegionOfInterest? roi = withRoi ? new RegionOfInterest(1000, 2000, 5000, 4000) : null;

        var direct = ImageProcessor.TryPrepareFrame(frame, roi);
        var encoded = ImageProcessor.EncodeFrame(frame);
        Assert.NotNull(direct);
        Assert.NotNull(encoded);
        var imported = Accept(encoded, roi);

        using var a = TestImages.Decode(direct);
        using var b = TestImages.Decode(imported.WorkPng);
        Assert.Equal((512, 512), (a.Width, a.Height));
        Assert.Equal((512, 512), (b.Width, b.Height));
        Assert.True(a.Bytes.AsSpan().SequenceEqual(b.Bytes), "The working copy of the frame differs from the one of the imported PNG.");
    }

    [Fact]
    public void A_null_frame_is_an_argument_error()
    {
        Assert.Throws<ArgumentNullException>(() => ImageProcessor.EncodeFrame(null!));
    }

    /// <summary>
    /// Review finding: a progressive JPEG that was cut short decodes "successfully" with part of
    /// the picture missing. A JPEG without its end marker is refused whatever the decoder says.
    /// </summary>
    [Fact]
    public void A_jpeg_without_its_end_marker_is_corrupt()
    {
        using var bitmap = TestImages.Pattern(320, 240, seed: 7);
        var jpeg = TestImages.Jpeg(bitmap);
        Assert.Equal(ImageRejection.None, ImageProcessor.TryPrepare(jpeg, null, out _));

        Assert.Equal(ImageRejection.Corrupt, ImageProcessor.TryPrepare(jpeg[..^2], null, out var prepared));
        Assert.Null(prepared);
    }

    [Fact]
    public void A_jpeg_with_data_after_its_end_marker_is_accepted()
    {
        using var bitmap = TestImages.Pattern(320, 240, seed: 8);
        byte[] jpeg = [.. TestImages.Jpeg(bitmap), .. new byte[2000]];

        Assert.Equal(ImageRejection.None, ImageProcessor.TryPrepare(jpeg, null, out _));
    }
}
