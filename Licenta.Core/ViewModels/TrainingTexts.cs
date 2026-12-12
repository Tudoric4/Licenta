using System.Globalization;
using Licenta.Core.Training;
using Licenta.Core.Ui;

namespace Licenta.Core.ViewModels;

/// <summary>The keys and number formats of the Training page. Every word comes from the resources.</summary>
internal static class TrainingTexts
{
    public static string Stage(TrainingStage stage) => stage switch
    {
        TrainingStage.Preparing => TextKeys.TrainingStagePreparing,
        TrainingStage.StartingServer => TextKeys.TrainingStageStartingServer,
        TrainingStage.ReadingImages => TextKeys.TrainingStageReadingImages,
        TrainingStage.LoadingModels => TextKeys.TrainingStageLoadingModels,
        TrainingStage.PatchcoreFolds => TextKeys.TrainingStagePatchcoreFolds,
        TrainingStage.SegformerFolds => TextKeys.TrainingStageSegformerFolds,
        TrainingStage.UnetppFolds => TextKeys.TrainingStageUnetppFolds,
        TrainingStage.MetaModel => TextKeys.TrainingStageMetaModel,
        TrainingStage.PatchcoreFinal => TextKeys.TrainingStagePatchcoreFinal,
        TrainingStage.SegformerFinal => TextKeys.TrainingStageSegformerFinal,
        TrainingStage.UnetppFinal => TextKeys.TrainingStageUnetppFinal,
        TrainingStage.Testing => TextKeys.TrainingStageTesting,
        TrainingStage.SavingFiles => TextKeys.TrainingStageSavingFiles,
        _ => TextKeys.TrainingStageSaving,
    };

    public static string ModelState(ModelState state) => state switch
    {
        Training.ModelState.Champion => TextKeys.TrainingModelStateChampion,
        Training.ModelState.Challenger => TextKeys.TrainingModelStateChallenger,
        _ => TextKeys.TrainingModelStateArchived,
    };

    /// <param name="own">The run this window is running right now.</param>
    /// <param name="live">A running run whose application is alive (it renews the lease of the run).</param>
    public static string RunState(TrainingRunState state, bool own, bool live) => state switch
    {
        // Running in the database but not here: in another window while that one is alive,
        // interrupted once it went away.
        TrainingRunState.Running => own ? TextKeys.TrainingRunStateRunning
            : live ? TextKeys.TrainingRunStateRunningElsewhere
            : TextKeys.TrainingRunStateInterrupted,
        TrainingRunState.Succeeded => TextKeys.TrainingRunStateSucceeded,
        TrainingRunState.Failed => TextKeys.TrainingRunStateFailed,
        TrainingRunState.Cancelled => TextKeys.TrainingRunStateCancelled,
        _ => TextKeys.TrainingRunStateAbandoned,
    };

    /// <summary>The message for a run that ended without a model; null for the statuses each page explains in its own way.</summary>
    public static string? Failure(TrainingStatus status) => status switch
    {
        TrainingStatus.GateClosed => TextKeys.TrainingErrorGateClosed,
        TrainingStatus.AlreadyRunning => TextKeys.TrainingErrorAlreadyRunning,
        TrainingStatus.InspectionRunning => TextKeys.TrainingErrorInspectionRunning,
        TrainingStatus.Superseded => TextKeys.TrainingErrorSuperseded,
        TrainingStatus.DatasetChanged => TextKeys.TrainingErrorDatasetChanged,
        TrainingStatus.NotEnoughData => TextKeys.TrainingErrorNotEnoughData,
        TrainingStatus.DatasetUnreadable => TextKeys.TrainingErrorDatasetUnreadable,
        TrainingStatus.TorchUnavailable => TextKeys.TrainingErrorTorchUnavailable,
        TrainingStatus.WeightsUnavailable => TextKeys.TrainingErrorWeightsUnavailable,
        TrainingStatus.OutOfMemory => TextKeys.TrainingErrorOutOfMemory,
        TrainingStatus.OutputUnavailable => TextKeys.TrainingErrorOutputUnavailable,
        TrainingStatus.ResultRejected => TextKeys.TrainingErrorResultRejected,
        TrainingStatus.Failed => TextKeys.TrainingErrorFailed,
        _ => null,
    };

    /// <summary>
    /// The warning shown when the threshold of a model rejected many good parts in validation.
    /// Its advice depends on the rule the model was trained with: with the automatic rule
    /// (<paramref name="maxMissRatePermille"/> null) there is no miss rate to raise; at the
    /// highest allowed rate there is no higher one to train with.
    /// </summary>
    public static string FalseRejectWarning(int? maxMissRatePermille) => maxMissRatePermille switch
    {
        null => TextKeys.TrainingFalseRejectWarningAutomatic,
        >= TrainingRules.MaxMissRatePermille => TextKeys.TrainingFalseRejectWarningAtMaximum,
        _ => TextKeys.TrainingFalseRejectWarning,
    };

    /// <summary>The message for the stable error code a failed run was recorded with.</summary>
    public static string ErrorCode(string? code) => Failure(TrainingErrorCodes.ToStatus(code)) ?? TextKeys.TrainingErrorFailed;

    /// <summary>A proportion as a percentage with up to two decimals, rounded to the nearest.</summary>
    public static string Percent(double fraction, CultureInfo culture) => (fraction * 100).ToString("0.##", culture);

    /// <summary>
    /// A lower bound as a percentage, rounded down: a bound shown as reaching a value must reach
    /// it (98.996% is never shown as 99%).
    /// </summary>
    public static string PercentDown(double fraction, CultureInfo culture) =>
        (Math.Floor(Math.Round(fraction * 10_000, 6)) / 100).ToString("0.##", culture);

    /// <summary>An upper bound as a percentage, rounded up.</summary>
    public static string PercentUp(double fraction, CultureInfo culture) =>
        (Math.Ceiling(Math.Round(fraction * 10_000, 6)) / 100).ToString("0.##", culture);

    /// <summary>
    /// A score between 0 and 1 (AUROC, threshold, IoU) with four decimals: the precision the
    /// report and the database keep, so 0.9996 is never shown as a perfect 1.000.
    /// </summary>
    public static string Score(double value, CultureInfo culture) => value.ToString("0.0000", culture);

    /// <summary>A duration as hours, minutes and seconds.</summary>
    public static string Duration(TimeSpan duration, CultureInfo culture)
    {
        var whole = TimeSpan.FromSeconds(Math.Floor(Math.Max(0, duration.TotalSeconds)));
        return ((int)whole.TotalHours).ToString(culture) + whole.ToString(@"\:mm\:ss", culture);
    }

    /// <summary>A target in thousandths as a percentage (990 is 99, 995 is 99.5).</summary>
    public static string Target(int permille, CultureInfo culture) => (permille / 10d).ToString("0.#", culture);
}
