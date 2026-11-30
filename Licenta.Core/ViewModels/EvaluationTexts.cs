using Licenta.Core.Evaluation;
using Licenta.Core.Ui;

namespace Licenta.Core.ViewModels;

/// <summary>
/// Turns what an evaluation found into the sentences shown to the user. The ML server sends
/// only codes and numbers (docs/evaluare-dataset.md); every word comes from the resources.
/// </summary>
internal static class EvaluationTexts
{
    /// <param name="typeName">The name of a defect type by its class index; null when the project has no such type.</param>
    /// <param name="testPercent">The share of new images the project sends to the test part.</param>
    public static (string Title, string? Advice) Describe(EvaluationFinding finding, ILocalizer localizer, Func<int, string?> typeName, int testPercent)
    {
        ArgumentNullException.ThrowIfNull(finding);
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(typeName);

        string F(string key, params object?[] args) => localizer.Format(key, args);
        long V(string name) => finding.Value(name) ?? 0;
        string Type(long? classIndex) =>
            classIndex is >= 1 and <= 255 && typeName((int)classIndex) is { Length: > 0 } name
                ? name
                : F(TextKeys.EvalUnknownType, classIndex ?? 0);
        string Percent(long permille) => (permille / 10d).ToString("0.#", localizer.Culture);
        long Count() => finding.Value("count") ?? finding.ImageCount;

        switch (finding.Code)
        {
            case "too_few_ok_images":
                return (F(TextKeys.EvalFindingTooFewOkImages, V("have"), V("need")), F(TextKeys.EvalAdviceTooFewOkImages, V("missing")));
            case "no_defect_types":
                return (localizer[TextKeys.EvalFindingNoDefectTypes], localizer[TextKeys.EvalAdviceNoDefectTypes]);
            case "too_few_defect_images":
                return (
                    F(TextKeys.EvalFindingTooFewDefectImages, Type(finding.ClassIndex), V("have"), V("need")),
                    F(TextKeys.EvalAdviceTooFewDefectImages, V("missing"), Type(finding.ClassIndex)));
            case "no_ok_in_test":
                return (localizer[TextKeys.EvalFindingNoOkInTest], F(TextKeys.EvalAdviceNoOkInTest, testPercent));
            case "no_defect_in_test":
                return (localizer[TextKeys.EvalFindingNoDefectInTest], F(TextKeys.EvalAdviceNoDefectInTest, testPercent));
            case "defect_type_not_in_test":
                return (F(TextKeys.EvalFindingDefectTypeNotInTest, Type(finding.ClassIndex)), localizer[TextKeys.EvalAdviceDefectTypeNotInTest]);
            case "test_set_too_small":
                // Only a share of the new images goes to the test part, so more must be added overall.
                var toAdd = (long)Math.Ceiling(V("missing") * 100d / Math.Clamp(testPercent, 1, 100));
                return (
                    F(TextKeys.EvalFindingTestSetTooSmall, V("have"), V("need")),
                    F(TextKeys.EvalAdviceTestSetTooSmall, Percent(V("supported_permille")), toAdd));
            case "unannotated_defect_images":
                return (F(TextKeys.EvalFindingUnannotatedDefectImages, Count()), localizer[TextKeys.EvalAdviceUnannotatedDefectImages]);
            case "defect_type_imbalance":
                return (
                    F(TextKeys.EvalFindingDefectTypeImbalance, Type(finding.Value("largest_class_index")), V("largest"), Type(finding.Value("smallest_class_index")), V("smallest")),
                    localizer[TextKeys.EvalAdviceDefectTypeImbalance]);

            case "unreadable_image":
                return (F(TextKeys.EvalFindingUnreadableImage, Count()), localizer[TextKeys.EvalAdviceUnreadableImage]);
            case "unreadable_mask":
                return (F(TextKeys.EvalFindingUnreadableMask, Count()), localizer[TextKeys.EvalAdviceUnreadableMask]);
            case "blurry_images":
                return (F(TextKeys.EvalFindingBlurryImages, Count()), localizer[TextKeys.EvalAdviceBlurryImages]);
            case "underexposed_images":
                return (F(TextKeys.EvalFindingUnderexposedImages, Count()), localizer[TextKeys.EvalAdviceUnderexposedImages]);
            case "overexposed_images":
                return (F(TextKeys.EvalFindingOverexposedImages, Count()), localizer[TextKeys.EvalAdviceOverexposedImages]);
            case "low_resolution":
                return (F(TextKeys.EvalFindingLowResolution, Count()), localizer[TextKeys.EvalAdviceLowResolution]);
            case "inconsistent_resolution":
                return (F(TextKeys.EvalFindingInconsistentResolution, Count(), V("distinct_sizes")), localizer[TextKeys.EvalAdviceInconsistentResolution]);
            case "near_duplicates":
                return (F(TextKeys.EvalFindingNearDuplicates, Count()), localizer[TextKeys.EvalAdviceNearDuplicates]);
            case "train_test_leak":
                return (F(TextKeys.EvalFindingTrainTestLeak, Count()), localizer[TextKeys.EvalAdviceTrainTestLeak]);
            case "empty_mask":
                return (F(TextKeys.EvalFindingEmptyMask, Count()), localizer[TextKeys.EvalAdviceEmptyMask]);
            case "tiny_mask":
                return (F(TextKeys.EvalFindingTinyMask, Count()), localizer[TextKeys.EvalAdviceTinyMask]);
            case "large_mask":
                return (F(TextKeys.EvalFindingLargeMask, Count()), localizer[TextKeys.EvalAdviceLargeMask]);
            case "unknown_mask_class":
                return (F(TextKeys.EvalFindingUnknownMaskClass, Count()), localizer[TextKeys.EvalAdviceUnknownMaskClass]);

            case "low_diversity":
                return (F(TextKeys.EvalFindingLowDiversity, Percent(V("share_permille"))), localizer[TextKeys.EvalAdviceLowDiversity]);
            case "unusual_images":
                return (F(TextKeys.EvalFindingUnusualImages, Count()), localizer[TextKeys.EvalAdviceUnusualImages]);
            case "test_differs_from_train":
                return (
                    F(TextKeys.EvalFindingTestDiffersFromTrain, (V("ratio_permille") / 1000d).ToString("0.#", localizer.Culture)),
                    localizer[TextKeys.EvalAdviceTestDiffersFromTrain]);

            case "estimate_below_target":
                return (F(TextKeys.EvalFindingEstimateBelowTarget, Percent(V("current_permille")), Percent(V("target_permille"))), EstimateAdvice(finding, localizer, testPercent));
            case "weak_separation":
                return (F(TextKeys.EvalFindingWeakSeparation, Percent(V("current_permille"))), localizer[TextKeys.EvalAdviceWeakSeparation]);

            case "ml_environment_incomplete":
                return (localizer[TextKeys.EvalFindingMlEnvironmentIncomplete], localizer[TextKeys.EvalAdviceMlEnvironmentIncomplete]);

            default:
                // A code from a newer server: shown, but this build has no words for it.
                return (F(TextKeys.EvalFindingUnknown, finding.Code), null);
        }
    }

    public static string Verdict(EvaluationVerdict verdict) => verdict switch
    {
        EvaluationVerdict.Red => TextKeys.EvalVerdictRed,
        EvaluationVerdict.Yellow => TextKeys.EvalVerdictYellow,
        _ => TextKeys.EvalVerdictGreen,
    };

    public static string Severity(FindingSeverity severity) => severity switch
    {
        FindingSeverity.Error => TextKeys.EvalSeverityError,
        FindingSeverity.Warning => TextKeys.EvalSeverityWarning,
        _ => TextKeys.EvalSeverityInfo,
    };

    public static string Group(EvaluationGroup group) => group switch
    {
        EvaluationGroup.Quantity => TextKeys.EvalGroupQuantity,
        EvaluationGroup.Quality => TextKeys.EvalGroupQuality,
        EvaluationGroup.Diversity => TextKeys.EvalGroupDiversity,
        _ => TextKeys.EvalGroupEstimate,
    };

    public static string SkipReason(GroupSkipReason reason) => reason switch
    {
        GroupSkipReason.TorchUnavailable => TextKeys.EvalSkipTorch,
        GroupSkipReason.BackboneUnavailable => TextKeys.EvalSkipBackbone,
        _ => TextKeys.EvalSkipNotEnoughData,
    };

    public static string Stage(EvaluationStage stage) => stage switch
    {
        EvaluationStage.Preparing => TextKeys.EvalStagePreparing,
        EvaluationStage.StartingServer => TextKeys.EvalStageStartingServer,
        EvaluationStage.ReadingImages => TextKeys.EvalStageReadingImages,
        EvaluationStage.Checking => TextKeys.EvalStageChecking,
        EvaluationStage.LoadingModel => TextKeys.EvalStageLoadingModel,
        EvaluationStage.ExtractingFeatures => TextKeys.EvalStageExtractingFeatures,
        EvaluationStage.CheckingDiversity => TextKeys.EvalStageCheckingDiversity,
        EvaluationStage.Estimating => TextKeys.EvalStageEstimating,
        _ => TextKeys.EvalStageSaving,
    };

    public static string Readiness(TrainingReadiness readiness) => readiness switch
    {
        TrainingReadiness.NotEvaluated => TextKeys.EvalReadinessNotEvaluated,
        TrainingReadiness.Outdated => TextKeys.EvalReadinessOutdated,
        TrainingReadiness.Blocked => TextKeys.EvalReadinessBlocked,
        TrainingReadiness.AllowedWithWarnings => TextKeys.EvalReadinessAllowedWithWarnings,
        _ => TextKeys.EvalReadinessReady,
    };

    private static string EstimateAdvice(EvaluationFinding finding, ILocalizer localizer, int testPercent)
    {
        if (finding.Value("trend") != 1)
        {
            return localizer[TextKeys.EvalAdviceEstimateFlat];
        }

        if (finding.Value("ok_train_needed") is not { } needed || finding.Value("ok_train_have") is not { } have)
        {
            return localizer[TextKeys.EvalAdviceEstimateImprovingUnknown];
        }

        if (needed <= have)
        {
            // The curve is measured with three quarters of the images (the rest are held out);
            // it says the images the project already has are about enough when all are used.
            return localizer[TextKeys.EvalAdviceEstimateImprovingClose];
        }

        // The estimate counts training images; part of what is added goes to the test part.
        var trainShare = Math.Clamp(100 - testPercent, 1, 100);
        var toAdd = (long)Math.Ceiling((needed - have) * 100d / trainShare);
        return localizer.Format(TextKeys.EvalAdviceEstimateImprovingKnown, toAdd);
    }
}
