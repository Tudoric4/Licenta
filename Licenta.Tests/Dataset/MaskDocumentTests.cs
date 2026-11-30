using Licenta.Core.Dataset;

namespace Licenta.Tests.Dataset;

public sealed class MaskDocumentTests
{
    private const int Size = MaskDocument.Size;

    private static int At(int x, int y) => (y * Size) + x;

    /// <summary>The pixels a stroke must set: every pixel whose centre is within the radius of the segment (the documented rule).</summary>
    private static byte[] Expected(byte[] before, byte value, double radius, params (double X0, double Y0, double X1, double Y1)[] segments)
    {
        var result = (byte[])before.Clone();
        foreach (var (x0, y0, x1, y1) in segments)
        {
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    if (DistanceToSegment(x + 0.5, y + 0.5, x0, y0, x1, y1) <= radius)
                    {
                        result[At(x, y)] = value;
                    }
                }
            }
        }

        return result;
    }

    private static double DistanceToSegment(double px, double py, double x0, double y0, double x1, double y1)
    {
        var vx = x1 - x0;
        var vy = y1 - y0;
        var lengthSquared = (vx * vx) + (vy * vy);
        if (lengthSquared == 0)
        {
            return Math.Sqrt(((px - x0) * (px - x0)) + ((py - y0) * (py - y0)));
        }

        var t = Math.Clamp((((px - x0) * vx) + ((py - y0) * vy)) / lengthSquared, 0, 1);
        var cx = x0 + (t * vx);
        var cy = y0 + (t * vy);
        return Math.Sqrt(((px - cx) * (px - cx)) + ((py - cy) * (py - cy)));
    }

    private static PixelRect Dot(MaskDocument mask, byte value, int radius, double x, double y)
    {
        mask.BeginStroke(value, radius);
        var rect = mask.StrokeTo(x, y);
        mask.EndStroke();
        return rect;
    }

    private static PixelRect Line(MaskDocument mask, byte value, int radius, double x0, double y0, double x1, double y1)
    {
        mask.BeginStroke(value, radius);
        var rect = mask.StrokeTo(x0, y0);
        rect = rect.Union(mask.StrokeTo(x1, y1));
        mask.EndStroke();
        return rect;
    }

    private static byte[] Snapshot(MaskDocument mask) => mask.Pixels.ToArray();

    private static void AssertContainsAllChanges(byte[] before, byte[] after, PixelRect rect)
    {
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                if (before[At(x, y)] != after[At(x, y)])
                {
                    Assert.True(
                        !rect.IsEmpty && x >= rect.X && x < rect.X + rect.Width && y >= rect.Y && y < rect.Y + rect.Height,
                        $"Pixel ({x},{y}) changed but is outside {rect}.");
                }
            }
        }
    }

    // ----- construction -----

    [Fact]
    public void A_new_mask_is_empty_clean_and_cannot_be_undone()
    {
        var mask = new MaskDocument();

        Assert.Equal(Size * Size, mask.Pixels.Length);
        Assert.All(mask.Pixels.ToArray(), v => Assert.Equal(0, v));
        Assert.False(mask.IsDirty);
        Assert.False(mask.CanUndo);
        Assert.False(mask.CanRedo);
        Assert.Equal(0, mask.CountDefectPixels());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(Size * Size - 1)]
    [InlineData(Size * Size + 1)]
    public void A_wrong_sized_array_is_refused(int length)
    {
        Assert.Throws<ArgumentException>(() => new MaskDocument(new byte[length]));
    }

    [Fact]
    public void A_mask_made_from_pixels_copies_them_and_starts_clean()
    {
        var source = new byte[Size * Size];
        source[At(10, 10)] = 3;

        var mask = new MaskDocument(source);
        source[At(10, 10)] = 9;
        source[At(11, 11)] = 9;

        Assert.Equal(3, mask.Pixels[At(10, 10)]);
        Assert.Equal(0, mask.Pixels[At(11, 11)]);
        Assert.False(mask.IsDirty);
        Assert.Equal(1, mask.CountDefectPixels());
    }

    // ----- painting -----

    [Fact]
    public void A_dot_paints_the_circle_of_the_radius()
    {
        var mask = new MaskDocument();

        var rect = Dot(mask, 2, 7, 200.3, 150.8);

        var expected = Expected(new byte[Size * Size], 2, 7, (200.3, 150.8, 200.3, 150.8));
        Assert.Equal(expected, Snapshot(mask));
        Assert.True(mask.CountDefectPixels() > 100);
        AssertContainsAllChanges(new byte[Size * Size], Snapshot(mask), rect);
    }

    [Fact]
    public void A_line_paints_a_capsule_around_the_segment()
    {
        var mask = new MaskDocument();

        var rect = Line(mask, 5, 4, 50.3, 60.7, 180.9, 120.2);

        var expected = Expected(new byte[Size * Size], 5, 4, (50.3, 60.7, 180.9, 120.2));
        Assert.Equal(expected, Snapshot(mask));
        AssertContainsAllChanges(new byte[Size * Size], Snapshot(mask), rect);
    }

    [Fact]
    public void A_stroke_of_several_points_paints_each_segment()
    {
        var mask = new MaskDocument();
        mask.BeginStroke(1, 3);
        mask.StrokeTo(20.3, 20.3);
        mask.StrokeTo(100.7, 30.1);
        mask.StrokeTo(100.7, 200.9);
        mask.EndStroke();

        var expected = Expected(new byte[Size * Size], 1, 3, (20.3, 20.3, 20.3, 20.3), (20.3, 20.3, 100.7, 30.1), (100.7, 30.1, 100.7, 200.9));
        Assert.Equal(expected, Snapshot(mask));
        Assert.True(mask.CanUndo);
    }

    [Fact]
    public void Painting_at_the_border_is_clipped_and_does_not_wrap()
    {
        var mask = new MaskDocument();

        var rect = Dot(mask, 1, 10, 0.2, 0.2);
        Dot(mask, 1, 10, 511.7, 511.9);
        Dot(mask, 1, 10, 511.4, 0.3);

        var expected = Expected(new byte[Size * Size], 1, 10, (0.2, 0.2, 0.2, 0.2), (511.7, 511.9, 511.7, 511.9), (511.4, 0.3, 511.4, 0.3));
        Assert.Equal(expected, Snapshot(mask));
        Assert.Equal(0, mask.Pixels[At(Size - 1, 100)]);
        Assert.Equal(0, mask.Pixels[At(0, Size - 1)]);
        Assert.Equal(0, rect.X);
        Assert.Equal(0, rect.Y);
    }

    [Fact]
    public void Points_outside_the_mask_paint_nothing_and_the_part_inside_a_long_segment_is_painted()
    {
        var mask = new MaskDocument();

        Assert.True(Dot(mask, 1, 5, -100, -100).IsEmpty);
        Assert.True(Dot(mask, 1, 5, 700, 100).IsEmpty);
        Assert.Equal(0, mask.CountDefectPixels());
        Assert.False(mask.CanUndo);

        Line(mask, 1, 5, -300.5, 256.2, 800.5, 256.2);

        Assert.Equal(Expected(new byte[Size * Size], 1, 5, (-300.5, 256.2, 800.5, 256.2)), Snapshot(mask));
        Assert.Equal(1, mask.Pixels[At(0, 256)]);
        Assert.Equal(1, mask.Pixels[At(Size - 1, 256)]);
    }

    [Fact]
    public void A_point_outside_the_mask_still_continues_the_line_from_the_previous_point()
    {
        var mask = new MaskDocument();
        mask.BeginStroke(1, 3);
        mask.StrokeTo(400.5, 100.5);
        mask.StrokeTo(600.5, 100.5);
        mask.EndStroke();

        Assert.Equal(Expected(new byte[Size * Size], 1, 3, (400.5, 100.5, 400.5, 100.5), (400.5, 100.5, 600.5, 100.5)), Snapshot(mask));
    }

    [Fact]
    public void The_radius_is_clamped_to_the_allowed_range()
    {
        var smallest = new MaskDocument();
        Dot(smallest, 1, 0, 100.3, 100.3);
        Dot(smallest, 1, -50, 300.3, 300.3);
        Assert.Equal(
            Expected(new byte[Size * Size], 1, MaskDocument.MinRadius, (100.3, 100.3, 100.3, 100.3), (300.3, 300.3, 300.3, 300.3)),
            Snapshot(smallest));

        var largest = new MaskDocument();
        Dot(largest, 1, 1000, 256.3, 256.3);
        Dot(largest, 1, int.MaxValue, 256.3, 256.3);
        Assert.Equal(Expected(new byte[Size * Size], 1, MaskDocument.MaxRadius, (256.3, 256.3, 256.3, 256.3)), Snapshot(largest));
    }

    [Fact]
    public void The_eraser_sets_pixels_back_to_zero_and_can_be_undone()
    {
        var mask = new MaskDocument();
        Dot(mask, 4, 30, 200, 200);
        var painted = Snapshot(mask);

        var rect = Dot(mask, 0, 10, 200, 200);

        var erased = Snapshot(mask);
        Assert.Equal(Expected(painted, 0, 10, (200, 200, 200, 200)), erased);
        Assert.Equal(0, mask.Pixels[At(200, 200)]);
        Assert.NotEqual(painted, erased);
        AssertContainsAllChanges(painted, erased, rect);

        mask.Undo();
        Assert.Equal(painted, Snapshot(mask));
    }

    [Fact]
    public void Painting_over_another_class_replaces_it()
    {
        var mask = new MaskDocument();
        Dot(mask, 1, 20, 100, 100);

        Dot(mask, 2, 20, 110, 100);

        Assert.Equal(2, mask.Pixels[At(110, 100)]);
        Assert.Equal(1, mask.Pixels[At(85, 100)]);
    }

    [Fact]
    public void The_rectangle_of_every_call_contains_every_pixel_it_changed()
    {
        var mask = new MaskDocument();
        var random = new Random(8);
        for (var i = 0; i < 40; i++)
        {
            var before = Snapshot(mask);
            mask.BeginStroke((byte)random.Next(0, 6), random.Next(1, 30));
            var x = random.NextDouble() * 600 - 44;
            var y = random.NextDouble() * 600 - 44;
            var first = mask.StrokeTo(x, y);
            AssertContainsAllChanges(before, Snapshot(mask), first);

            var mid = Snapshot(mask);
            var second = mask.StrokeTo(random.NextDouble() * 600 - 44, random.NextDouble() * 600 - 44);
            AssertContainsAllChanges(mid, Snapshot(mask), second);
            mask.EndStroke();
        }
    }

    [Fact]
    public void Non_finite_points_are_ignored()
    {
        var mask = new MaskDocument();
        mask.BeginStroke(1, 5);

        Assert.True(mask.StrokeTo(double.NaN, 10).IsEmpty);
        Assert.True(mask.StrokeTo(10, double.NaN).IsEmpty);
        Assert.True(mask.StrokeTo(double.PositiveInfinity, 10).IsEmpty);
        Assert.True(mask.StrokeTo(10, double.NegativeInfinity).IsEmpty);
        Assert.False(mask.EndStroke());

        Assert.Equal(0, mask.CountDefectPixels());
    }

    [Fact]
    public void A_non_finite_point_does_not_become_the_start_of_the_next_line()
    {
        var mask = new MaskDocument();
        mask.BeginStroke(1, 3);
        mask.StrokeTo(double.NaN, double.NaN);
        mask.StrokeTo(100.5, 100.5);
        mask.StrokeTo(double.PositiveInfinity, 100.5);
        mask.StrokeTo(120.5, 100.5);
        mask.EndStroke();

        Assert.Equal(Expected(new byte[Size * Size], 1, 3, (100.5, 100.5, 100.5, 100.5), (100.5, 100.5, 120.5, 100.5)), Snapshot(mask));
    }

    [Fact]
    public void StrokeTo_without_a_stroke_does_nothing()
    {
        var mask = new MaskDocument();

        Assert.True(mask.StrokeTo(50, 50).IsEmpty);
        Assert.False(mask.EndStroke());
        Assert.Equal(0, mask.CountDefectPixels());
    }

    [Fact]
    public void Beginning_a_stroke_during_a_stroke_ends_the_previous_one_as_its_own_undo_step()
    {
        var mask = new MaskDocument();
        mask.BeginStroke(1, 5);
        mask.StrokeTo(100, 100);
        var afterFirst = Snapshot(mask);

        mask.BeginStroke(2, 5);
        mask.StrokeTo(300, 300);
        mask.EndStroke();

        Assert.Equal(1, mask.Pixels[At(100, 100)]);
        Assert.Equal(2, mask.Pixels[At(300, 300)]);

        mask.Undo();
        Assert.Equal(afterFirst, Snapshot(mask));
        mask.Undo();
        Assert.Equal(0, mask.CountDefectPixels());
        Assert.False(mask.CanUndo);
    }

    [Fact]
    public void A_new_stroke_starts_without_the_last_point_of_the_previous_one()
    {
        var mask = new MaskDocument();
        Dot(mask, 1, 3, 50.5, 50.5);
        mask.BeginStroke(1, 3);
        mask.StrokeTo(400.5, 400.5);
        mask.EndStroke();

        // No line from (50, 50) to (400, 400).
        Assert.Equal(0, mask.Pixels[At(225, 225)]);
    }

    [Fact]
    public void Undo_and_redo_are_not_available_during_a_stroke()
    {
        var mask = new MaskDocument();
        Dot(mask, 1, 5, 100, 100);
        mask.Undo();
        Assert.True(mask.CanRedo);

        mask.BeginStroke(1, 5);

        Assert.False(mask.CanUndo);
        Assert.False(mask.CanRedo);
        Assert.True(mask.Undo().IsEmpty);
        Assert.True(mask.Redo().IsEmpty);
    }

    // ----- no-op strokes -----

    [Fact]
    public void A_stroke_that_changes_nothing_is_not_undoable_and_not_dirty()
    {
        var mask = new MaskDocument();
        Dot(mask, 3, 10, 100, 100);
        mask.MarkSaved();
        var raised = 0;
        mask.Changed += (_, _) => raised++;

        // Same class on the same place, eraser on an empty place, and a dot outside.
        mask.BeginStroke(3, 5);
        mask.StrokeTo(100, 100);
        Assert.False(mask.EndStroke());
        mask.BeginStroke(0, 5);
        mask.StrokeTo(400, 400);
        Assert.False(mask.EndStroke());
        Dot(mask, 1, 5, -50, -50);

        Assert.Equal(0, raised);
        Assert.False(mask.IsDirty);
        mask.Undo();
        Assert.Equal(0, mask.CountDefectPixels());

        // The only undo step was the first dot; the no-op strokes added none.
        Assert.False(mask.CanUndo);
    }

    // ----- undo and redo -----

    [Fact]
    public void Undo_and_redo_restore_the_exact_contents_across_overlapping_strokes_of_different_classes()
    {
        var mask = new MaskDocument();
        var states = new List<byte[]> { Snapshot(mask) };
        var strokes = new (byte Value, int Radius, double X0, double Y0, double X1, double Y1)[]
        {
            (1, 20, 100, 100, 160, 120),
            (2, 25, 130, 110, 200, 180),
            (3, 12, 110, 100, 140, 140),
            (0, 15, 120, 110, 150, 130),
            (2, 30, 300, 300, 330, 310),
            (1, 40, 150, 150, 320, 300),
        };

        foreach (var (value, radius, x0, y0, x1, y1) in strokes)
        {
            Line(mask, value, radius, x0, y0, x1, y1);
            states.Add(Snapshot(mask));
        }

        for (var i = strokes.Length - 1; i >= 0; i--)
        {
            mask.Undo();
            Assert.Equal(states[i], Snapshot(mask));
        }

        Assert.False(mask.CanUndo);

        for (var i = 1; i <= strokes.Length; i++)
        {
            mask.Redo();
            Assert.Equal(states[i], Snapshot(mask));
        }

        Assert.False(mask.CanRedo);
    }

    [Fact]
    public void Undo_returns_the_area_that_changed_back()
    {
        var mask = new MaskDocument();
        Dot(mask, 1, 20, 100, 100);
        var painted = Snapshot(mask);

        var undone = mask.Undo();
        AssertContainsAllChanges(painted, Snapshot(mask), undone);
        var redone = mask.Redo();
        AssertContainsAllChanges(new byte[Size * Size], Snapshot(mask), redone);
        Assert.False(undone.IsEmpty);
        Assert.False(redone.IsEmpty);
    }

    [Fact]
    public void A_new_stroke_clears_the_redo_steps()
    {
        var mask = new MaskDocument();
        Dot(mask, 1, 5, 100, 100);
        Dot(mask, 2, 5, 200, 200);
        mask.Undo();
        Assert.True(mask.CanRedo);

        Dot(mask, 3, 5, 300, 300);

        Assert.False(mask.CanRedo);
        Assert.True(mask.Redo().IsEmpty);
        Assert.Equal(0, mask.Pixels[At(200, 200)]);
        Assert.Equal(3, mask.Pixels[At(300, 300)]);
    }

    [Fact]
    public void Undo_and_redo_with_nothing_to_do_return_an_empty_rectangle_and_stay_quiet()
    {
        var mask = new MaskDocument();
        var raised = 0;
        mask.Changed += (_, _) => raised++;

        Assert.True(mask.Undo().IsEmpty);
        Assert.True(mask.Redo().IsEmpty);
        Assert.Equal(0, raised);
    }

    [Fact]
    public void Only_the_last_sixty_four_steps_can_be_undone()
    {
        var mask = new MaskDocument();
        var states = new List<byte[]> { Snapshot(mask) };
        for (var i = 0; i < MaskDocument.MaxUndo + 6; i++)
        {
            Dot(mask, 1, 2, 10 + ((i % 40) * 12), 10 + ((i / 40) * 12));
            states.Add(Snapshot(mask));
        }

        var steps = 0;
        while (mask.CanUndo)
        {
            mask.Undo();
            steps++;
        }

        Assert.Equal(MaskDocument.MaxUndo, steps);

        // The first six dots stay: they fell off the history, not off the mask.
        Assert.Equal(states[6], Snapshot(mask));
        Assert.True(mask.CountDefectPixels() > 0);
    }

    // ----- Clear -----

    [Fact]
    public void Clear_is_one_undo_step_and_returns_the_area_it_emptied()
    {
        var mask = new MaskDocument();
        Dot(mask, 1, 10, 100, 100);
        Dot(mask, 2, 10, 400, 300);
        var painted = Snapshot(mask);

        var rect = mask.Clear();

        Assert.Equal(0, mask.CountDefectPixels());
        AssertContainsAllChanges(painted, Snapshot(mask), rect);
        mask.Undo();
        Assert.Equal(painted, Snapshot(mask));
        Assert.True(mask.CanUndo);
    }

    [Fact]
    public void Clearing_an_empty_mask_changes_nothing()
    {
        var mask = new MaskDocument();
        var raised = 0;
        mask.Changed += (_, _) => raised++;

        Assert.True(mask.Clear().IsEmpty);

        Assert.False(mask.CanUndo);
        Assert.False(mask.IsDirty);
        Assert.Equal(0, raised);
    }

    [Fact]
    public void Clear_during_a_stroke_ends_the_stroke_first()
    {
        var mask = new MaskDocument();
        mask.BeginStroke(1, 5);
        mask.StrokeTo(100, 100);

        mask.Clear();

        Assert.Equal(0, mask.CountDefectPixels());
        Assert.True(mask.CanUndo);
        mask.Undo();
        Assert.Equal(1, mask.Pixels[At(100, 100)]);
        mask.Undo();
        Assert.Equal(0, mask.CountDefectPixels());
    }

    // ----- IsDirty -----

    [Fact]
    public void IsDirty_follows_the_saved_state_through_undo_and_redo()
    {
        var mask = new MaskDocument();
        Assert.False(mask.IsDirty);

        Dot(mask, 1, 5, 100, 100);
        Assert.True(mask.IsDirty);

        mask.MarkSaved();
        Assert.False(mask.IsDirty);

        // Past the saved state, and back.
        mask.Undo();
        Assert.True(mask.IsDirty);
        mask.Redo();
        Assert.False(mask.IsDirty);

        // A further change, then undone back to the saved state.
        Dot(mask, 2, 5, 200, 200);
        Assert.True(mask.IsDirty);
        mask.Undo();
        Assert.False(mask.IsDirty);
    }

    [Fact]
    public void A_mask_saved_in_its_original_state_is_dirty_once_changed_and_clean_after_undoing_back()
    {
        var mask = new MaskDocument();
        mask.MarkSaved();

        Dot(mask, 1, 5, 100, 100);
        Assert.True(mask.IsDirty);
        mask.Undo();

        Assert.False(mask.IsDirty);
    }

    [Fact]
    public void Clear_makes_the_mask_dirty_and_undoing_it_makes_it_clean_again()
    {
        var mask = new MaskDocument();
        Dot(mask, 1, 5, 100, 100);
        mask.MarkSaved();

        mask.Clear();
        Assert.True(mask.IsDirty);
        mask.Undo();

        Assert.False(mask.IsDirty);
    }

    // ----- Changed -----

    [Fact]
    public void Changed_is_raised_after_a_stroke_undo_redo_clear_and_mark_saved()
    {
        var mask = new MaskDocument();
        var raised = 0;
        mask.Changed += (_, _) => raised++;

        mask.BeginStroke(1, 5);
        mask.StrokeTo(100, 100);
        Assert.Equal(0, raised);
        mask.EndStroke();
        Assert.Equal(1, raised);

        mask.Undo();
        Assert.Equal(2, raised);
        mask.Redo();
        Assert.Equal(3, raised);
        mask.Clear();
        Assert.Equal(4, raised);
        mask.MarkSaved();
        Assert.Equal(5, raised);
    }

    [Fact]
    public void Changed_is_raised_with_the_mask_as_sender_after_the_state_is_final()
    {
        var mask = new MaskDocument();
        object? sender = null;
        bool? dirtyInHandler = null;
        bool? canUndoInHandler = null;
        mask.Changed += (s, _) =>
        {
            sender = s;
            dirtyInHandler = mask.IsDirty;
            canUndoInHandler = mask.CanUndo;
        };

        Dot(mask, 1, 5, 100, 100);

        Assert.Same(mask, sender);
        Assert.True(dirtyInHandler);
        Assert.True(canUndoInHandler);
    }

    // ----- counting -----

    [Fact]
    public void CountDefectPixels_counts_every_non_zero_value()
    {
        var pixels = new byte[Size * Size];
        pixels[0] = 1;
        pixels[5] = 255;
        pixels[Size * Size - 1] = 7;

        Assert.Equal(3, new MaskDocument(pixels).CountDefectPixels());
    }

    // ----- PixelRect -----

    [Fact]
    public void An_empty_rectangle_is_the_identity_of_union()
    {
        var rect = new PixelRect(10, 20, 30, 40);

        Assert.Equal(rect, PixelRect.Empty.Union(rect));
        Assert.Equal(rect, rect.Union(PixelRect.Empty));
        Assert.True(PixelRect.Empty.Union(PixelRect.Empty).IsEmpty);
    }

    [Fact]
    public void Union_is_the_smallest_rectangle_that_contains_both()
    {
        var a = new PixelRect(10, 10, 10, 10);
        var b = new PixelRect(30, 5, 5, 8);

        var union = a.Union(b);

        Assert.Equal(new PixelRect(10, 5, 25, 15), union);
        Assert.Equal(union, b.Union(a));
        Assert.Equal(a, a.Union(new PixelRect(12, 12, 2, 2)));
    }

    [Fact]
    public void A_rectangle_without_width_or_height_is_empty()
    {
        Assert.True(new PixelRect(5, 5, 0, 10).IsEmpty);
        Assert.True(new PixelRect(5, 5, 10, 0).IsEmpty);
        Assert.True(new PixelRect(5, 5, -3, 10).IsEmpty);
        Assert.False(new PixelRect(0, 0, 1, 1).IsEmpty);
    }

    [Fact]
    public void FromEdges_builds_a_rectangle_or_an_empty_one()
    {
        Assert.Equal(new PixelRect(2, 3, 8, 7), PixelRect.FromEdges(2, 3, 10, 10));
        Assert.True(PixelRect.FromEdges(5, 5, 5, 10).IsEmpty);
        Assert.True(PixelRect.FromEdges(5, 5, 10, 4).IsEmpty);
        Assert.True(PixelRect.FromEdges(10, 10, 2, 2).IsEmpty);
    }

    // ----- extreme coordinates -----

    [Theory]
    [InlineData(3_000_000_000.0)]
    [InlineData(1e15)]
    [InlineData(1e300)]
    public void A_segment_that_ends_far_outside_the_mask_still_paints_the_part_that_is_inside(double far)
    {
        var mask = new MaskDocument();
        mask.BeginStroke(1, 3);
        mask.StrokeTo(100.5, 100.5);
        mask.StrokeTo(far, 100.5);
        mask.EndStroke();

        // The mask is clipped to 512 pixels: the line runs from x = 100 to the right border.
        Assert.Equal(1, mask.Pixels[At(Size - 1, 100)]);
        Assert.Equal(1, mask.Pixels[At(300, 100)]);
    }

    [Fact]
    public void Marking_an_earlier_version_as_saved_leaves_later_strokes_unsaved()
    {
        var mask = new MaskDocument();
        Dot(mask, 1, 3, 10, 10);
        var version = mask.Version;
        Dot(mask, 1, 3, 200, 200);

        mask.MarkSaved(version);
        Assert.True(mask.IsDirty);

        mask.Undo();
        Assert.False(mask.IsDirty);
        Assert.Equal(version, mask.Version);
    }
}
