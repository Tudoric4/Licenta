using System.Buffers.Binary;
using Licenta.Core.Dataset;
using SkiaSharp;

namespace Licenta.Tests.Dataset;

public sealed class MaskCodecTests
{
    private const int Size = 512;

    private static byte[] RandomMask(int seed, int maxValue)
    {
        var random = new Random(seed);
        var pixels = new byte[Size * Size];
        for (var i = 0; i < pixels.Length; i++)
        {
            // Mostly background, as a real mask, with every value in range appearing.
            pixels[i] = random.Next(4) == 0 ? (byte)random.Next(0, maxValue + 1) : (byte)0;
        }

        pixels[0] = (byte)maxValue;
        pixels[^1] = (byte)maxValue;
        return pixels;
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 5)]
    [InlineData(3, 32)]
    [InlineData(4, 255)]
    public void Saving_and_reloading_a_mask_gives_the_same_mask(int seed, int maxValue)
    {
        var pixels = RandomMask(seed, maxValue);

        var png = MaskCodec.Encode(pixels);

        Assert.True(MaskCodec.TryDecode(png, byte.MaxValue, out var decoded));
        Assert.Equal(pixels, decoded);
    }

    [Fact]
    public void A_mask_of_every_value_round_trips_exactly()
    {
        var pixels = new byte[Size * Size];
        for (var i = 0; i < pixels.Length; i++)
        {
            pixels[i] = (byte)(i % 256);
        }

        Assert.True(MaskCodec.TryDecode(MaskCodec.Encode(pixels), byte.MaxValue, out var decoded));
        Assert.Equal(pixels, decoded);
    }

    [Fact]
    public void A_mask_drawn_in_the_editor_round_trips()
    {
        var document = new MaskDocument();
        document.BeginStroke(3, 20);
        document.StrokeTo(100.5, 100.5);
        document.StrokeTo(300.5, 250.5);
        document.EndStroke();

        Assert.True(MaskCodec.TryDecode(MaskCodec.Encode(document.Pixels), 3, out var decoded));
        Assert.Equal(document.Pixels.ToArray(), decoded);
    }

    [Fact]
    public void The_encoded_mask_is_an_eight_bit_single_channel_png_of_512_by_512()
    {
        var png = MaskCodec.Encode(RandomMask(7, 9));

        Assert.True(png.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }));
        Assert.Equal("IHDR", System.Text.Encoding.ASCII.GetString(png, 12, 4));
        Assert.Equal(Size, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)));
        Assert.Equal(Size, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
        Assert.Equal(8, png[24]); // bit depth
        Assert.Equal(0, png[25]); // colour type: greyscale, no alpha
    }

    [Fact]
    public void A_stored_mask_is_far_below_the_size_limit()
    {
        Assert.True(MaskCodec.Encode(RandomMask(11, 255)).Length < MaskCodec.MaxFileBytes);
        Assert.True(MaskCodec.Encode(new byte[Size * Size]).Length < 10_000);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(Size * Size - 1)]
    [InlineData(Size * Size + 1)]
    public void Encoding_a_wrong_sized_mask_is_refused(int length)
    {
        Assert.Throws<ArgumentException>(() => MaskCodec.Encode(new byte[length]));
    }

    [Fact]
    public void A_value_above_the_largest_class_index_is_refused()
    {
        var pixels = new byte[Size * Size];
        pixels[1000] = 5;
        var png = MaskCodec.Encode(pixels);

        Assert.False(MaskCodec.TryDecode(png, 4, out var refused));
        Assert.Empty(refused);
        Assert.True(MaskCodec.TryDecode(png, 5, out _));
        Assert.True(MaskCodec.TryDecode(png, 200, out _));
    }

    [Fact]
    public void An_all_zero_mask_is_accepted_with_any_largest_class_index()
    {
        Assert.True(MaskCodec.TryDecode(MaskCodec.Encode(new byte[Size * Size]), 0, out var decoded));
        Assert.All(decoded, v => Assert.Equal(0, v));
    }

    [Fact]
    public void A_gray_png_of_the_wrong_size_is_refused()
    {
        foreach (var size in new[] { 256, 511, 513, 1024 })
        {
            var png = GrayPng(size, size);

            Assert.False(MaskCodec.TryDecode(png, byte.MaxValue, out _), $"{size}x{size}");
        }

        Assert.False(MaskCodec.TryDecode(GrayPng(512, 256), byte.MaxValue, out _));
        Assert.False(MaskCodec.TryDecode(GrayPng(256, 512), byte.MaxValue, out _));
    }

    [Fact]
    public void An_rgb_png_of_the_right_size_is_refused()
    {
        using var color = TestImages.Solid(Size, Size, TestImages.Red);

        Assert.False(MaskCodec.TryDecode(TestImages.Png(color), byte.MaxValue, out var pixels));
        Assert.Empty(pixels);
    }

    [Fact]
    public void A_jpeg_of_the_right_size_is_refused()
    {
        using var gray = TestImages.Solid(Size, Size, TestImages.Black);

        Assert.False(MaskCodec.TryDecode(TestImages.Jpeg(gray), byte.MaxValue, out _));
    }

    [Fact]
    public void Garbage_empty_and_truncated_input_is_refused()
    {
        var noise = new byte[3000];
        new Random(3).NextBytes(noise);
        var good = MaskCodec.Encode(RandomMask(5, 3));

        Assert.False(MaskCodec.TryDecode(noise, byte.MaxValue, out _));
        Assert.False(MaskCodec.TryDecode([], byte.MaxValue, out _));
        Assert.False(MaskCodec.TryDecode(good[..(good.Length / 2)], byte.MaxValue, out var pixels));
        Assert.Empty(pixels);
        Assert.False(MaskCodec.TryDecode(good[..20], byte.MaxValue, out _));
    }

    [Fact]
    public void A_file_over_the_size_limit_is_refused_without_being_decoded()
    {
        var good = MaskCodec.Encode(RandomMask(5, 3));
        var padded = new byte[MaskCodec.MaxFileBytes + 1];
        good.CopyTo(padded, 0);

        Assert.False(MaskCodec.TryDecode(padded, byte.MaxValue, out _));
        Assert.False(MaskCodec.TryDecode(new byte[MaskCodec.MaxFileBytes + 1], byte.MaxValue, out _));
    }

    [Fact]
    public void A_null_png_is_an_argument_error()
    {
        Assert.Throws<ArgumentNullException>(() => MaskCodec.TryDecode(null!, byte.MaxValue, out _));
    }

    private static byte[] GrayPng(int width, int height)
    {
        var pixels = new byte[width * height];
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            using var pixmap = new SKPixmap(new SKImageInfo(width, height, SKColorType.Gray8, SKAlphaType.Opaque), handle.AddrOfPinnedObject(), width);
            using var data = pixmap.Encode(SKEncodedImageFormat.Png, 100);
            return data!.ToArray();
        }
        finally
        {
            handle.Free();
        }
    }
}
