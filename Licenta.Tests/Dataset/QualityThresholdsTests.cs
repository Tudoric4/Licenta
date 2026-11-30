using Licenta.Core.Dataset;

namespace Licenta.Tests.Dataset;

public sealed class QualityThresholdsTests
{
    [Fact]
    public void The_defaults_are_the_values_of_the_plan()
    {
        var defaults = QualityThresholds.Default;

        Assert.Equal(100, defaults.MinOkImages);
        Assert.Equal(30, defaults.MinImagesPerDefectType);
        Assert.Equal(990, defaults.TargetAccuracyPermille);
        Assert.Equal(300, defaults.MinTestImages);
        Assert.True(DatasetRules.IsValid(defaults));
    }

    // ceil(3000 / (1000 - permille))
    [Theory]
    [InlineData(990, 300)]
    [InlineData(999, 3000)]
    [InlineData(900, 30)]
    [InlineData(995, 600)]
    [InlineData(950, 60)]
    [InlineData(980, 150)]
    [InlineData(997, 1000)]
    // not exact: 3000 / 70 = 42.86, 3000 / 80 = 37.5, 3000 / 7 = 428.57, 3000 / 40 = 75
    [InlineData(930, 43)]
    [InlineData(920, 38)]
    [InlineData(993, 429)]
    [InlineData(960, 75)]
    // 3000 / 31 = 96.77, 3000 / 29 = 103.4
    [InlineData(969, 97)]
    [InlineData(971, 104)]
    public void The_test_set_size_follows_the_rule_of_three(int permille, int expected)
    {
        Assert.Equal(expected, new QualityThresholds(100, 30, permille).MinTestImages);
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(1001)]
    [InlineData(5000)]
    public void A_target_of_a_hundred_percent_or_more_does_not_divide_by_zero(int permille)
    {
        // Not a valid target, but reading the size must not throw.
        Assert.Equal(3000, new QualityThresholds(100, 30, permille).MinTestImages);
    }

    [Fact]
    public void The_test_set_size_never_decreases_as_the_target_rises()
    {
        var previous = 0;
        for (var permille = DatasetRules.MinTargetAccuracyPermille; permille <= DatasetRules.MaxTargetAccuracyPermille; permille++)
        {
            var size = new QualityThresholds(100, 30, permille).MinTestImages;

            Assert.True(size >= previous, $"{permille}: {size} < {previous}");

            // With that many pictures and no mistake, the claimed error rate (3 / n) is within the target.
            Assert.True(3000d / size <= 1000 - permille, $"{permille}: {size} is not enough");
            previous = size;
        }
    }

    [Theory]
    [InlineData(10, 5, 900, true)]
    [InlineData(100000, 100000, 999, true)]
    [InlineData(100, 30, 990, true)]
    [InlineData(9, 30, 990, false)]
    [InlineData(100001, 30, 990, false)]
    [InlineData(0, 30, 990, false)]
    [InlineData(-10, 30, 990, false)]
    [InlineData(100, 4, 990, false)]
    [InlineData(100, 100001, 990, false)]
    [InlineData(100, 0, 990, false)]
    [InlineData(100, -5, 990, false)]
    [InlineData(100, 30, 899, false)]
    [InlineData(100, 30, 1000, false)]
    [InlineData(100, 30, 0, false)]
    [InlineData(100, 30, -990, false)]
    [InlineData(int.MaxValue, 30, 990, false)]
    [InlineData(100, int.MinValue, 990, false)]
    public void The_thresholds_are_valid_only_inside_their_ranges(int minOk, int minPerType, int permille, bool valid)
    {
        Assert.Equal(valid, DatasetRules.IsValid(new QualityThresholds(minOk, minPerType, permille)));
    }

    [Fact]
    public void Each_bound_is_checked_on_its_own()
    {
        Assert.False(DatasetRules.IsValid(new QualityThresholds(DatasetRules.MinOkImagesLowest - 1, 30, 990)));
        Assert.True(DatasetRules.IsValid(new QualityThresholds(DatasetRules.MinOkImagesLowest, 30, 990)));
        Assert.True(DatasetRules.IsValid(new QualityThresholds(DatasetRules.ThresholdImagesHighest, 30, 990)));
        Assert.False(DatasetRules.IsValid(new QualityThresholds(DatasetRules.ThresholdImagesHighest + 1, 30, 990)));

        Assert.False(DatasetRules.IsValid(new QualityThresholds(100, DatasetRules.MinImagesPerDefectTypeLowest - 1, 990)));
        Assert.True(DatasetRules.IsValid(new QualityThresholds(100, DatasetRules.MinImagesPerDefectTypeLowest, 990)));
        Assert.True(DatasetRules.IsValid(new QualityThresholds(100, DatasetRules.ThresholdImagesHighest, 990)));
        Assert.False(DatasetRules.IsValid(new QualityThresholds(100, DatasetRules.ThresholdImagesHighest + 1, 990)));

        Assert.False(DatasetRules.IsValid(new QualityThresholds(100, 30, DatasetRules.MinTargetAccuracyPermille - 1)));
        Assert.True(DatasetRules.IsValid(new QualityThresholds(100, 30, DatasetRules.MinTargetAccuracyPermille)));
        Assert.True(DatasetRules.IsValid(new QualityThresholds(100, 30, DatasetRules.MaxTargetAccuracyPermille)));
        Assert.False(DatasetRules.IsValid(new QualityThresholds(100, 30, DatasetRules.MaxTargetAccuracyPermille + 1)));
    }

    [Fact]
    public void Missing_thresholds_are_not_valid()
    {
        Assert.False(DatasetRules.IsValid((QualityThresholds)null!));
    }

    [Fact]
    public void A_project_without_stated_thresholds_has_the_defaults()
    {
        var project = TestData.Project(1);

        Assert.Equal(QualityThresholds.Default, project.Thresholds);
        Assert.Same(QualityThresholds.Default, project.Thresholds);
    }

    [Fact]
    public void A_project_can_carry_its_own_thresholds()
    {
        var thresholds = new QualityThresholds(250, 40, 995);

        var project = TestData.Project(1) with { Thresholds = thresholds };

        Assert.Equal(thresholds, project.Thresholds);
        Assert.Equal(600, project.Thresholds.MinTestImages);
        Assert.Equal(QualityThresholds.Default, TestData.Project(2).Thresholds);
    }

    [Fact]
    public void Thresholds_with_the_same_numbers_are_equal()
    {
        Assert.Equal(new QualityThresholds(100, 30, 990), QualityThresholds.Default);
        Assert.NotEqual(new QualityThresholds(100, 30, 991), QualityThresholds.Default);
        Assert.NotEqual(new QualityThresholds(101, 30, 990), QualityThresholds.Default);
        Assert.NotEqual(new QualityThresholds(100, 31, 990), QualityThresholds.Default);
    }
}
