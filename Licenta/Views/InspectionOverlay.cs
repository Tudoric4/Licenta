using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Licenta.Core.Inspection;

namespace Licenta.Views;

/// <summary>
/// Draws the 512×512 picture of an inspection with its defect map over it, in the colours of
/// <see cref="DefectPalette"/>. Decoding and blending happen on a pool thread, and only the
/// newest request is built (the ones that arrive while one is being built replace each other);
/// the result goes into one <see cref="WriteableBitmap"/> that is reused, so a live camera does
/// not allocate a bitmap per frame.
/// </summary>
public sealed class InspectionOverlay : FrameworkElement
{
    public static readonly DependencyProperty ImageBytesProperty = DependencyProperty.Register(
        nameof(ImageBytes), typeof(byte[]), typeof(InspectionOverlay), new PropertyMetadata(null, OnSourceChanged));

    public static readonly DependencyProperty MaskBytesProperty = DependencyProperty.Register(
        nameof(MaskBytes), typeof(byte[]), typeof(InspectionOverlay), new PropertyMetadata(null, OnSourceChanged));

    private const int Size = 512;
    private const int Pixels = Size * Size;

    /// <summary>How much of the colour of a defect shows over the picture, out of 256.</summary>
    private const int MaskAlpha = 128;

    private static readonly uint[] PaletteBgr = BuildPalette();

    // Used by the build on the pool thread only, one build at a time.
    private readonly byte[] _pixels = new byte[Pixels * 4];
    private readonly byte[] _map = new byte[Pixels];

    private WriteableBitmap? _bitmap;
    private bool _building;
    private (byte[]? Image, byte[]? Mask)? _pending;

    public InspectionOverlay()
    {
        SnapsToDevicePixels = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
    }

    /// <summary>The picture as PNG; null shows nothing.</summary>
    public byte[]? ImageBytes
    {
        get => (byte[]?)GetValue(ImageBytesProperty);
        set => SetValue(ImageBytesProperty, value);
    }

    /// <summary>The defect map as a one-channel 512×512 PNG (value = class index); null draws no map.</summary>
    public byte[]? MaskBytes
    {
        get => (byte[]?)GetValue(MaskBytesProperty);
        set => SetValue(MaskBytesProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? Size : availableSize.Width, double.IsInfinity(availableSize.Height) ? Size : availableSize.Height);

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (_bitmap is not { } bitmap || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var scale = Math.Min(ActualWidth / Size, ActualHeight / Size);
        var side = Size * scale;
        drawingContext.DrawImage(bitmap, new Rect((ActualWidth - side) / 2, (ActualHeight - side) / 2, side, side));
    }

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((InspectionOverlay)d).Request();

    private static uint[] BuildPalette()
    {
        var palette = new uint[256];
        for (var index = 1; index < palette.Length; index++)
        {
            var color = DefectPalette.ColorFor(index);
            palette[index] = (uint)(color.B | (color.G << 8) | (color.R << 16));
        }

        return palette;
    }

    private void Request()
    {
        var image = ImageBytes;
        var mask = MaskBytes;
        if (image is null)
        {
            // Nothing to draw: whatever is being built is stale.
            _pending = null;
            _bitmap = null;
            InvalidateVisual();
            if (_building)
            {
                _pending = (null, null);
            }

            return;
        }

        if (_building)
        {
            _pending = (image, mask);
            return;
        }

        _building = true;
        _ = BuildLoopAsync(image, mask);
    }

    private async Task BuildLoopAsync(byte[]? image, byte[]? mask)
    {
        try
        {
            while (true)
            {
                var ready = image is not null && await Task.Run(() => Compose(image, mask)).ConfigureAwait(true);
                if (ready)
                {
                    Present();
                }
                else if (image is not null && ReferenceEquals(image, ImageBytes))
                {
                    // A picture that cannot be shown is shown as nothing, not as the previous one.
                    _bitmap = null;
                    InvalidateVisual();
                }

                if (_pending is not { } next)
                {
                    return;
                }

                _pending = null;
                (image, mask) = next;
            }
        }
        finally
        {
            _building = false;
        }
    }

    private void Present()
    {
        // A request for nothing came in while this was being built.
        if (ImageBytes is null)
        {
            return;
        }

        if (_bitmap is null)
        {
            _bitmap = new WriteableBitmap(Size, Size, 96, 96, PixelFormats.Bgr32, null);
        }

        _bitmap.WritePixels(new Int32Rect(0, 0, Size, Size), _pixels, Size * 4, 0);
        InvalidateVisual();
    }

    /// <summary>Pool thread. False when the picture is not a 512×512 image.</summary>
    private bool Compose(byte[] image, byte[]? mask)
    {
        // Nothing reaches the decoder before its header says 512×512, 8 bits, and the size is sane.
        if (!StoredPng.IsWorkSized(image, InspectionRules.MaxStoredFileBytes))
        {
            return false;
        }

        try
        {
            using var imageStream = new MemoryStream(image, writable: false);
            var decoder = BitmapDecoder.Create(imageStream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            if (frame.PixelWidth != Size || frame.PixelHeight != Size)
            {
                return false;
            }

            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgr32, null, 0);
            converted.CopyPixels(_pixels, Size * 4, 0);

            if (mask is not null && ReadMap(mask))
            {
                Blend();
            }

            return true;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or IOException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private bool ReadMap(byte[] mask)
    {
        if (!StoredPng.IsWorkSized(mask, InspectionRules.MaxStoredMaskBytes))
        {
            return false;
        }

        try
        {
            using var stream = new MemoryStream(mask, writable: false);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            if (frame.PixelWidth != Size || frame.PixelHeight != Size || frame.Format != PixelFormats.Gray8)
            {
                return false;
            }

            frame.CopyPixels(_map, Size, 0);
            return true;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or IOException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private void Blend()
    {
        var pixels = _pixels;
        var map = _map;
        for (var i = 0; i < Pixels; i++)
        {
            var value = map[i];
            if (value == 0)
            {
                continue;
            }

            var color = PaletteBgr[value];
            var o = i * 4;
            pixels[o] = (byte)((pixels[o] * (256 - MaskAlpha) + (int)(color & 0xFF) * MaskAlpha) >> 8);
            pixels[o + 1] = (byte)((pixels[o + 1] * (256 - MaskAlpha) + (int)((color >> 8) & 0xFF) * MaskAlpha) >> 8);
            pixels[o + 2] = (byte)((pixels[o + 2] * (256 - MaskAlpha) + (int)((color >> 16) & 0xFF) * MaskAlpha) >> 8);
        }
    }
}
