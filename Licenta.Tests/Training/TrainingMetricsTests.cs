using Licenta.Core.Dataset;
using Licenta.Core.Training;

namespace Licenta.Tests.Training;

public sealed class TrainingMetricsTests
{
    [Fact]
    public void No_miss_out_of_16_has_an_upper_bound_of_20_59_percent()
    {
        var (low, high) = TrainingMetrics.ClopperPearson(0, 16);

        Assert.Equal(0, low);
        Assert.Equal(0.2059, high, 4);
    }

    [Fact]
    public void Seventy_five_of_76_right_has_the_interval_of_the_contract()
    {
        var (low, high) = TrainingMetrics.ClopperPearson(75, 76);

        Assert.Equal(0.9289, low, 4);
        Assert.Equal(0.9997, high, 4);
    }

    [Fact]
    public void One_false_reject_of_60_has_the_interval_of_the_contract()
    {
        var (low, high) = TrainingMetrics.ClopperPearson(1, 60);

        Assert.Equal(0.0004, low, 4);
        Assert.Equal(0.0894, high, 4);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(100)]
    [InlineData(5000)]
    public void All_right_has_an_upper_bound_of_1_and_the_closed_form_lower_bound(int n)
    {
        var (low, high) = TrainingMetrics.ClopperPearson(n, n);

        Assert.Equal(1, high);
        Assert.Equal(Math.Pow(0.025, 1.0 / n), low, 10);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(5000)]
    public void None_right_has_a_lower_bound_of_0_and_the_closed_form_upper_bound(int n)
    {
        var (low, high) = TrainingMetrics.ClopperPearson(0, n);

        Assert.Equal(0, low);
        Assert.Equal(1 - Math.Pow(0.025, 1.0 / n), high, 10);
    }

    [Fact]
    public void One_trial_gives_the_widest_intervals()
    {
        var none = TrainingMetrics.ClopperPearson(0, 1);
        var all = TrainingMetrics.ClopperPearson(1, 1);

        Assert.Equal(0, none.Low);
        Assert.Equal(0.975, none.High, 12);
        Assert.Equal(0.025, all.Low, 12);
        Assert.Equal(1, all.High);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(37, 100)]
    [InlineData(9990, 10000)]
    public void The_interval_contains_the_proportion_and_is_symmetric(int k, int n)
    {
        var (low, high) = TrainingMetrics.ClopperPearson(k, n);
        var (mirrorLow, mirrorHigh) = TrainingMetrics.ClopperPearson(n - k, n);

        Assert.InRange((double)k / n, low, high);
        Assert.Equal(1 - high, mirrorLow, 9);
        Assert.Equal(1 - low, mirrorHigh, 9);
    }

    [Fact]
    public void No_trials_give_no_proportion()
    {
        Assert.Null(TrainingMetrics.Proportion(0, 0));
        Assert.ThrowsAny<ArgumentException>(() => TrainingMetrics.Proportion(1, 0));
        Assert.ThrowsAny<ArgumentException>(() => TrainingMetrics.ClopperPearson(0, 0));
        Assert.ThrowsAny<ArgumentException>(() => TrainingMetrics.ClopperPearson(-1, 5));
        Assert.ThrowsAny<ArgumentException>(() => TrainingMetrics.ClopperPearson(6, 5));
    }

    [Fact]
    public void The_metrics_of_the_contract_example_are_recomputed_from_the_matrix()
    {
        var metrics = TrainingMetrics.FromConfusion(16, 0, 1, 59);

        Assert.Equal((76, 16, 60), (metrics.Images, metrics.Defect, metrics.Ok));
        Assert.Equal(75.0 / 76, metrics.Accuracy!.Value.Value, 12);
        Assert.Equal(0, metrics.MissRate!.Value.Value);
        Assert.Equal(1.0 / 60, metrics.FalseRejectRate!.Value.Value, 12);
        Assert.Equal(0.2059, metrics.MissRate.Value.High, 4);
    }

    [Fact]
    public void A_rate_without_a_denominator_is_null()
    {
        var onlyOk = TrainingMetrics.FromConfusion(0, 0, 2, 8);
        Assert.Null(onlyOk.MissRate);
        Assert.NotNull(onlyOk.FalseRejectRate);

        var nothing = TrainingMetrics.FromConfusion(0, 0, 0, 0);
        Assert.Null(nothing.Accuracy);
        Assert.Null(nothing.FalseRejectRate);

        Assert.ThrowsAny<ArgumentException>(() => TrainingMetrics.FromConfusion(-1, 0, 0, 0));
    }

    [Fact]
    public void The_target_is_supported_only_when_the_lower_bound_reaches_it()
    {
        Assert.True(TrainingMetrics.TargetSupported(0.99, 990));
        Assert.False(TrainingMetrics.TargetSupported(0.98999, 990));
        Assert.False(TrainingMetrics.TargetSupported(double.NaN, 990));

        // 75/76 right is 98.7%, but its lower bound (92.9%) supports only a lower target.
        var (low, _) = TrainingMetrics.ClopperPearson(75, 76);
        Assert.False(TrainingMetrics.TargetSupported(low, 990));
        Assert.True(TrainingMetrics.TargetSupported(low, 920));
    }

    [Theory]
    [InlineData(990, 368)]
    [InlineData(950, 72)]
    [InlineData(500, 6)]
    public void The_smallest_test_set_for_a_target_needs_every_image_right(int target, int expected)
    {
        var needed = TrainingMetrics.MinTestImagesForTarget(target);

        Assert.Equal(expected, needed);
        Assert.True(TrainingMetrics.TargetSupported(TrainingMetrics.ClopperPearson(needed, needed).Low, target));
        Assert.False(TrainingMetrics.TargetSupported(TrainingMetrics.ClopperPearson(needed - 1, needed - 1).Low, target));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    public void A_target_outside_1_to_999_has_no_smallest_test_set(int target) =>
        Assert.ThrowsAny<ArgumentException>(() => TrainingMetrics.MinTestImagesForTarget(target));

    [Fact]
    public void Agreement_allows_rounding_but_not_another_number()
    {
        var computed = new ProportionInterval(0.98684, 0.92887, 0.99967);

        Assert.True(TrainingMetrics.Agrees(new ProportionInterval(0.9868, 0.9289, 0.9997), computed));
        Assert.False(TrainingMetrics.Agrees(new ProportionInterval(0.9868, 0.9289, 0.9977), computed));
        Assert.False(TrainingMetrics.Agrees(new ProportionInterval(0.9848, 0.9289, 0.9997), computed));
    }

    [Fact]
    public void The_default_miss_rate_follows_the_target()
    {
        Assert.Equal(10, TrainingRules.DefaultMissRatePermille(QualityThresholds.Default with { TargetAccuracyPermille = 990 }));
        Assert.Equal(5, TrainingRules.DefaultMissRatePermille(QualityThresholds.Default with { TargetAccuracyPermille = 995 }));
        Assert.Equal(TrainingRules.MaxMissRatePermille, TrainingRules.DefaultMissRatePermille(QualityThresholds.Default with { TargetAccuracyPermille = 500 }));
        Assert.False(TrainingRules.IsValid(new TrainingSettings(-1, 10)));
        Assert.False(TrainingRules.IsValid(new TrainingSettings(1, 201)));
        Assert.True(TrainingRules.IsValid(new TrainingSettings(int.MaxValue, 0)));
    }

    [Fact]
    public void A_training_uses_the_automatic_threshold_rule_unless_a_miss_rate_is_chosen()
    {
        // The default: no miss rate, whatever the target of the project.
        Assert.Equal(new TrainingSettings(TrainingRules.DefaultSeed, null), TrainingRules.Default);
        Assert.True(TrainingRules.Default.IsAutomatic);
        Assert.True(TrainingRules.IsValid(TrainingRules.Default));

        Assert.True(new TrainingSettings(1, null).IsAutomatic);
        Assert.False(new TrainingSettings(1, 0).IsAutomatic);
        Assert.False(new TrainingSettings(1, 10).IsAutomatic);

        // The seed is checked in both modes; the rate only when there is one.
        Assert.True(TrainingRules.IsValid(new TrainingSettings(int.MaxValue, null)));
        Assert.False(TrainingRules.IsValid(new TrainingSettings(-1, null)));
        Assert.True(TrainingRules.IsValid(new TrainingSettings(1, TrainingRules.MaxMissRatePermille)));
        Assert.False(TrainingRules.IsValid(new TrainingSettings(1, -1)));
    }
}
