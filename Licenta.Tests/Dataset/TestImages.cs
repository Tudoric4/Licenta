using SkiaSharp;

namespace Licenta.Tests.Dataset;

/// <summary>Builds small pictures for the image tests.</summary>
internal static class TestImages
{
    public static readonly SKColor Red = new(255, 0, 0);
    public static readonly SKColor Green = new(0, 255, 0);
    public static readonly SKColor Blue = new(0, 0, 255);
    public static readonly SKColor Yellow = new(255, 255, 0);
    public static readonly SKColor White = new(255, 255, 255);
    public static readonly SKColor Black = new(0, 0, 0);

    public static SKBitmap Solid(int width, int height, SKColor color)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(color);
        return bitmap;
    }

    /// <summary>Four coloured quadrants: red top left, green top right, blue bottom left, yellow bottom right.</summary>
    public static SKBitmap Quadrants(int width, int height)
    {
        var bitmap = Solid(width, height, Red);
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint();
        Fill(canvas, paint, Green, width / 2, 0, width, height / 2);
        Fill(canvas, paint, Blue, 0, height / 2, width / 2, height);
        Fill(canvas, paint, Yellow, width / 2, height / 2, width, height);
        return bitmap;
    }

    /// <summary>A deterministic picture with structure everywhere (bars, blocks and a gradient), so its fingerprint is stable.</summary>
    public static SKBitmap Pattern(int width, int height, int seed)
    {
        var bitmap = Solid(width, height, White);
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint();
        var random = new Random(seed);
        for (var i = 0; i < 40; i++)
        {
            var x0 = random.Next(0, width);
            var y0 = random.Next(0, height);
            var w = random.Next(width / 10, width / 3);
            var h = random.Next(height / 10, height / 3);
            var shade = (byte)random.Next(0, 256);
            Fill(canvas, paint, new SKColor(shade, (byte)(255 - shade), (byte)random.Next(0, 256)), x0, y0, Math.Min(width, x0 + w), Math.Min(height, y0 + h));
        }

        return bitmap;
    }

    /// <summary>A horizontal ramp from black to white, brighter to the right.</summary>
    public static SKBitmap Gradient(int width, int height, bool leftToRight = true)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint
        {
            Shader = SKShader.CreateLinearGradient(
                new SKPoint(0, 0),
                new SKPoint(width, 0),
                leftToRight ? [Black, White] : [White, Black],
                SKShaderTileMode.Clamp),
        };
        canvas.DrawRect(0, 0, width, height, paint);
        return bitmap;
    }

    public static byte[] Encode(SKBitmap bitmap, SKEncodedImageFormat format, int quality = 90)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, quality);
        return data.ToArray();
    }

    public static byte[] Png(SKBitmap bitmap) => Encode(bitmap, SKEncodedImageFormat.Png, 100);

    public static byte[] Jpeg(SKBitmap bitmap, int quality = 90) => Encode(bitmap, SKEncodedImageFormat.Jpeg, quality);

    /// <summary>Decodes PNG bytes of the working copy and returns the RGBA pixels.</summary>
    public static SKBitmap Decode(byte[] bytes) => SKBitmap.Decode(bytes) ?? throw new InvalidOperationException("The bytes are not a picture.");

    public static SKBitmap Resize(SKBitmap source, int width, int height)
    {
        var resized = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(resized);
        using var image = SKImage.FromBitmap(source);
        canvas.DrawImage(image, new SKRect(0, 0, width, height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        return resized;
    }

    /// <summary>Pseudo-random pixels: compresses badly, so a file made from it is large enough to be cut in the middle.</summary>
    public static SKBitmap Noise(int width, int height, int seed)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        var pixels = bitmap.GetPixelSpan();
        new Random(seed).NextBytes(pixels);
        for (var i = 3; i < pixels.Length; i += 4)
        {
            pixels[i] = 255;
        }

        return bitmap;
    }

    /// <summary>The smallest valid GIF (1 x 1, white): a format the application does not accept.</summary>
    public static readonly byte[] TinyGif = Convert.FromHexString("47494638396101000100800000000000ffffff21f90401000000002c00000000010001000002024401003b");

    /// <summary>A 24-bit uncompressed BMP; SkiaSharp cannot write one.</summary>
    public static byte[] Bmp(SKBitmap bitmap)
    {
        var rowBytes = (((bitmap.Width * 3) + 3) / 4) * 4;
        var size = 54 + (rowBytes * bitmap.Height);
        var bytes = new byte[size];
        bytes[0] = (byte)'B';
        bytes[1] = (byte)'M';
        BitConverter.TryWriteBytes(bytes.AsSpan(2), size);
        BitConverter.TryWriteBytes(bytes.AsSpan(10), 54);
        BitConverter.TryWriteBytes(bytes.AsSpan(14), 40);
        BitConverter.TryWriteBytes(bytes.AsSpan(18), bitmap.Width);
        BitConverter.TryWriteBytes(bytes.AsSpan(22), bitmap.Height);
        BitConverter.TryWriteBytes(bytes.AsSpan(26), (short)1);
        BitConverter.TryWriteBytes(bytes.AsSpan(28), (short)24);
        BitConverter.TryWriteBytes(bytes.AsSpan(34), rowBytes * bitmap.Height);
        for (var y = 0; y < bitmap.Height; y++)
        {
            // Bottom row first.
            var line = 54 + ((bitmap.Height - 1 - y) * rowBytes);
            for (var x = 0; x < bitmap.Width; x++)
            {
                var color = bitmap.GetPixel(x, y);
                bytes[line + (x * 3)] = color.Blue;
                bytes[line + (x * 3) + 1] = color.Green;
                bytes[line + (x * 3) + 2] = color.Red;
            }
        }

        return bytes;
    }

    /// <summary>The same PNG with another size written in its header (checksum fixed), without any pixel data to match.</summary>
    public static byte[] WithPngSize(byte[] png, int width, int height)
    {
        var copy = (byte[])png.Clone();

        // 8 signature bytes, 4 length, "IHDR", then width and height (big endian), then the checksum.
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(copy.AsSpan(16), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(copy.AsSpan(20), height);
        var crc = Crc32(copy.AsSpan(12, 17));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(29), crc);
        return copy;
    }

    /// <summary>A JPEG with an EXIF segment that records the given orientation (1 to 8) right after the start marker.</summary>
    public static byte[] WithExifOrientation(byte[] jpeg, int orientation)
    {
        // "Exif\0\0", a big-endian TIFF header, and one entry: tag 0x0112, type SHORT, count 1.
        byte[] payload =
        [
            0x45, 0x78, 0x69, 0x66, 0x00, 0x00,
            0x4D, 0x4D, 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08,
            0x00, 0x01,
            0x01, 0x12, 0x00, 0x03, 0x00, 0x00, 0x00, 0x01, 0x00, (byte)orientation, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00,
        ];
        var length = payload.Length + 2;
        var result = new byte[jpeg.Length + payload.Length + 4];
        result[0] = 0xFF;
        result[1] = 0xD8;
        result[2] = 0xFF;
        result[3] = 0xE1;
        result[4] = (byte)(length >> 8);
        result[5] = (byte)length;
        payload.CopyTo(result, 6);
        jpeg.AsSpan(2).CopyTo(result.AsSpan(6 + payload.Length));
        return result;
    }

    public static bool IsClose(SKColor actual, SKColor expected, int tolerance = 12) =>
        Math.Abs(actual.Red - expected.Red) <= tolerance
        && Math.Abs(actual.Green - expected.Green) <= tolerance
        && Math.Abs(actual.Blue - expected.Blue) <= tolerance;

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }

    private static void Fill(SKCanvas canvas, SKPaint paint, SKColor color, int left, int top, int right, int bottom)
    {
        paint.Color = color;
        canvas.DrawRect(left, top, right - left, bottom - top, paint);
    }
}
