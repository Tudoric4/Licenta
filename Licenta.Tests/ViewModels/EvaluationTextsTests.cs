using System.Globalization;
using System.Text.RegularExpressions;
using Licenta.Core.Evaluation;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Evaluation;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.ViewModels;

public sealed partial class EvaluationTextsTests
{
    private readonly FakeLocalizer _localizer = new();

    private static readonly Dictionary<int, string> Types = new() { [1] = "Scratch", [2] = "Dent", [3] = string.Empty };

    private static string? TypeName(int classIndex) => Types.GetValueOrDefault(classIndex);

    private (string Title, string? Advice) Describe(EvaluationFinding finding, int testPercent = 20, Func<int, string?>? typeName = null) =>
        EvaluationTexts.Describe(finding, _localizer, typeName ?? TypeName, testPercent);

    private static EvaluationFinding F(string code, int? classIndex = null, int imageCount = 0, params (string Name, long Value)[] values) =>
        TestReports.Finding(code, classIndex: classIndex, values: values.Select(v => TestReports.V(v.Name, v.Value)), imageCount: imageCount);

    private static string Title(string code, params object[] args) => string.Join("|", [$"Eval_F_{code}", .. args]);

    private static string Advice(string code, params object[] args) => string.Join("|", [$"Eval_A_{code}", .. args]);

    // ----- every code, with its own key and arguments -----

    [Fact]
    public void Too_few_ok_images_says_how_many_it_has_and_needs_and_how_many_are_missing()
    {
        var (title, advice) = Describe(F("too_few_ok_images", null, 0, ("have", 40), ("need", 100), ("missing", 60)));

        Assert.Equal(Title("too_few_ok_images", 40, 100), title);
        Assert.Equal(Advice("too_few_ok_images", 60), advice);
    }

    [Fact]
    public void No_defect_types_has_a_plain_title_and_advice()
    {
        var (title, advice) = Describe(F("no_defect_types"));

        Assert.Equal("Eval_F_no_defect_types", title);
        Assert.Equal("Eval_A_no_defect_types", advice);
    }

    [Fact]
    public void Too_few_defect_images_names_the_type_by_its_class_index()
    {
        var (title, advice) = Describe(F("too_few_defect_images", 2, 0, ("have", 3), ("need", 30), ("missing", 27)));

        Assert.Equal(Title("too_few_defect_images", "Dent", 3, 30), title);
        Assert.Equal(Advice("too_few_defect_images", 27, "Dent"), advice);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(35)]
    public void Without_images_in_test_the_advice_carries_the_share_of_new_images_that_goes_there(int testPercent)
    {
        var (okTitle, okAdvice) = Describe(F("no_ok_in_test"), testPercent);
        var (defectTitle, defectAdvice) = Describe(F("no_defect_in_test"), testPercent);

        Assert.Equal("Eval_F_no_ok_in_test", okTitle);
        Assert.Equal(Advice("no_ok_in_test", testPercent), okAdvice);
        Assert.Equal("Eval_F_no_defect_in_test", defectTitle);
        Assert.Equal(Advice("no_defect_in_test", testPercent), defectAdvice);
    }

    [Fact]
    public void A_type_missing_from_test_names_the_type()
    {
        var (title, advice) = Describe(F("defect_type_not_in_test", 1));

        Assert.Equal(Title("defect_type_not_in_test", "Scratch"), title);
        Assert.Equal("Eval_A_defect_type_not_in_test", advice);
    }

    [Theory]
    // supported accuracy in percent (one decimal at most), and how many images must be added overall so that
    // the share that goes to test (testPercent) covers what is missing: ceil(missing * 100 / testPercent)
    [InlineData(150, 300, 150, 980, 20, "98", 750)]
    [InlineData(250, 300, 50, 988, 20, "98.8", 250)]
    [InlineData(250, 300, 50, 988, 25, "98.8", 200)]
    [InlineData(100, 300, 200, 970, 30, "97", 667)]
    [InlineData(10, 300, 290, 700, 7, "70", 4143)]
    [InlineData(299, 300, 1, 990, 50, "99", 2)]
    [InlineData(1, 300, 299, 0, 20, "0", 1495)]
    // The rows above are reports saved with the old rule of three (300 pictures for 99%): they are
    // shown as stored. The rows below are what the evaluation sends now (368 for 99%, exact interval).
    [InlineData(300, 368, 68, 987, 20, "98.7", 340)]
    [InlineData(367, 368, 1, 989, 20, "98.9", 5)]
    [InlineData(5, 368, 363, 478, 20, "47.8", 1815)]
    [InlineData(1, 368, 367, 25, 20, "2.5", 1835)]
    public void The_test_set_advice_gives_the_supported_accuracy_and_the_images_to_add(int have, int need, int missing, int supported, int testPercent, string percent, int toAdd)
    {
        var (title, advice) = Describe(F("test_set_too_small", null, 0, ("have", have), ("need", need), ("missing", missing), ("supported_permille", supported)), testPercent);

        Assert.Equal(Title("test_set_too_small", have, need), title);
        Assert.Equal(Advice("test_set_too_small", percent, toAdd), advice);
    }

    [Theory]
    [InlineData(0, 100, "of a hundred percent clamped from below")]
    [InlineData(-5, 100, "negative clamped")]
    [InlineData(100, 1, "all new images go to test")]
    [InlineData(150, 1, "more than all clamped")]
    public void The_share_of_images_that_goes_to_test_is_kept_between_one_and_a_hundred_percent(int testPercent, int expected, string why)
    {
        var (_, advice) = Describe(F("test_set_too_small", null, 0, ("have", 1), ("need", 2), ("missing", 1), ("supported_permille", 500)), testPercent);

        Assert.True(advice == Advice("test_set_too_small", "50", expected), why + ": " + advice);
    }

    [Fact]
    public void Unannotated_images_are_counted_from_the_count_value_or_else_from_the_image_count()
    {
        var withValue = Describe(F("unannotated_defect_images", null, 99, ("count", 5)));
        var withoutValue = Describe(F("unannotated_defect_images", null, 9));

        Assert.Equal(Title("unannotated_defect_images", 5), withValue.Title);
        Assert.Equal("Eval_A_unannotated_defect_images", withValue.Advice);
        Assert.Equal(Title("unannotated_defect_images", 9), withoutValue.Title);
    }

    [Fact]
    public void Imbalance_names_both_types_and_their_counts()
    {
        var (title, advice) = Describe(F("defect_type_imbalance", null, 0, ("largest", 100), ("smallest", 10), ("largest_class_index", 1), ("smallest_class_index", 2)));

        Assert.Equal(Title("defect_type_imbalance", "Scratch", 100, "Dent", 10), title);
        Assert.Equal("Eval_A_defect_type_imbalance", advice);
    }

    [Theory]
    [InlineData("unreadable_image")]
    [InlineData("unreadable_mask")]
    [InlineData("blurry_images")]
    [InlineData("underexposed_images")]
    [InlineData("overexposed_images")]
    [InlineData("low_resolution")]
    [InlineData("near_duplicates")]
    [InlineData("train_test_leak")]
    [InlineData("empty_mask")]
    [InlineData("tiny_mask")]
    [InlineData("large_mask")]
    [InlineData("unknown_mask_class")]
    [InlineData("unusual_images")]
    public void The_quality_codes_state_how_many_images_they_concern(string code)
    {
        var (title, advice) = Describe(F(code, null, 7, ("count", 12)));

        Assert.Equal(Title(code, 12), title);
        Assert.Equal(Advice(code), advice);
    }

    [Fact]
    public void Inconsistent_resolution_states_the_count_and_the_number_of_sizes()
    {
        var (title, advice) = Describe(F("inconsistent_resolution", null, 0, ("count", 8), ("distinct_sizes", 3)));

        Assert.Equal(Title("inconsistent_resolution", 8, 3), title);
        Assert.Equal("Eval_A_inconsistent_resolution", advice);
    }

    [Theory]
    [InlineData(350, "35")]
    [InlineData(355, "35.5")]
    [InlineData(1000, "100")]
    [InlineData(5, "0.5")]
    public void Low_diversity_shows_the_share_in_percent(int permille, string percent)
    {
        var (title, advice) = Describe(F("low_diversity", null, 0, ("count", 40), ("share_permille", permille)));

        Assert.Equal(Title("low_diversity", percent), title);
        Assert.Equal("Eval_A_low_diversity", advice);
    }

    [Theory]
    [InlineData(2500, "2.5")]
    [InlineData(2000, "2")]
    [InlineData(3333, "3.3")]
    public void A_test_set_unlike_the_training_set_shows_the_ratio(int permille, string ratio)
    {
        var (title, advice) = Describe(F("test_differs_from_train", null, 0, ("ratio_permille", permille)));

        Assert.Equal(Title("test_differs_from_train", ratio), title);
        Assert.Equal("Eval_A_test_differs_from_train", advice);
    }

    [Fact]
    public void Weak_separation_shows_the_separation_reached_in_percent()
    {
        var (title, advice) = Describe(F("weak_separation", null, 0, ("current_permille", 655)));

        Assert.Equal(Title("weak_separation", "65.5"), title);
        Assert.Equal("Eval_A_weak_separation", advice);
    }

    [Fact]
    public void An_incomplete_ml_environment_has_a_plain_title_and_advice()
    {
        var (title, advice) = Describe(F("ml_environment_incomplete"));

        Assert.Equal("Eval_F_ml_environment_incomplete", title);
        Assert.Equal("Eval_A_ml_environment_incomplete", advice);
    }

    [Fact]
    public void Numbers_follow_the_culture_of_the_user()
    {
        _localizer.Culture = CultureInfo.GetCultureInfo("ro-RO");

        var (title, _) = Describe(F("low_diversity", null, 0, ("share_permille", 355)));

        Assert.Equal(Title("low_diversity", "35,5"), title);
    }

    // ----- estimate_below_target -----

    private static EvaluationFinding Estimate(long? trend, long? have = 100, long? needed = 140, long current = 910, long target = 990)
    {
        var values = new List<(string, long)> { ("current_permille", current), ("target_permille", target) };
        if (trend is { } t)
        {
            values.Add(("trend", t));
        }

        if (have is { } h)
        {
            values.Add(("ok_train_have", h));
        }

        if (needed is { } n)
        {
            values.Add(("ok_train_needed", n));
        }

        return F("estimate_below_target", null, 0, [.. values]);
    }

    [Fact]
    public void The_estimate_title_gives_the_separation_reached_and_the_target()
    {
        Assert.Equal(Title("estimate_below_target", "91", "99"), Describe(Estimate(1)).Title);
        Assert.Equal(Title("estimate_below_target", "91.5", "99.5"), Describe(Estimate(1, current: 915, target: 995)).Title);
    }

    [Fact]
    public void A_flat_curve_says_more_images_of_the_same_kind_will_not_help()
    {
        Assert.Equal("Eval_A_estimate_flat", Describe(Estimate(0)).Advice);

        // The same when the trend is missing altogether, and whatever the other numbers say.
        Assert.Equal("Eval_A_estimate_flat", Describe(Estimate(null)).Advice);
        Assert.Equal("Eval_A_estimate_flat", Describe(Estimate(0, 100, 5000)).Advice);
        Assert.Equal("Eval_A_estimate_flat", Describe(Estimate(2)).Advice);
    }

    [Theory]
    [InlineData(100, 140, 20, 50)]
    [InlineData(100, 141, 20, 52)]
    [InlineData(50, 51, 20, 2)]
    [InlineData(100, 140, 50, 80)]
    [InlineData(100, 140, 0, 40)]
    [InlineData(100, 140, 100, 4000)]
    [InlineData(100, 140, 150, 4000)]
    [InlineData(100, 140, -10, 40)]
    public void An_improving_curve_gives_the_images_to_add_counting_only_the_share_that_stays_in_training(long have, long needed, int testPercent, long toAdd)
    {
        var (_, advice) = Describe(Estimate(1, have, needed), testPercent);

        Assert.Equal(Advice("estimate_improving_known", toAdd), advice);
    }

    [Theory]
    [InlineData(100L, null)]
    [InlineData(null, 140L)]
    [InlineData(null, null)]
    public void An_improving_curve_without_a_usable_target_size_gives_the_general_advice(long? have, long? needed)
    {
        var (_, advice) = Describe(Estimate(1, have, needed));

        Assert.Equal("Eval_A_estimate_improving_unknown", advice);
    }

    [Theory]
    [InlineData(100L, 100L)]
    [InlineData(100L, 99L)]
    [InlineData(100L, 1L)]
    public void An_improving_curve_that_needs_no_more_than_the_project_has_says_it_is_close(long have, long needed)
    {
        // The curve is measured with three quarters of the images, so "needed" may be below "have".
        var (_, advice) = Describe(Estimate(1, have, needed));

        Assert.Equal("Eval_A_estimate_improving_close", advice);
    }

    // ----- types, unknown codes -----

    [Fact]
    public void A_type_that_the_project_does_not_have_is_shown_by_its_number()
    {
        var unknown = Describe(F("too_few_defect_images", 9, 0, ("have", 1), ("need", 30), ("missing", 29)));
        var noIndex = Describe(F("too_few_defect_images", null, 0, ("have", 1), ("need", 30), ("missing", 29)));
        var emptyName = Describe(F("too_few_defect_images", 3, 0, ("have", 1), ("need", 30), ("missing", 29)));

        Assert.Equal(Title("too_few_defect_images", "Eval_UnknownType|9", 1, 30), unknown.Title);
        Assert.Equal(Advice("too_few_defect_images", 29, "Eval_UnknownType|9"), unknown.Advice);
        Assert.Equal(Title("too_few_defect_images", "Eval_UnknownType|0", 1, 30), noIndex.Title);
        Assert.Equal(Title("too_few_defect_images", "Eval_UnknownType|3", 1, 30), emptyName.Title);
    }

    [Fact]
    public void An_imbalance_without_class_indexes_does_not_throw()
    {
        var (title, _) = Describe(F("defect_type_imbalance"));

        Assert.Equal(Title("defect_type_imbalance", "Eval_UnknownType|0", 0, "Eval_UnknownType|0", 0), title);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(256)]
    [InlineData(-4)]
    public void A_value_that_is_no_class_index_is_not_looked_up(long classIndex)
    {
        var looked = new List<int>();
        var (title, _) = Describe(
            F("defect_type_imbalance", null, 0, ("largest", 5), ("smallest", 1), ("largest_class_index", classIndex), ("smallest_class_index", 1)),
            20,
            index =>
            {
                looked.Add(index);
                return "X";
            });

        Assert.Equal([1], looked);
        Assert.Contains($"Eval_UnknownType|{classIndex}", title, StringComparison.Ordinal);
    }

    [Fact]
    public void A_code_this_build_does_not_know_gets_the_generic_text_and_no_advice()
    {
        var (title, advice) = Describe(F("something_from_a_newer_server", 1, 3, ("count", 3)));

        Assert.Equal($"{TextKeys.EvalFindingUnknown}|something_from_a_newer_server", title);
        Assert.Null(advice);
    }

    [Fact]
    public void Missing_arguments_are_refused()
    {
        var finding = F("blurry_images");
        Assert.Throws<ArgumentNullException>(() => EvaluationTexts.Describe(null!, _localizer, TypeName, 20));
        Assert.Throws<ArgumentNullException>(() => EvaluationTexts.Describe(finding, null!, TypeName, 20));
        Assert.Throws<ArgumentNullException>(() => EvaluationTexts.Describe(finding, _localizer, null!, 20));
    }

    // ----- the codes of the contract -----

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Licenta.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root (folder with Licenta.slnx) not found.");
    }

    private static List<string> CodesOfTheContract()
    {
        var text = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "evaluare-dataset.md"));
        var codes = TableCode().Matches(text).Select(m => m.Groups[1].Value)
            .Concat(MentionedCode().Matches(text).Select(m => m.Groups[1].Value))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        // The tables list 28 codes; the environment one is named in the text about skipped groups.
        Assert.True(codes.Count >= 28, $"Only {codes.Count} codes were found in docs/evaluare-dataset.md: the way they are read needs a look.");
        Assert.Contains("ml_environment_incomplete", codes);
        Assert.Contains("too_few_ok_images", codes);
        Assert.Contains("weak_separation", codes);
        return codes;
    }

    public static TheoryData<string> Codes()
    {
        var data = new TheoryData<string>();
        foreach (var code in CodesOfTheContract())
        {
            data.Add(code);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Codes))]
    public void Every_code_of_the_contract_has_its_own_text_and_advice(string code)
    {
        var (title, advice) = Describe(F(code, 1, 4, ("count", 4), ("have", 1), ("need", 2), ("missing", 1)));

        Assert.StartsWith($"Eval_F_{code}", title, StringComparison.Ordinal);
        Assert.False(title.StartsWith(TextKeys.EvalFindingUnknown + "|", StringComparison.Ordinal), $"{code} falls to the generic text.");
        Assert.NotNull(advice);
        Assert.StartsWith("Eval_A_", advice, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_code_the_texts_know_is_a_code_of_the_contract()
    {
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "Licenta.Core", "ViewModels", "EvaluationTexts.cs"));
        var known = CaseOfCode().Matches(source).Select(m => m.Groups[1].Value).ToList();
        var contract = CodesOfTheContract();

        Assert.NotEmpty(known);
        Assert.All(known, code => Assert.Contains(code, contract));
        Assert.Equal(contract.Order(StringComparer.Ordinal), known.Order(StringComparer.Ordinal));
    }

    [GeneratedRegex(@"^\|\s*`([a-z][a-z0-9_]*)`\s*\|", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex TableCode();

    [GeneratedRegex(@"constatarea\s+`([a-z][a-z0-9_]*)`", RegexOptions.CultureInvariant)]
    private static partial Regex MentionedCode();

    [GeneratedRegex(@"case ""([a-z][a-z0-9_]*)"":", RegexOptions.CultureInvariant)]
    private static partial Regex CaseOfCode();

    // ----- names of the enum values -----

    [Fact]
    public void Each_verdict_severity_group_reason_stage_and_readiness_has_its_own_key()
    {
        Assert.Equal(
            [TextKeys.EvalVerdictRed, TextKeys.EvalVerdictYellow, TextKeys.EvalVerdictGreen],
            Enum.GetValues<EvaluationVerdict>().Select(EvaluationTexts.Verdict));
        Assert.Equal(
            [TextKeys.EvalSeverityError, TextKeys.EvalSeverityWarning, TextKeys.EvalSeverityInfo],
            Enum.GetValues<FindingSeverity>().Select(EvaluationTexts.Severity));
        Assert.Equal(
            [TextKeys.EvalGroupQuantity, TextKeys.EvalGroupQuality, TextKeys.EvalGroupDiversity, TextKeys.EvalGroupEstimate],
            new[] { EvaluationGroup.Quantity, EvaluationGroup.Quality, EvaluationGroup.Diversity, EvaluationGroup.Estimate }.Select(EvaluationTexts.Group));
        Assert.Equal(
            [TextKeys.EvalSkipTorch, TextKeys.EvalSkipBackbone, TextKeys.EvalSkipNotEnoughData],
            new[] { GroupSkipReason.TorchUnavailable, GroupSkipReason.BackboneUnavailable, GroupSkipReason.NotEnoughData }.Select(EvaluationTexts.SkipReason));
        Assert.Equal(
            [
                TextKeys.EvalStagePreparing, TextKeys.EvalStageStartingServer, TextKeys.EvalStageReadingImages, TextKeys.EvalStageChecking,
                TextKeys.EvalStageLoadingModel, TextKeys.EvalStageExtractingFeatures, TextKeys.EvalStageCheckingDiversity,
                TextKeys.EvalStageEstimating, TextKeys.EvalStageSaving,
            ],
            Enum.GetValues<EvaluationStage>().Select(EvaluationTexts.Stage));
        Assert.Equal(
            [
                TextKeys.EvalReadinessNotEvaluated, TextKeys.EvalReadinessOutdated, TextKeys.EvalReadinessBlocked,
                TextKeys.EvalReadinessAllowedWithWarnings, TextKeys.EvalReadinessReady,
            ],
            Enum.GetValues<TrainingReadiness>().Select(EvaluationTexts.Readiness));
    }
}
