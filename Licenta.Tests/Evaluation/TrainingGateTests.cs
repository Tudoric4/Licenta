using Licenta.Core.Dataset;
using Licenta.Core.Evaluation;

namespace Licenta.Tests.Evaluation;

public sealed class TrainingGateTests
{
    internal static EvaluationHistoryItem Item(long id, EvaluationVerdict verdict, bool current, int score = 50) =>
        new(id, new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc), "Admin.User", score, verdict, 0, 0, 100, 80, 20, 20, 1500, current);

    [Fact]
    public void Without_any_evaluation_the_project_is_not_evaluated()
    {
        Assert.Equal(TrainingReadiness.NotEvaluated, TrainingGate.From([]));
    }

    [Theory]
    [InlineData(EvaluationVerdict.Red)]
    [InlineData(EvaluationVerdict.Yellow)]
    [InlineData(EvaluationVerdict.Green)]
    public void A_newest_evaluation_that_is_no_longer_current_is_outdated_whatever_its_verdict(EvaluationVerdict verdict)
    {
        Assert.Equal(TrainingReadiness.Outdated, TrainingGate.From([Item(9, verdict, current: false)]));
    }

    [Theory]
    [InlineData(EvaluationVerdict.Red, TrainingReadiness.Blocked)]
    [InlineData(EvaluationVerdict.Yellow, TrainingReadiness.AllowedWithWarnings)]
    [InlineData(EvaluationVerdict.Green, TrainingReadiness.Ready)]
    public void A_current_newest_evaluation_follows_its_verdict(EvaluationVerdict verdict, TrainingReadiness expected)
    {
        Assert.Equal(expected, TrainingGate.From([Item(9, verdict, current: true)]));
    }

    [Fact]
    public void Only_the_newest_evaluation_counts()
    {
        // Newest first: the green one is current, the older red and outdated ones do not matter.
        Assert.Equal(
            TrainingReadiness.Ready,
            TrainingGate.From([Item(9, EvaluationVerdict.Green, current: true), Item(8, EvaluationVerdict.Red, current: true), Item(7, EvaluationVerdict.Yellow, current: false)]));

        // An old current-looking green one does not rescue an outdated newest one.
        Assert.Equal(
            TrainingReadiness.Outdated,
            TrainingGate.From([Item(9, EvaluationVerdict.Red, current: false), Item(8, EvaluationVerdict.Green, current: true)]));

        // And an old red one does not block a current green newest one.
        Assert.Equal(
            TrainingReadiness.Blocked,
            TrainingGate.From([Item(9, EvaluationVerdict.Red, current: true), Item(8, EvaluationVerdict.Green, current: true)]));
    }

    [Fact]
    public void A_missing_list_is_refused()
    {
        Assert.Throws<ArgumentNullException>(() => TrainingGate.From(null!));
    }

    [Theory]
    [InlineData(TrainingReadiness.NotEvaluated, false)]
    [InlineData(TrainingReadiness.Outdated, false)]
    [InlineData(TrainingReadiness.Blocked, false)]
    [InlineData(TrainingReadiness.AllowedWithWarnings, true)]
    [InlineData(TrainingReadiness.Ready, true)]
    public void Only_a_current_yellow_or_green_evaluation_allows_training(TrainingReadiness readiness, bool allowed)
    {
        Assert.Equal(allowed, TrainingGate.AllowsTraining(readiness));
    }

    [Fact]
    public void Every_state_is_covered_by_the_two_tables_above()
    {
        Assert.Equal(5, Enum.GetValues<TrainingReadiness>().Length);
    }

    [Fact]
    public void The_history_result_reports_the_readiness_of_its_evaluations()
    {
        Assert.Equal(TrainingReadiness.NotEvaluated, new EvaluationHistoryResult(DatasetStatus.Done, []).Readiness);
        Assert.Equal(
            TrainingReadiness.AllowedWithWarnings,
            new EvaluationHistoryResult(DatasetStatus.Done, [Item(1, EvaluationVerdict.Yellow, current: true)]).Readiness);
    }
}
