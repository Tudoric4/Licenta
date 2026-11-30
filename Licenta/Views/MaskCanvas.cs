using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Licenta.Core.Dataset;
using Licenta.Core.ViewModels;

namespace Licenta.Views;

/// <summary>The colour each defect type is drawn with, by its class index. Colours repeat after the last one.</summary>
public static class DefectPalette
{
    private static readonly Color[] Colors =
    [
        Color.FromRgb(0xE5, 0x39, 0x35),
        Color.FromRgb(0x1E, 0x88, 0xE5),
        Color.FromRgb(0xFD, 0xD8, 0x35),
        Color.FromRgb(0x43, 0xA0, 0x47),
        Color.FromRgb(0x8E, 0x24, 0xAA),
        Color.FromRgb(0xFB, 0x8C, 0x00),
        Color.FromRgb(0x00, 0xAC, 0xC1),
        Color.FromRgb(0xD8, 0x1B, 0x60),
        Color.FromRgb(0x6D, 0x4C, 0x41),
        Color.FromRgb(0x7C, 0xB3, 0x42),
        Color.FromRgb(0x39, 0x49, 0xAB),
        Color.FromRgb(0xF4, 0x51, 0x1E),
    ];

    public static Color ColorFor(int classIndex) => Colors[(Math.Max(classIndex, 1) - 1) % Colors.Length];
}

/// <summary>
/// The drawing surface of the Brush tool: the working copy of an image with the mask on top of
/// it. Left button paints (or erases), right or middle button drags the view, the wheel zooms
/// around the pointer. It draws straight into the <see cref="MaskDocument"/> it is given; undo,
/// redo and saving belong to the view-model.
/// </summary>
public sealed class MaskCanvas : FrameworkElement
{
    public static readonly DependencyProperty ImageBytesProperty = DependencyProperty.Register(
        nameof(ImageBytes), typeof(byte[]), typeof(MaskCanvas), new PropertyMetadata(null, static (d, _) => ((MaskCanvas)d).OnImageChanged()));

    public static readonly DependencyProperty DocumentProperty = DependencyProperty.Register(
        nameof(Document), typeof(MaskDocument), typeof(MaskCanvas), new PropertyMetadata(null, static (d, e) => ((MaskCanvas)d).OnDocumentChanged((MaskDocument?)e.OldValue, (MaskDocument?)e.NewValue)));

    public static readonly DependencyProperty ActiveClassProperty = DependencyProperty.Register(
        nameof(ActiveClass), typeof(byte), typeof(MaskCanvas), new PropertyMetadata((byte)0, static (d, _) => ((MaskCanvas)d).RenderCursor()));

    public static readonly DependencyProperty BrushRadiusProperty = DependencyProperty.Register(
        nameof(BrushRadius), typeof(int), typeof(MaskCanvas), new PropertyMetadata(8, static (d, _) => ((MaskCanvas)d).RenderCursor()));

    public static readonly DependencyProperty IsEraserProperty = DependencyProperty.Register(
        nameof(IsEraser), typeof(bool), typeof(MaskCanvas), new PropertyMetadata(false, static (d, _) => ((MaskCanvas)d).RenderCursor()));

    public static readonly DependencyProperty CanPaintProperty = DependencyProperty.Register(
        nameof(CanPaint), typeof(bool), typeof(MaskCanvas), new PropertyMetadata(false, static (d, _) => ((MaskCanvas)d).OnCanPaintChanged()));

    private const int Size = MaskDocument.Size;
    private const double MinZoom = 1;
    private const double MaxZoom = 24;
    private const byte OverlayAlpha = 140;

    private readonly DrawingVisual _imageVisual = new();
    private readonly DrawingVisual _maskVisual = new();
    private readonly DrawingVisual _cursorVisual = new();
    private readonly WriteableBitmap _overlay = new(Size, Size, 96, 96, PixelFormats.Pbgra32, null);
    private readonly int[] _overlayRow = new int[Size * Size];
    private readonly uint[] _classColors = new uint[256];

    private BitmapSource? _image;
    private int _imageVersion;
    private double _zoom = 1;
    private Vector _pan;
    private bool _painting;
    private bool _panning;
    private Point _panStart;
    private Vector _panOrigin;
    private Point? _pointer;

    public MaskCanvas()
    {
        ClipToBounds = true;
        Focusable = false;

        // The picture is smoothed when scaled; the mask keeps hard pixel edges, so what is shown is what is stored.
        RenderOptions.SetBitmapScalingMode(_imageVisual, BitmapScalingMode.HighQuality);
        RenderOptions.SetBitmapScalingMode(_maskVisual, BitmapScalingMode.NearestNeighbor);
        AddVisualChild(_imageVisual);
        AddVisualChild(_maskVisual);
        AddVisualChild(_cursorVisual);

        for (var index = 1; index < _classColors.Length; index++)
        {
            var color = DefectPalette.ColorFor(index);

            // Premultiplied BGRA.
            uint Scale(byte channel) => (uint)(channel * OverlayAlpha / 255);
            _classColors[index] = ((uint)OverlayAlpha << 24) | (Scale(color.R) << 16) | (Scale(color.G) << 8) | Scale(color.B);
        }
    }

    /// <summary>The working copy as PNG bytes.</summary>
    public byte[]? ImageBytes
    {
        get => (byte[]?)GetValue(ImageBytesProperty);
        set => SetValue(ImageBytesProperty, value);
    }

    public MaskDocument? Document
    {
        get => (MaskDocument?)GetValue(DocumentProperty);
        set => SetValue(DocumentProperty, value);
    }

    /// <summary>The class index the brush paints.</summary>
    public byte ActiveClass
    {
        get => (byte)GetValue(ActiveClassProperty);
        set => SetValue(ActiveClassProperty, value);
    }

    /// <summary>Brush radius in mask pixels.</summary>
    public int BrushRadius
    {
        get => (int)GetValue(BrushRadiusProperty);
        set => SetValue(BrushRadiusProperty, value);
    }

    public bool IsEraser
    {
        get => (bool)GetValue(IsEraserProperty);
        set => SetValue(IsEraserProperty, value);
    }

    public bool CanPaint
    {
        get => (bool)GetValue(CanPaintProperty);
        set => SetValue(CanPaintProperty, value);
    }

    protected override int VisualChildrenCount => 3;

    /// <summary>Shows the whole image again.</summary>
    public void ResetView()
    {
        _zoom = 1;
        _pan = default;
        RenderAll();
    }

    /// <summary>Makes the surface visible to assistive technology and to UI tests, as one image element.</summary>
    protected override AutomationPeer OnCreateAutomationPeer() => new MaskCanvasAutomationPeer(this);

    protected override Visual GetVisualChild(int index) => index switch
    {
        0 => _imageVisual,
        1 => _maskVisual,
        2 => _cursorVisual,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        ClampPan();
        RenderAll();
    }

    /// <summary>A transparent background, so the element gets mouse input over its whole area.</summary>
    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);
        drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnMouseLeftButtonDown(e);
        if (!CanPaint || Document is not { } document || _panning)
        {
            return;
        }

        var value = IsEraser ? (byte)0 : ActiveClass;
        if (!IsEraser && value == 0)
        {
            return;
        }

        CaptureMouse();
        _painting = true;
        document.BeginStroke(value, BrushRadius);
        PaintTo(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        EndStroke();
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnMouseDown(e);
        if (e.ChangedButton is MouseButton.Right or MouseButton.Middle && !_painting)
        {
            CaptureMouse();
            _panning = true;
            _panStart = e.GetPosition(this);
            _panOrigin = _pan;
            e.Handled = true;
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnMouseUp(e);
        if (_panning && e.ChangedButton is MouseButton.Right or MouseButton.Middle)
        {
            _panning = false;
            ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnMouseMove(e);
        var position = e.GetPosition(this);
        _pointer = position;

        if (_painting)
        {
            PaintTo(position);
        }
        else if (_panning)
        {
            _pan = _panOrigin + (position - _panStart);
            ClampPan();
            RenderAll();
            return;
        }

        RenderCursor();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _pointer = null;
        RenderCursor();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _panning = false;
        EndStroke();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnMouseWheel(e);
        var position = e.GetPosition(this);
        var before = ToMask(position);

        _zoom = Math.Clamp(_zoom * Math.Pow(1.2, e.Delta / 120.0), MinZoom, MaxZoom);

        // Keep the mask point under the pointer where it was.
        var scale = Scale();
        var origin = Origin(scale, default);
        _pan = new Vector(position.X - origin.X - (before.X * scale), position.Y - origin.Y - (before.Y * scale));
        ClampPan();
        RenderAll();
        e.Handled = true;
    }

    private void OnCanPaintChanged()
    {
        if (!CanPaint)
        {
            EndStroke();
        }

        Cursor = CanPaint ? Cursors.Cross : null;
        RenderCursor();
    }

    private void OnDocumentChanged(MaskDocument? oldDocument, MaskDocument? newDocument)
    {
        EndStroke();
        if (oldDocument is not null)
        {
            oldDocument.Changed -= OnDocumentContentChanged;
        }

        if (newDocument is not null)
        {
            newDocument.Changed += OnDocumentContentChanged;
        }

        ResetView();
        UpdateOverlay(new PixelRect(0, 0, Size, Size));
    }

    // Undo, redo and clear come from the view-model; the whole overlay is cheap to redraw.
    private void OnDocumentContentChanged(object? sender, EventArgs e)
    {
        if (!_painting)
        {
            UpdateOverlay(new PixelRect(0, 0, Size, Size));
        }
    }

    private async void OnImageChanged()
    {
        var version = ++_imageVersion;
        _image = null;
        RenderAll();

        var bytes = ImageBytes;
        if (bytes is null)
        {
            return;
        }

        BitmapSource? decoded;
        try
        {
            decoded = await Task.Run(() => Decode(bytes));
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or InvalidOperationException or ArgumentException or OutOfMemoryException or System.Runtime.InteropServices.COMException)
        {
            // Not a picture: the editor stays empty; the view-model already told the user.
            decoded = null;
        }

        if (version == _imageVersion)
        {
            _image = decoded;
            RenderAll();
        }
    }

    private static BitmapImage Decode(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private void PaintTo(Point position)
    {
        if (Document is not { } document)
        {
            return;
        }

        var point = ToMask(position);
        UpdateOverlay(document.StrokeTo(point.X, point.Y));
    }

    private void EndStroke()
    {
        if (!_painting)
        {
            return;
        }

        _painting = false;
        if (IsMouseCaptured && !_panning)
        {
            ReleaseMouseCapture();
        }

        Document?.EndStroke();
    }

    /// <summary>Copies the changed part of the mask into the coloured overlay.</summary>
    private void UpdateOverlay(PixelRect rect)
    {
        if (rect.IsEmpty)
        {
            return;
        }

        var count = rect.Width * rect.Height;
        if (Document is { } document)
        {
            var pixels = document.Pixels;
            for (var y = 0; y < rect.Height; y++)
            {
                var source = ((rect.Y + y) * Size) + rect.X;
                var target = y * rect.Width;
                for (var x = 0; x < rect.Width; x++)
                {
                    _overlayRow[target + x] = unchecked((int)_classColors[pixels[source + x]]);
                }
            }
        }
        else
        {
            Array.Clear(_overlayRow, 0, count);
        }

        _overlay.WritePixels(new Int32Rect(rect.X, rect.Y, rect.Width, rect.Height), _overlayRow, rect.Width * 4, 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double Scale() => Math.Max(Math.Min(ActualWidth, ActualHeight), 1) / Size * _zoom;

    private Point Origin(double scale, Vector pan) =>
        new(((ActualWidth - (Size * scale)) / 2) + pan.X, ((ActualHeight - (Size * scale)) / 2) + pan.Y);

    private Point ToMask(Point position)
    {
        var scale = Scale();
        var origin = Origin(scale, _pan);
        return new Point((position.X - origin.X) / scale, (position.Y - origin.Y) / scale);
    }

    /// <summary>The image may be dragged only as far as it still covers the middle of the view.</summary>
    private void ClampPan()
    {
        var limit = Size * Scale() / 2;
        _pan = new Vector(Math.Clamp(_pan.X, -limit, limit), Math.Clamp(_pan.Y, -limit, limit));
    }

    private void RenderAll()
    {
        var scale = Scale();
        var origin = Origin(scale, _pan);
        var area = new Rect(origin.X, origin.Y, Size * scale, Size * scale);

        using (var context = _imageVisual.RenderOpen())
        {
            if (_image is not null)
            {
                context.DrawImage(_image, area);
            }
        }

        using (var context = _maskVisual.RenderOpen())
        {
            if (Document is not null)
            {
                context.DrawImage(_overlay, area);
            }
        }

        RenderCursor();
    }

    /// <summary>The outline of the brush under the pointer, in the colour it would paint.</summary>
    private void RenderCursor()
    {
        using var context = _cursorVisual.RenderOpen();
        if (!CanPaint || _pointer is not { } pointer || _panning)
        {
            return;
        }

        var radius = Math.Max(BrushRadius * Scale(), 1);
        var color = IsEraser ? Colors.White : DefectPalette.ColorFor(ActiveClass);
        var outer = new Pen(Brushes.Black, 3);
        var inner = new Pen(new SolidColorBrush(color), 1.5);
        outer.Freeze();
        inner.Freeze();
        context.DrawEllipse(null, outer, pointer, radius, radius);
        context.DrawEllipse(null, inner, pointer, radius, radius);
    }
}

internal sealed class MaskCanvasAutomationPeer(MaskCanvas owner) : FrameworkElementAutomationPeer(owner)
{
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;

    protected override string GetClassNameCore() => nameof(MaskCanvas);

    protected override bool IsControlElementCore() => true;

    protected override bool IsContentElementCore() => true;
}

/// <summary>
/// The small picture of an image in the list. It loads the working copy when the row comes into
/// view (the list is virtualized) and decodes it away from the UI thread, at thumbnail size.
/// </summary>
public sealed class ThumbnailImage : Image
{
    public static readonly DependencyProperty ItemProperty = DependencyProperty.Register(
        nameof(Item), typeof(ImageItemViewModel), typeof(ThumbnailImage), new PropertyMetadata(null, static (d, _) => ((ThumbnailImage)d).Load()));

    private const int DecodeWidth = 96;

    // Thumbnails stay with their row for as long as the row exists, and go away with it.
    private static readonly ConditionalWeakTable<ImageItemViewModel, BitmapSource> Cache = [];
    private static readonly SemaphoreSlim Loads = new(4);

    private int _version;

    public ImageItemViewModel? Item
    {
        get => (ImageItemViewModel?)GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    private static BitmapImage Decode(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bitmap.DecodePixelWidth = DecodeWidth;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private async void Load()
    {
        var version = ++_version;
        var item = Item;
        if (item is null)
        {
            Source = null;
            return;
        }

        if (Cache.TryGetValue(item, out var cached))
        {
            Source = cached;
            return;
        }

        Source = null;
        BitmapSource? thumbnail = null;
        try
        {
            await Loads.WaitAsync();
            try
            {
                // The row may have scrolled away while this waited its turn.
                if (version != _version)
                {
                    return;
                }

                var bytes = await item.ReadWorkImageAsync();
                if (bytes is not null)
                {
                    thumbnail = await Task.Run(() => Decode(bytes));
                }
            }
            finally
            {
                Loads.Release();
            }
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or InvalidOperationException or ArgumentException or OutOfMemoryException or OperationCanceledException or System.Runtime.InteropServices.COMException)
        {
            // No thumbnail: the row still shows the name and the labels.
        }

        if (thumbnail is null)
        {
            return;
        }

        Cache.AddOrUpdate(item, thumbnail);
        if (version == _version)
        {
            Source = thumbnail;
        }
    }
}
