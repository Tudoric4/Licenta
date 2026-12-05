using System.Runtime.InteropServices;
using SkiaSharp;

namespace Licenta.Core.Dataset;

/// <summary>A rectangle of mask pixels. Empty when <see cref="Width"/> or <see cref="Height"/> is 0.</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public static PixelRect Empty => default;

    public bool IsEmpty => Width <= 0 || Height <= 0;

    public static PixelRect FromEdges(int left, int top, int right, int bottom) =>
        right > left && bottom > top ? new PixelRect(left, top, right - left, bottom - top) : Empty;

    /// <summary>The smallest rectangle that contains both.</summary>
    public PixelRect Union(PixelRect other)
    {
        if (IsEmpty)
        {
            return other;
        }

        if (other.IsEmpty)
        {
            return this;
        }

        var left = Math.Min(X, other.X);
        var top = Math.Min(Y, other.Y);
        return new PixelRect(left, top, Math.Max(X + Width, other.X + other.Width) - left, Math.Max(Y + Height, other.Y + other.Height) - top);
    }
}

/// <summary>
/// The mask being drawn over one image with the Brush tool: 512×512 values, 0 for background and
/// k for the defect type with class index k. Holds the strokes for undo and redo and knows
/// whether it differs from what was last saved. Not thread-safe: the editor uses it from the UI
/// thread only. Painting methods return the rectangle that changed, so the view repaints only that.
/// </summary>
public sealed class MaskDocument
{
    public const int Size = DatasetRules.WorkSize;
    public const int MinRadius = 1;
    public const int MaxRadius = 64;
    public const int MaxUndo = 64;

    private const double CoordinateLimit = 1_000_000;

    private readonly byte[] _pixels = new byte[Size * Size];

    // Marks the pixels the current stroke has already recorded, without clearing between strokes.
    private readonly int[] _touched = new int[Size * Size];
    private readonly List<Stroke> _undo = [];
    private readonly List<Stroke> _redo = [];
    private readonly List<int> _strokeIndices = [];
    private readonly List<byte> _strokeOld = [];

    private int _strokeSerial;
    private bool _inStroke;
    private byte _strokeValue;
    private int _strokeRadius;
    private double _lastX;
    private double _lastY;
    private bool _hasLast;
    private PixelRect _strokeBounds;

    private long _nextState = 1;
    private long _state;
    private long _savedState;

    public MaskDocument()
    {
    }

    /// <param name="pixels">Exactly <see cref="Size"/> × <see cref="Size"/> values, top row first.</param>
    public MaskDocument(ReadOnlySpan<byte> pixels)
    {
        if (pixels.Length != _pixels.Length)
        {
            throw new ArgumentException("A mask has exactly 512 x 512 values.", nameof(pixels));
        }

        pixels.CopyTo(_pixels);
    }

    /// <summary>Raised after a stroke ended, after undo, redo and clear, and after the mask was marked as saved.</summary>
    public event EventHandler? Changed;

    public ReadOnlySpan<byte> Pixels => _pixels;

    public bool CanUndo => !_inStroke && _undo.Count > 0;

    public bool CanRedo => !_inStroke && _redo.Count > 0;

    /// <summary>True when the mask differs from what was last saved (undoing back to that point clears it).</summary>
    public bool IsDirty => _state != _savedState;

    /// <summary>
    /// Identifies the content as it is now. Take it together with a copy of <see cref="Pixels"/>
    /// before storing that copy, and give it to <see cref="MarkSaved(long)"/> afterwards: what is
    /// drawn while the copy is being stored then still counts as not saved.
    /// </summary>
    public long Version => _state;

    public int CountDefectPixels()
    {
        var count = 0;
        foreach (var value in _pixels)
        {
            if (value != 0)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>Starts a stroke that sets pixels to <paramref name="value"/>: a class index to paint, 0 to erase.</summary>
    public void BeginStroke(byte value, int radius)
    {
        if (_inStroke)
        {
            EndStroke();
        }

        _inStroke = true;
        _strokeValue = value;
        _strokeRadius = Math.Clamp(radius, MinRadius, MaxRadius);
        _hasLast = false;
        _strokeBounds = PixelRect.Empty;
        _strokeIndices.Clear();
        _strokeOld.Clear();
        _strokeSerial++;
    }

    /// <summary>
    /// Continues the stroke to a point given in mask pixels (fractions allowed; the point may be
    /// outside the mask). The first point paints a dot, each later one a line from the previous.
    /// </summary>
    public PixelRect StrokeTo(double x, double y)
    {
        if (!_inStroke || !double.IsFinite(x) || !double.IsFinite(y))
        {
            return PixelRect.Empty;
        }

        // Far outside the mask nothing is painted anyway; this keeps the arithmetic below finite.
        x = Math.Clamp(x, -CoordinateLimit, CoordinateLimit);
        y = Math.Clamp(y, -CoordinateLimit, CoordinateLimit);

        var fromX = _hasLast ? _lastX : x;
        var fromY = _hasLast ? _lastY : y;
        _lastX = x;
        _lastY = y;
        _hasLast = true;

        var changed = PaintSegment(fromX, fromY, x, y);
        _strokeBounds = _strokeBounds.Union(changed);
        return changed;
    }

    /// <summary>Ends the stroke. Returns true when it changed anything; only then it can be undone.</summary>
    public bool EndStroke()
    {
        if (!_inStroke)
        {
            return false;
        }

        _inStroke = false;
        if (_strokeIndices.Count == 0)
        {
            return false;
        }

        Push(new Stroke([.. _strokeIndices], [.. _strokeOld], _strokeValue, _strokeBounds, _state, _nextState++));
        _strokeIndices.Clear();
        _strokeOld.Clear();
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Removes everything that is marked, as one step that can be undone.</summary>
    public PixelRect Clear()
    {
        if (_inStroke)
        {
            EndStroke();
        }

        var indices = new List<int>();
        var old = new List<byte>();
        int left = Size, top = Size, right = 0, bottom = 0;
        for (var i = 0; i < _pixels.Length; i++)
        {
            if (_pixels[i] == 0)
            {
                continue;
            }

            indices.Add(i);
            old.Add(_pixels[i]);
            _pixels[i] = 0;
            var x = i % Size;
            var y = i / Size;
            left = Math.Min(left, x);
            top = Math.Min(top, y);
            right = Math.Max(right, x + 1);
            bottom = Math.Max(bottom, y + 1);
        }

        if (indices.Count == 0)
        {
            return PixelRect.Empty;
        }

        var bounds = PixelRect.FromEdges(left, top, right, bottom);
        Push(new Stroke([.. indices], [.. old], 0, bounds, _state, _nextState++));
        Changed?.Invoke(this, EventArgs.Empty);
        return bounds;
    }

    public PixelRect Undo()
    {
        if (!CanUndo)
        {
            return PixelRect.Empty;
        }

        var stroke = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        for (var i = 0; i < stroke.Indices.Length; i++)
        {
            _pixels[stroke.Indices[i]] = stroke.Old[i];
        }

        _redo.Add(stroke);
        _state = stroke.Before;
        Changed?.Invoke(this, EventArgs.Empty);
        return stroke.Bounds;
    }

    public PixelRect Redo()
    {
        if (!CanRedo)
        {
            return PixelRect.Empty;
        }

        var stroke = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        foreach (var index in stroke.Indices)
        {
            _pixels[index] = stroke.Value;
        }

        _undo.Add(stroke);
        _state = stroke.After;
        Changed?.Invoke(this, EventArgs.Empty);
        return stroke.Bounds;
    }

    /// <summary>Call after the current content was stored: it becomes the reference for <see cref="IsDirty"/>.</summary>
    public void MarkSaved() => MarkSaved(_state);

    /// <summary>Call after the content identified by <paramref name="version"/> was stored.</summary>
    public void MarkSaved(long version)
    {
        _savedState = version;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Push(Stroke stroke)
    {
        _undo.Add(stroke);
        if (_undo.Count > MaxUndo)
        {
            _undo.RemoveAt(0);
        }

        _redo.Clear();
        _state = stroke.After;
    }

    /// <summary>Sets every pixel whose centre is within the brush radius of the segment.</summary>
    private PixelRect PaintSegment(double x0, double y0, double x1, double y1)
    {
        double radius = _strokeRadius;
        var left = Math.Max(0, (int)Math.Floor(Math.Min(x0, x1) - radius));
        var top = Math.Max(0, (int)Math.Floor(Math.Min(y0, y1) - radius));
        var right = Math.Min(Size, (int)Math.Ceiling(Math.Max(x0, x1) + radius) + 1);
        var bottom = Math.Min(Size, (int)Math.Ceiling(Math.Max(y0, y1) + radius) + 1);
        if (right <= left || bottom <= top)
        {
            return PixelRect.Empty;
        }

        var dx = x1 - x0;
        var dy = y1 - y0;
        var lengthSquared = (dx * dx) + (dy * dy);
        var radiusSquared = radius * radius;

        int changedLeft = Size, changedTop = Size, changedRight = 0, changedBottom = 0;
        for (var y = top; y < bottom; y++)
        {
            var py = y + 0.5;
            for (var x = left; x < right; x++)
            {
                var px = x + 0.5;

                // Distance from the pixel centre to the closest point of the segment.
                var t = lengthSquared > 0 ? Math.Clamp((((px - x0) * dx) + ((py - y0) * dy)) / lengthSquared, 0, 1) : 0;
                var cx = x0 + (t * dx) - px;
                var cy = y0 + (t * dy) - py;
                if ((cx * cx) + (cy * cy) > radiusSquared)
                {
                    continue;
                }

                var index = (y * Size) + x;
                if (_pixels[index] == _strokeValue)
                {
                    continue;
                }

                if (_touched[index] != _strokeSerial)
                {
                    _touched[index] = _strokeSerial;
                    _strokeIndices.Add(index);
                    _strokeOld.Add(_pixels[index]);
                }

                _pixels[index] = _strokeValue;
                changedLeft = Math.Min(changedLeft, x);
                changedTop = Math.Min(changedTop, y);
                changedRight = Math.Max(changedRight, x + 1);
                changedBottom = Math.Max(changedBottom, y + 1);
            }
        }

        return PixelRect.FromEdges(changedLeft, changedTop, changedRight, changedBottom);
    }

    /// <summary>One undoable change: which pixels, what they were, what they became, and the state before and after.</summary>
    private sealed record Stroke(int[] Indices, byte[] Old, byte Value, PixelRect Bounds, long Before, long After);
}

/// <summary>Stores a mask as a PNG with one 8-bit channel and reads it back (docs/dataset.md).</summary>
internal static class MaskCodec
{
    private const int Size = DatasetRules.WorkSize;

    /// <summary>A stored mask is far smaller; anything larger is not one of ours.</summary>
    public const long MaxFileBytes = 4L * 1024 * 1024;

    public static byte[] Encode(ReadOnlySpan<byte> pixels)
    {
        if (pixels.Length != Size * Size)
        {
            throw new ArgumentException("A mask has exactly 512 x 512 values.", nameof(pixels));
        }

        var copy = pixels.ToArray();
        var handle = GCHandle.Alloc(copy, GCHandleType.Pinned);
        try
        {
            using var pixmap = new SKPixmap(GrayInfo(), handle.AddrOfPinnedObject(), Size);
            using var png = pixmap.Encode(SKEncodedImageFormat.Png, 100)
                ?? throw new InvalidOperationException("The mask could not be encoded.");
            return png.ToArray();
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>
    /// Returns false unless the content is a 512×512 PNG with a single 8-bit channel whose values
    /// do not exceed <paramref name="maxClassIndex"/>.
    /// </summary>
    public static bool TryDecode(byte[] png, byte maxClassIndex, out byte[] pixels)
    {
        ArgumentNullException.ThrowIfNull(png);
        pixels = [];
        var decoded = new byte[Size * Size];
        if (!TryDecodeInto(png, decoded))
        {
            return false;
        }

        foreach (var value in decoded)
        {
            if (value > maxClassIndex)
            {
                return false;
            }
        }

        pixels = decoded;
        return true;
    }

    /// <summary>
    /// Decodes a 512×512 single-channel PNG into <paramref name="destination"/>, which must be
    /// exactly 512 × 512 bytes (a caller that decodes at a high rate passes a pooled array: this
    /// is the one place that does not allocate the 256 KiB itself). No value is checked.
    /// </summary>
    public static bool TryDecodeInto(byte[] png, byte[] destination)
    {
        ArgumentNullException.ThrowIfNull(png);
        ArgumentNullException.ThrowIfNull(destination);
        if (destination.Length < Size * Size)
        {
            throw new ArgumentException("The destination is smaller than a mask.", nameof(destination));
        }

        if (png.Length == 0 || png.LongLength > MaxFileBytes)
        {
            return false;
        }

        using var data = SKData.CreateCopy(png);
        using var codec = SKCodec.Create(data);
        if (codec is null
            || codec.EncodedFormat != SKEncodedImageFormat.Png
            || codec.Info.Width != Size
            || codec.Info.Height != Size
            || codec.Info.ColorType != SKColorType.Gray8)
        {
            return false;
        }

        var handle = GCHandle.Alloc(destination, GCHandleType.Pinned);
        try
        {
            return codec.GetPixels(GrayInfo(), handle.AddrOfPinnedObject()) == SKCodecResult.Success;
        }
        finally
        {
            handle.Free();
        }
    }

    private static SKImageInfo GrayInfo() => new(Size, Size, SKColorType.Gray8, SKAlphaType.Opaque);
}

/// <summary>Turns the name of an imported file into something safe to store and show.</summary>
internal static class OriginalNames
{
    private const string Fallback = "image";

    /// <summary>
    /// The file name without its folder, with control and text-direction characters removed and
    /// runs of spaces collapsed, cut to <see cref="DatasetRules.OriginalNameMaxLength"/>. Used
    /// for display only: files on disk are never named after it.
    /// </summary>
    public static string Sanitize(string? pathOrName)
    {
        if (string.IsNullOrEmpty(pathOrName))
        {
            return Fallback;
        }

        // Both separators, whatever the platform: the name may come from another system.
        var start = pathOrName.LastIndexOfAny(['/', '\\']) + 1;
        var name = pathOrName.AsSpan(start);

        var buffer = new char[Math.Min(name.Length, DatasetRules.OriginalNameMaxLength)];
        var length = 0;
        var previousSpace = true;
        foreach (var c in name)
        {
            if (length == buffer.Length)
            {
                break;
            }

            if (char.IsControl(c) || char.IsSurrogate(c) || IsDirectionMark(c))
            {
                continue;
            }

            var isSpace = char.IsWhiteSpace(c);
            if (isSpace && previousSpace)
            {
                continue;
            }

            buffer[length++] = isSpace ? ' ' : c;
            previousSpace = isSpace;
        }

        var result = new string(buffer, 0, length).Trim();
        return result.Length == 0 ? Fallback : result;
    }

    // Marks that reorder the text around them can make "gpj.exe" read as "exe.jpg".
    private static bool IsDirectionMark(char c) => c is (>= '‪' and <= '‮') or (>= '⁦' and <= '⁩') or '‎' or '‏' or '؜';
}
