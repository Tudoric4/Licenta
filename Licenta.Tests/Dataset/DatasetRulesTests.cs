using Licenta.Core.Dataset;

namespace Licenta.Tests.Dataset;

public sealed class DatasetRulesTests
{
    // ----- NormalizeName -----

    [Fact]
    public void A_name_is_trimmed()
    {
        Assert.Equal("Line 3", DatasetRules.NormalizeName("  Line 3\t ", 100));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    public void An_empty_or_blank_name_is_refused(string? value)
    {
        Assert.Null(DatasetRules.NormalizeName(value, 100));
    }

    [Theory]
    [InlineData("a\0b")]
    [InlineData("a\nb")]
    [InlineData("a\tb")]
    [InlineData("a\u007Fb")]
    [InlineData("a\u0085b")]
    public void A_name_with_a_control_character_inside_is_refused(string value)
    {
        Assert.Null(DatasetRules.NormalizeName(value, 100));
    }

    [Fact]
    public void The_length_limit_applies_after_trimming_and_is_inclusive()
    {
        var exactly = new string('x', DatasetRules.ProjectNameMaxLength);

        Assert.Equal(exactly, DatasetRules.NormalizeName("  " + exactly + "  ", DatasetRules.ProjectNameMaxLength));
        Assert.Null(DatasetRules.NormalizeName(exactly + "x", DatasetRules.ProjectNameMaxLength));
        Assert.Equal("x", DatasetRules.NormalizeName("x", 1));
        Assert.Null(DatasetRules.NormalizeName("xy", 1));
    }

    [Fact]
    public void A_name_keeps_inner_spaces_and_non_ascii_letters()
    {
        Assert.Equal("Placă  față", DatasetRules.NormalizeName("Placă  față", 100));
    }

    // ----- NormalizeDescription -----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("    ")]
    public void An_empty_description_becomes_null_and_is_valid(string? value)
    {
        Assert.Null(DatasetRules.NormalizeDescription(value, out var valid));
        Assert.True(valid);
    }

    [Fact]
    public void A_description_is_trimmed_and_limited_to_500_characters()
    {
        var exactly = new string('d', DatasetRules.ProjectDescriptionMaxLength);

        Assert.Equal("text", DatasetRules.NormalizeDescription("  text ", out var valid));
        Assert.True(valid);
        Assert.Equal(exactly, DatasetRules.NormalizeDescription(" " + exactly + " ", out valid));
        Assert.True(valid);

        Assert.Null(DatasetRules.NormalizeDescription(exactly + "d", out valid));
        Assert.False(valid);
    }

    [Fact]
    public void A_description_with_a_control_character_is_invalid()
    {
        Assert.Null(DatasetRules.NormalizeDescription("a\u0001b", out var valid));
        Assert.False(valid);
    }

    // ----- Test percent -----

    [Theory]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(20, true)]
    [InlineData(50, true)]
    [InlineData(51, false)]
    [InlineData(0, false)]
    [InlineData(-5, false)]
    [InlineData(int.MaxValue, false)]
    [InlineData(int.MinValue, false)]
    public void The_test_percent_must_be_between_5_and_50(int value, bool expected)
    {
        Assert.Equal(expected, DatasetRules.IsValidTestPercent(value));
    }

    [Fact]
    public void The_default_test_percent_is_valid()
    {
        Assert.True(DatasetRules.IsValidTestPercent(DatasetRules.DefaultTestPercent));
    }

    // ----- ROI -----

    [Theory]
    [InlineData(0, 0, 10000, 10000, true)]
    [InlineData(0, 0, 500, 500, true)]
    [InlineData(9500, 9500, 500, 500, true)]
    [InlineData(2500, 2500, 5000, 5000, true)]
    [InlineData(-1, 0, 5000, 5000, false)]
    [InlineData(0, -1, 5000, 5000, false)]
    [InlineData(0, 0, 499, 5000, false)]
    [InlineData(0, 0, 5000, 499, false)]
    [InlineData(0, 0, 0, 0, false)]
    [InlineData(5001, 0, 5000, 5000, false)]
    [InlineData(0, 5001, 5000, 5000, false)]
    [InlineData(9501, 0, 500, 500, false)]
    [InlineData(0, 0, 10001, 10000, false)]
    [InlineData(0, 0, 10000, 10001, false)]
    public void A_region_of_interest_follows_the_documented_bounds(int x, int y, int width, int height, bool expected)
    {
        Assert.Equal(expected, DatasetRules.IsValid(new RegionOfInterest(x, y, width, height)));
    }

    [Theory]
    [InlineData(int.MaxValue, 0, 500, 500)]
    [InlineData(0, int.MaxValue, 500, 500)]
    [InlineData(int.MaxValue, 0, int.MaxValue, 500)]
    [InlineData(0, 0, int.MaxValue, int.MaxValue)]
    [InlineData(int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue)]
    [InlineData(int.MinValue, 0, 500, 500)]
    [InlineData(0, int.MinValue, 500, 500)]
    [InlineData(0, 0, int.MinValue, int.MinValue)]
    [InlineData(int.MaxValue - 499, 0, 500, 500)]
    [InlineData(2, 0, int.MaxValue - 1, 500)]
    public void Overflowing_values_never_make_a_region_valid(int x, int y, int width, int height)
    {
        Assert.False(DatasetRules.IsValid(new RegionOfInterest(x, y, width, height)));
    }

    // ----- Image size -----

    [Theory]
    [InlineData(16, 16, true)]
    [InlineData(15, 16, false)]
    [InlineData(16, 15, false)]
    [InlineData(12000, 3333, true)]
    [InlineData(12000, 3334, false)]
    [InlineData(12001, 16, false)]
    [InlineData(16, 12001, false)]
    [InlineData(6324, 6324, true)]
    [InlineData(6325, 6325, false)]
    [InlineData(8000, 5000, true)]
    [InlineData(8000, 5001, false)]
    [InlineData(0, 0, false)]
    [InlineData(-1, 100, false)]
    [InlineData(100, -1, false)]
    [InlineData(int.MaxValue, int.MaxValue, false)]
    [InlineData(int.MinValue, int.MinValue, false)]
    public void An_image_size_has_per_side_and_total_pixel_limits(int width, int height, bool expected)
    {
        Assert.Equal(expected, DatasetRules.IsValidImageSize(width, height));
    }

    [Fact]
    public void The_pixel_limit_is_forty_million_and_the_product_does_not_overflow_an_int()
    {
        Assert.Equal(40_000_000L, DatasetRules.MaxImagePixels);

        // 12000 x 12000 = 144 million still fits in a long; 65536 x 65536 would overflow an int.
        Assert.False(DatasetRules.IsValidImageSize(12000, 12000));
        Assert.True(DatasetRules.IsValidImageSize(8000, 5000));
    }

    [Fact]
    public void The_documented_constants_have_the_documented_values()
    {
        Assert.Equal(100, DatasetRules.ProjectNameMaxLength);
        Assert.Equal(500, DatasetRules.ProjectDescriptionMaxLength);
        Assert.Equal(60, DatasetRules.DefectTypeNameMaxLength);
        Assert.Equal(32, DatasetRules.MaxDefectTypesPerProject);
        Assert.Equal(150, DatasetRules.OriginalNameMaxLength);
        Assert.Equal(52_428_800L, DatasetRules.MaxImageFileBytes);
        Assert.Equal(512, DatasetRules.WorkSize);
        Assert.Equal(500, DatasetRules.ImagePageSize);
        Assert.Equal(10_000, RegionOfInterest.Full);
    }
}
