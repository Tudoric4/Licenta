using System.Numerics;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Licenta.Core.Dataset;

/// <summary>Why a file was not accepted as an image.</summary>
public enum ImageRejection
{
    None,

    /// <summary>Empty, or larger than <see cref="DatasetRules.MaxImageFileBytes"/>.</summary>
    FileSize,

    /// <summary>The content is not JPEG, PNG, BMP or WebP, whatever the file is called.</summary>
    UnknownFormat,

    /// <summary>Too small or too large in pixels.</summary>
    Dimensions,

    /// <summary>The format was recognised but the picture could not be decoded completely.</summary>
    Corrupt,

    /// <summary>The file could not be opened or read.</summary>
    Unreadable,

    /// <summary>The picture was fine but could not be recorded (for example, it changed parts with another import running at the same time).</summary>
    NotStored,
}

/// <summary>
/// How a picture was placed in its 512×512 working copy: the size, in pixels of the original, of
/// the part that was used (the whole picture or the region of interest), and the rectangle of
/// the working copy that holds it. The rest of the working copy is black.
/// </summary>
internal readonly record struct WorkLayout(int SourceWidth, int SourceHeight, int X, int Y, int Width, int Height);

/// <summary>What import needs from a decoded file. Width and height are those of the upright picture.</summary>
internal sealed record PreparedImage(ImageFormat Format, int Width, int Height, byte[] WorkPng, ulong PerceptualHash);

/// <summary>
/// Decodes an imported file and builds the 512×512 working copy (docs/dataset.md). The format is
/// read from the content. Sizes are checked from the header, before any pixel is decoded, so a
/// small file that claims a huge picture costs nothing. CPU-bound: call it from a pool thread.
/// </summary>
internal static class ImageProcessor
{
    private const int Work = DatasetRules.WorkSize;

    public static ImageRejection TryPrepare(byte[] content, RegionOfInterest? roi, out PreparedImage? prepared)
    {
        ArgumentNullException.ThrowIfNull(content);
        prepared = null;

        if (content.Length == 0 || content.LongLength > DatasetRules.MaxImageFileBytes)
        {
            return ImageRejection.FileSize;
        }

        using var data = SKData.CreateCopy(content);
        using var codec = SKCodec.Create(data);
        if (codec is null || ToFormat(codec.EncodedFormat) is not { } format)
        {
            return ImageRejection.UnknownFormat;
        }

        // A progressive JPEG that was cut short still decodes, with the missing part blurred or
        // grey; the decoder reports success. A complete file ends with the end-of-image marker.
        if (format == ImageFormat.Jpeg && !HasJpegEnd(content))
        {
            return ImageRejection.Corrupt;
        }

        var encoded = codec.Info;
        if (!DatasetRules.IsValidImageSize(encoded.Width, encoded.Height))
        {
            return ImageRejection.Dimensions;
        }

        var decodeInfo = new SKImageInfo(encoded.Width, encoded.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var source = new SKBitmap();
        if (!source.TryAllocPixels(decodeInfo))
        {
            return ImageRejection.Dimensions;
        }

        // IncompleteInput is a truncated file: part of the picture would be missing.
        if (codec.GetPixels(decodeInfo, source.GetPixels()) != SKCodecResult.Success)
        {
            return ImageRejection.Corrupt;
        }

        // Lets the image below share these pixels instead of copying them.
        source.SetImmutable();

        var upright = Upright(codec.EncodedOrigin, encoded.Width, encoded.Height, out var uprightWidth, out var uprightHeight);

        using var work = Render(source, upright, uprightWidth, uprightHeight, roi);
        using var png = work.Encode(SKEncodedImageFormat.Png, 100);
        if (png is null)
        {
            return ImageRejection.Corrupt;
        }

        prepared = new PreparedImage(format, uprightWidth, uprightHeight, png.ToArray(), PerceptualHash.Compute(work.GetPixelSpan(), Work, Work));
        return ImageRejection.None;
    }

    /// <summary>
    /// The 512×512 working copy of a camera frame as PNG, made exactly like the one of an imported
    /// file (same region of interest, same placement, same resampling) but without encoding and
    /// decoding the whole frame in between: inspection does this for every frame of a live view.
    /// Returns null when the frame is not a valid picture.
    /// </summary>
    public static byte[]? TryPrepareFrame(CameraFrame frame, RegionOfInterest? roi)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (!DatasetRules.IsValidImageSize(frame.Width, frame.Height) || frame.Bgra.Length != (long)frame.Width * frame.Height * 4)
        {
            return null;
        }

        var info = new SKImageInfo(frame.Width, frame.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        var handle = GCHandle.Alloc(frame.Bgra, GCHandleType.Pinned);
        try
        {
            // The pixels stay in the caller's array; they are only read, and only until this method returns.
            using var source = new SKBitmap();
            if (!source.InstallPixels(info, handle.AddrOfPinnedObject(), info.RowBytes))
            {
                return null;
            }

            // Lets the image below share these pixels instead of copying them.
            source.SetImmutable();
            using var work = Render(source, SKMatrix.Identity, frame.Width, frame.Height, roi);
            using var png = work.Encode(SKEncodedImageFormat.Png, 100);
            return png?.ToArray();
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>
    /// The perceptual fingerprint of a stored 512×512 working copy (PNG), computed on its pixels
    /// exactly as <see cref="TryPrepare"/> computes it on the copy it builds, so the same picture
    /// has the same fingerprint whether it was imported or confirmed after an inspection. False
    /// when the content is not a PNG of 512×512 that decodes completely. CPU-bound: call it from
    /// a pool thread, and only after the header was checked (<c>StoredPng.IsWorkSized</c>).
    /// </summary>
    public static bool TryHashWorkCopy(byte[] png, out ulong hash)
    {
        ArgumentNullException.ThrowIfNull(png);
        hash = 0;
        if (png.Length == 0 || png.LongLength > DatasetRules.MaxImageFileBytes)
        {
            return false;
        }

        using var data = SKData.CreateCopy(png);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.EncodedFormat != SKEncodedImageFormat.Png || codec.Info.Width != Work || codec.Info.Height != Work)
        {
            return false;
        }

        // A working copy is opaque; read without premultiplying, the colour channels are the ones written.
        var info = new SKImageInfo(Work, Work, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap();
        if (!bitmap.TryAllocPixels(info) || codec.GetPixels(info, bitmap.GetPixels()) != SKCodecResult.Success)
        {
            return false;
        }

        hash = PerceptualHash.Compute(bitmap.GetPixelSpan(), Work, Work);
        return true;
    }

    /// <summary>Draws the (upright) picture, or its region of interest, into a new black 512×512 bitmap; the caller disposes it.</summary>
    private static SKBitmap Render(SKBitmap source, SKMatrix upright, int uprightWidth, int uprightHeight, RegionOfInterest? roi)
    {
        var work = new SKBitmap(new SKImageInfo(Work, Work, SKColorType.Rgba8888, SKAlphaType.Opaque));
        try
        {
            using var canvas = new SKCanvas(work);
            using var image = SKImage.FromBitmap(source);
            using var paint = new SKPaint();
            canvas.Clear(SKColors.Black);

            var region = PixelRegion(roi, uprightWidth, uprightHeight);
            var target = FitInside(region.Width, region.Height);
            canvas.ClipRect(target);

            // Source pixel -> upright picture -> region of interest at the origin -> target rectangle.
            var toTarget = SKMatrix.CreateScale(target.Width / region.Width, target.Height / region.Height)
                .PostConcat(SKMatrix.CreateTranslation(target.Left, target.Top));
            var toRegion = upright.PostConcat(SKMatrix.CreateTranslation(-region.Left, -region.Top));
            canvas.SetMatrix(toRegion.PostConcat(toTarget));

            // Mipmaps: a large picture is averaged down instead of sampled, so thin details fade rather than vanish at random.
            canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
            return work;
        }
        catch
        {
            work.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Where a picture of the given upright size lies in its working copy: the same arithmetic
    /// <see cref="TryPrepare"/> used when it built the copy.
    /// </summary>
    public static WorkLayout Layout(RegionOfInterest? roi, int uprightWidth, int uprightHeight)
    {
        var region = PixelRegion(roi, Math.Max(1, uprightWidth), Math.Max(1, uprightHeight));
        var target = FitInside(region.Width, region.Height);
        return new WorkLayout(
            (int)region.Width,
            (int)region.Height,
            (int)target.Left,
            (int)target.Top,
            (int)target.Width,
            (int)target.Height);
    }

    /// <summary>Encodes a camera frame (BGRA, 4 bytes per pixel, top row first) as PNG, which is then imported like a file.</summary>
    public static byte[]? EncodeFrame(CameraFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (!DatasetRules.IsValidImageSize(frame.Width, frame.Height) || frame.Bgra.Length != (long)frame.Width * frame.Height * 4)
        {
            return null;
        }

        var info = new SKImageInfo(frame.Width, frame.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        var handle = GCHandle.Alloc(frame.Bgra, GCHandleType.Pinned);
        try
        {
            using var pixmap = new SKPixmap(info, handle.AddrOfPinnedObject(), info.RowBytes);
            using var png = pixmap.Encode(SKEncodedImageFormat.Png, 100);
            return png?.ToArray();
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>
    /// True when the end-of-image marker (FF D9) is among the last bytes. Some cameras append
    /// data after it, so the tail is searched rather than only its last two bytes.
    /// </summary>
    private static bool HasJpegEnd(ReadOnlySpan<byte> content)
    {
        const int Tail = 64 * 1024;
        var tail = content.Length > Tail ? content[^Tail..] : content;
        return tail.LastIndexOf((ReadOnlySpan<byte>)[0xFF, 0xD9]) >= 0;
    }

    private static ImageFormat? ToFormat(SKEncodedImageFormat format) => format switch
    {
        SKEncodedImageFormat.Jpeg => ImageFormat.Jpeg,
        SKEncodedImageFormat.Png => ImageFormat.Png,
        SKEncodedImageFormat.Bmp => ImageFormat.Bmp,
        SKEncodedImageFormat.Webp => ImageFormat.Webp,
        _ => null,
    };

    /// <summary>
    /// The transform that turns the stored pixels into the upright picture, following the
    /// orientation recorded by the camera (EXIF), and the size of that picture.
    /// </summary>
    private static SKMatrix Upright(SKEncodedOrigin origin, int width, int height, out int uprightWidth, out int uprightHeight)
    {
        var swapped = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        uprightWidth = swapped ? height : width;
        uprightHeight = swapped ? width : height;

        // (scaleX, skewX, transX, skewY, scaleY, transY): x' = scaleX*x + skewX*y + transX, y' = skewY*x + scaleY*y + transY.
        return origin switch
        {
            SKEncodedOrigin.TopRight => Matrix(-1, 0, width, 0, 1, 0),
            SKEncodedOrigin.BottomRight => Matrix(-1, 0, width, 0, -1, height),
            SKEncodedOrigin.BottomLeft => Matrix(1, 0, 0, 0, -1, height),
            SKEncodedOrigin.LeftTop => Matrix(0, 1, 0, 1, 0, 0),
            SKEncodedOrigin.RightTop => Matrix(0, -1, height, 1, 0, 0),
            SKEncodedOrigin.RightBottom => Matrix(0, -1, height, -1, 0, width),
            SKEncodedOrigin.LeftBottom => Matrix(0, 1, 0, -1, 0, width),
            _ => SKMatrix.Identity,
        };
    }

    private static SKMatrix Matrix(float scaleX, float skewX, float transX, float skewY, float scaleY, float transY) =>
        new(scaleX, skewX, transX, skewY, scaleY, transY, 0, 0, 1);

    /// <summary>The region of interest in pixels of the upright picture; the whole picture without one.</summary>
    private static SKRect PixelRegion(RegionOfInterest? roi, int width, int height)
    {
        if (roi is not { } region || !DatasetRules.IsValid(region))
        {
            return new SKRect(0, 0, width, height);
        }

        const float Full = RegionOfInterest.Full;
        var left = MathF.Floor(width * (region.X / Full));
        var top = MathF.Floor(height * (region.Y / Full));
        var right = Math.Clamp(MathF.Ceiling(width * ((region.X + region.Width) / Full)), left + 1, width);
        var bottom = Math.Clamp(MathF.Ceiling(height * ((region.Y + region.Height) / Full)), top + 1, height);
        return new SKRect(left, top, right, bottom);
    }

    /// <summary>The largest rectangle with the given proportions inside the working square, centred, on whole pixels.</summary>
    private static SKRect FitInside(float width, float height)
    {
        var scale = Math.Min(Work / width, Work / height);
        var fittedWidth = Math.Clamp((int)MathF.Round(width * scale), 1, Work);
        var fittedHeight = Math.Clamp((int)MathF.Round(height * scale), 1, Work);
        var left = (Work - fittedWidth) / 2;
        var top = (Work - fittedHeight) / 2;
        return new SKRect(left, top, left + fittedWidth, top + fittedHeight);
    }
}

/// <summary>
/// A 64-bit fingerprint of how a picture looks (difference hash): the picture is reduced to 9×8
/// averaged cells and each bit says whether a cell is brighter than its right neighbour. Saving
/// the same picture again in another format, quality or size changes few bits; a different
/// picture changes many.
/// </summary>
internal static class PerceptualHash
{
    private const int Columns = 9;
    private const int Rows = 8;

    /// <param name="rgba">Four bytes per pixel, red first, top row first.</param>
    public static ulong Compute(ReadOnlySpan<byte> rgba, int width, int height)
    {
        if (width < Columns || height < Rows || rgba.Length < (long)width * height * 4)
        {
            throw new ArgumentException("The picture is too small for a fingerprint.", nameof(rgba));
        }

        Span<long> sums = stackalloc long[Columns * Rows];
        Span<int> counts = stackalloc int[Columns * Rows];
        for (var y = 0; y < height; y++)
        {
            var row = y * Rows / height;
            var line = rgba.Slice(y * width * 4, width * 4);
            for (var x = 0; x < width; x++)
            {
                var cell = (row * Columns) + (x * Columns / width);
                var p = x * 4;
                sums[cell] += (line[p] * 299) + (line[p + 1] * 587) + (line[p + 2] * 114);
                counts[cell]++;
            }
        }

        ulong hash = 0;
        for (var row = 0; row < Rows; row++)
        {
            for (var column = 0; column < Columns - 1; column++)
            {
                var left = (row * Columns) + column;

                // Compared as fractions, so cells of slightly different sizes are treated alike.
                var brighter = sums[left] * counts[left + 1] > sums[left + 1] * counts[left];
                hash = (hash << 1) | (brighter ? 1UL : 0UL);
            }
        }

        return hash;
    }

    /// <summary>In how many bits two fingerprints differ.</summary>
    public static int Distance(ulong a, ulong b) => BitOperations.PopCount(a ^ b);
}

/// <summary>One picture from a camera: BGRA, four bytes per pixel, top row first.</summary>
public sealed record CameraFrame(int Width, int Height, byte[] Bgra);
