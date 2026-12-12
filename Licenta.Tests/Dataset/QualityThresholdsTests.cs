using System.Numerics;
using Licenta.Core.Dataset;
using Licenta.Core.Training;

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
        Assert.Equal(368, defaults.MinTestImages);
        Assert.True(DatasetRules.IsValid(defaults));
    }

    // Reference values worked out separately, in whole numbers: with n pictures all judged
    // right, the lower bound of the exact 95% interval is 0.025^(1/n), so the smallest n for a
    // target of t per mille is the first one with (t/1000)^n <= 1/40. The old rule of three
    // gave 300, 30, 60 … for the same targets, less than the Training page asks for.
    [Theory]
    [InlineData(990, 368)]
    [InlineData(999, 3688)]
    [InlineData(900, 36)]
    [InlineData(995, 736)]
    [InlineData(950, 72)]
    [InlineData(980, 183)]
    [InlineData(997, 1228)]
    [InlineData(930, 51)]
    [InlineData(920, 45)]
    [InlineData(993, 526)]
    [InlineData(960, 91)]
    [InlineData(969, 118)]
    [InlineData(971, 126)]
    public void The_test_set_size_follows_the_exact_interval(int permille, int expected)
    {
        Assert.Equal(expected, new QualityThresholds(100, 30, permille).MinTestImages);
    }

    [Theory]
    [InlineData(1000, 3688)]
    [InlineData(1001, 3688)]
    [InlineData(5000, 3688)]
    [InlineData(0, 1)]
    [InlineData(-990, 1)]
    [InlineData(int.MinValue, 1)]
    [InlineData(int.MaxValue, 3688)]
    public void A_target_that_is_not_valid_is_read_as_the_nearest_end_and_does_not_throw(int permille, int expected)
    {
        // Not a valid target, but reading the size must not throw.
        Assert.Equal(expected, new QualityThresholds(100, 30, permille).MinTestImages);
    }

    [Fact]
    public void The_test_set_size_never_decreases_as_the_target_rises()
    {
        var previous = 0;
        for (var permille = DatasetRules.MinTargetAccuracyPermille; permille <= DatasetRules.MaxTargetAccuracyPermille; permille++)
        {
            var size = new QualityThresholds(100, 30, permille).MinTestImages;

            Assert.True(size >= previous, $"{permille}: {size} < {previous}");
            previous = size;
        }
    }

    [Fact]
    public void For_every_target_the_evaluation_asks_for_what_the_training_page_asks_for()
    {
        for (var permille = DatasetRules.MinTargetAccuracyPermille; permille <= DatasetRules.MaxTargetAccuracyPermille; permille++)
        {
            var size = new QualityThresholds(100, 30, permille).MinTestImages;

            // The number the Training page shows in "at least N are needed".
            Assert.Equal(TrainingMetrics.MinTestImagesForTarget(permille), size);

            // The decision of the Training page: a perfect result on that many pictures supports
            // the target, and on one picture fewer it does not.
            Assert.True(TrainingMetrics.TargetSupported(TrainingMetrics.ClopperPearson(size, size).Low, permille), $"{permille}: {size} is not enough");
            Assert.False(TrainingMetrics.TargetSupported(TrainingMetrics.ClopperPearson(size - 1, size - 1).Low, permille), $"{permille}: {size - 1} is enough");

            // The same size without floating point: the first n with (t / 1000)^n <= 1 / 40.
            Assert.Equal(ExactMinTestImages(permille), size);
        }
    }

    private static int ExactMinTestImages(int permille)
    {
        var n = 1;
        BigInteger left = 40 * (BigInteger)permille, right = 1000;
        while (left > right)
        {
            left *= permille;
            right *= 1000;
            n++;
        }

        return n;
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
        Assert.Equal(736, project.Thresholds.MinTestImages);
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
