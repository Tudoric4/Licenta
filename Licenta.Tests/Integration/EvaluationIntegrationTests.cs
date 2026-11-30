using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Licenta.Tests.Integration;

/// <summary>
/// Migration 004 (docs/evaluare-dataset.md, "Baza de date"): thresholds, the dataset stamp and
/// the stored evaluations, through <see cref="IEvaluationRepository"/> and directly as the
/// low-privilege login.
/// </summary>
[Collection(SqlServerTests.Name)]
public sealed class EvaluationIntegrationTests(SharedDatabaseFixture fixture)
{
    private EvaluationTestKit Kit { get; } = new(fixture.Database);

    private IEvaluationRepository Repo => Kit.Repository;

    private IDatasetRepository Dataset => Kit.Dataset.Repository;

    /// <summary>The result columns of usp_Projects_List: those of 003, then the three thresholds.</summary>
    private static readonly string[] ProjectListColumns =
    [
        "ProjectId", "Name", "Description", "IsArchived", "StorageKey", "TestPercent", "RoiX", "RoiY", "RoiWidth", "RoiHeight", "CreatedAt",
        "ImageCount", "OkCount", "DefectCount", "TestCount", "AnnotatedCount", "MinOkImages", "MinImagesPerDefectType", "TargetAccuracyPermille",
    ];

    private static CancellationToken None => CancellationToken.None;

    // ----- Thresholds -----

    [SqlFact]
    public async Task New_projects_get_the_default_thresholds_and_the_list_returns_them_after_the_existing_columns()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = await Kit.Dataset.CreateProjectAsync(token);

        Assert.Equal(QualityThresholds.Default, (await Kit.Dataset.ProjectAsync(token, id)).Thresholds);

        // The column order of the contract: the three thresholds come after AnnotatedCount.
        var sets = await fixture.Database.CallAsAppAllAsync("app.usp_Projects_List", DatasetTestKit.Token(token), DatasetTestKit.Bit("@IncludeArchived", true));
        var row = Assert.Single(sets[1], r => (int)r["ProjectId"]! == id);
        Assert.Equal(ProjectListColumns, row.Keys.ToArray());
        Assert.Equal(100, row["MinOkImages"]);
        Assert.Equal(30, row["MinImagesPerDefectType"]);
        Assert.Equal((short)990, row["TargetAccuracyPermille"]);
    }

    [SqlFact]
    public async Task Thresholds_are_set_validated_and_unchanged_values_write_nothing()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = await Kit.Dataset.CreateProjectAsync(token);

        var set = new QualityThresholds(250, 40, 995);
        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectThresholdsAsync(token, id, set, None));
        Assert.Equal(set, (await Kit.Dataset.ProjectAsync(token, id)).Thresholds);

        // The same values: done, nothing written.
        var updatedAt = await Kit.Dataset.ProjectUpdatedAtAsync(id);
        await Task.Delay(20);
        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectThresholdsAsync(token, id, set, None));
        Assert.Equal(updatedAt, await Kit.Dataset.ProjectUpdatedAtAsync(id));

        // The limits themselves are accepted, also on a project with images.
        Assert.Equal(DatasetDbStatus.Done, (await Dataset.AddImageAsync(token, DatasetTestKit.NewImage(id), None)).Status);
        foreach (var limits in new[] { new QualityThresholds(10, 5, 900), new QualityThresholds(100_000, 100_000, 999) })
        {
            Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectThresholdsAsync(token, id, limits, None));
            Assert.Equal(limits, (await Kit.Dataset.ProjectAsync(token, id)).Thresholds);
        }

        var invalid = new[]
        {
            new QualityThresholds(9, 30, 990),
            new QualityThresholds(100_001, 30, 990),
            new QualityThresholds(-1, 30, 990),
            new QualityThresholds(int.MinValue, 30, 990),
            new QualityThresholds(100, 4, 990),
            new QualityThresholds(100, 100_001, 990),
            new QualityThresholds(100, int.MaxValue, 990),
            new QualityThresholds(100, 30, 899),
            new QualityThresholds(100, 30, 1000),
            new QualityThresholds(100, 30, 0),
            new QualityThresholds(100, 30, 70_000),     // beyond smallint: sent as 32767
            new QualityThresholds(100, 30, -70_000),
        };
        var before = await Kit.SnapshotAsync();
        foreach (var t in invalid)
        {
            Assert.Equal(DatasetDbStatus.InvalidInput, await Repo.SetProjectThresholdsAsync(token, id, t, None));
        }

        // NULLs only from a direct call.
        foreach (var nullAt in Enumerable.Range(0, 4))
        {
            Assert.Equal((byte)2, await Kit.Dataset.StatusAsync("app.usp_Projects_SetThresholds",
                DatasetTestKit.Token(token),
                DatasetTestKit.Int("@ProjectId", nullAt == 0 ? null : id),
                DatasetTestKit.Int("@MinOkImages", nullAt == 1 ? null : 100),
                DatasetTestKit.Int("@MinImagesPerDefectType", nullAt == 2 ? null : 30),
                EvaluationTestKit.SmallInt("@TargetAccuracyPermille", nullAt == 3 ? null : (short)990)));
        }

        Assert.Equal(before, await Kit.SnapshotAsync());

        Assert.Equal(DatasetDbStatus.NotFound, await Repo.SetProjectThresholdsAsync(token, int.MaxValue, set, None));

        // Invalid input comes before not found and archived (order 1, 2, 4, 6).
        Assert.Equal(DatasetDbStatus.InvalidInput, await Repo.SetProjectThresholdsAsync(token, int.MaxValue, invalid[0], None));
        Assert.Equal(DatasetDbStatus.Done, await Dataset.SetProjectArchivedAsync(token, id, true, None));
        Assert.Equal(DatasetDbStatus.InvalidInput, await Repo.SetProjectThresholdsAsync(token, id, invalid[0], None));
        Assert.Equal(DatasetDbStatus.Archived, await Repo.SetProjectThresholdsAsync(token, id, QualityThresholds.Default, None));
        Assert.Equal(new QualityThresholds(100_000, 100_000, 999), (await Kit.Dataset.ProjectAsync(token, id)).Thresholds);
    }

    // ----- Stamp -----

    [SqlFact]
    public async Task Stamp_is_returned_for_existing_projects_and_refused_otherwise()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = await Kit.Dataset.CreateProjectAsync(token);

        var first = await Repo.GetDatasetStampAsync(token, id, None);
        Assert.Equal(DatasetDbStatus.Done, first.Status);
        Assert.Equal(32, first.Stamp!.Length);
        Assert.Equal(first.Stamp, (await Repo.GetDatasetStampAsync(token, id, None)).Stamp);
        Assert.Equal(first.Stamp, await Kit.StampAsAdminAsync(id));

        var missing = await Repo.GetDatasetStampAsync(token, int.MaxValue, None);
        Assert.Equal(new DatasetStampRecord(DatasetDbStatus.NotFound, null), missing);
        Assert.Equal((byte)2, await Kit.Dataset.StatusAsync("app.usp_DatasetEvaluations_GetStamp", DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", null)));

        // An archived project has a stamp too, and archiving does not change it.
        Assert.Equal(DatasetDbStatus.Done, await Dataset.SetProjectArchivedAsync(token, id, true, None));
        var archived = await Repo.GetDatasetStampAsync(token, id, None);
        Assert.Equal(DatasetDbStatus.Done, archived.Status);
        Assert.Equal(first.Stamp, archived.Stamp);
    }

    // ----- Save -----

    [SqlFact]
    public async Task Save_stores_the_evaluation_with_the_counts_of_the_database()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.TrainableProjectAsync(token)).ProjectId;

        var stamp = (await Repo.GetDatasetStampAsync(token, id, None)).Stamp!;
        var saved = await Repo.SaveEvaluationAsync(token, EvaluationTestKit.Row(id, stamp, EvaluationDbVerdict.Yellow, score: 89, errors: 0, warnings: 3) with { DurationMs = 1234 }, None);
        Assert.Equal(DatasetDbStatus.Done, saved.Status);
        Assert.True(saved.EvaluationId > 0);

        var row = Assert.Single((await Repo.ListEvaluationsAsync(token, id, None)).Evaluations);
        Assert.Equal(saved.EvaluationId, row.EvaluationId);
        Assert.Equal(SharedDatabaseFixture.AdminName, row.CreatedBy);
        Assert.Equal(DateTimeKind.Utc, row.CreatedAtUtc.Kind);
        Assert.InRange(row.CreatedAtUtc, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(1));
        Assert.Equal((89, EvaluationDbVerdict.Yellow, 0, 3), (row.Score, row.Verdict, row.ErrorCount, row.WarningCount));
        Assert.Equal((18, 11, 7, 2), (row.ImageCount, row.OkCount, row.DefectCount, row.TestCount));
        Assert.Equal(1234, row.DurationMs);
        Assert.True(row.IsCurrent);
        Assert.Equal(stamp, await Kit.StoredStampAsync(saved.EvaluationId!.Value));

        // Green and red, at the limits of their caps.
        Assert.Equal(DatasetDbStatus.Done, (await Repo.SaveEvaluationAsync(token, EvaluationTestKit.Row(id, stamp, EvaluationDbVerdict.Green, score: 100, errors: 0, warnings: 0), None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.SaveEvaluationAsync(token, EvaluationTestKit.Row(id, stamp, EvaluationDbVerdict.Green, score: 0, errors: 0, warnings: 0), None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.SaveEvaluationAsync(token, EvaluationTestKit.Row(id, stamp, EvaluationDbVerdict.Red, score: 49, errors: 1, warnings: 7), None)).Status);
        Assert.Equal(4, await Kit.CountEvaluationsAsync(id));
    }

    [SqlFact]
    public async Task Save_with_a_stale_stamp_is_a_conflict_and_stores_nothing()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = await Kit.Dataset.CreateProjectAsync(token);
        var stamp = (await Repo.GetDatasetStampAsync(token, id, None)).Stamp!;

        Assert.Equal(DatasetDbStatus.Done, (await Dataset.AddImageAsync(token, DatasetTestKit.NewImage(id), None)).Status);

        var other = await Kit.Dataset.CreateProjectAsync(token);
        var otherStamp = (await Repo.GetDatasetStampAsync(token, other, None)).Stamp!;

        var before = await Kit.SnapshotAsync();
        Assert.Equal(new SaveEvaluationRecord(DatasetDbStatus.Conflict, null), await Repo.SaveEvaluationAsync(token, EvaluationTestKit.Row(id, stamp, EvaluationDbVerdict.Red), None));

        // A stamp of another project, or random bytes, is not this project's either.
        Assert.Equal(DatasetDbStatus.Conflict, (await Repo.SaveEvaluationAsync(token, EvaluationTestKit.Row(id, otherStamp, EvaluationDbVerdict.Red), None)).Status);
        Assert.Equal(DatasetDbStatus.Conflict, (await Repo.SaveEvaluationAsync(token, EvaluationTestKit.Row(id, RandomNumberGenerator.GetBytes(32), EvaluationDbVerdict.Red), None)).Status);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // With the fresh stamp it goes through.
        var fresh = (await Repo.GetDatasetStampAsync(token, id, None)).Stamp!;
        Assert.Equal(DatasetDbStatus.Done, (await Repo.SaveEvaluationAsync(token, EvaluationTestKit.Row(id, fresh, EvaluationDbVerdict.Red), None)).Status);
    }

    [SqlFact]
    public async Task A_verdict_that_allows_training_is_stored_for_a_dataset_that_satisfies_every_rule()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.TrainableProjectAsync(token)).ProjectId;
        var stamp = (await Repo.GetDatasetStampAsync(token, id, None)).Stamp!;

        Assert.Equal(DatasetDbStatus.Done, (await Repo.SaveEvaluationAsync(token, EvaluationTestKit.Row(id, stamp, EvaluationDbVerdict.Yellow), None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.SaveEvaluationAsync(token, EvaluationTestKit.Row(id, stamp, EvaluationDbVerdict.Green), None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.SaveEvaluationAsync(token, EvaluationTestKit.Row(id, stamp, EvaluationDbVerdict.Red), None)).Status);
        Assert.Equal(3, await Kit.CountEvaluationsAsync(id));
    }

    /// <summary>Rule a: fewer OK images than MinOkImages.</summary>
    [SqlFact]
    public async Task A_verdict_that_allows_training_is_refused_while_the_database_sees_too_few_ok_images()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.TrainableProjectAsync(token);
        var id = project.ProjectId;

        // 11 OK images; 12 are asked for.
        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectThresholdsAsync(token, id, EvaluationTestKit.TrainableThresholds with { MinOkImages = 12 }, None));
        await Kit.AssertOnlyRedIsStoredAsync(token, id);

        // The twelfth OK image: now a yellow or green verdict is accepted.
        Assert.Equal(DatasetDbStatus.Done, (await Dataset.AddImageAsync(token, DatasetTestKit.NewImage(id), None)).Status);
        await Kit.AssertAllVerdictsAreStoredAsync(token, id);

        // Raising the threshold makes the stamp stale, and with the new stamp the rule applies again.
        var stamp = (await Repo.GetDatasetStampAsync(token, id, None)).Stamp!;
        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectThresholdsAsync(token, id, EvaluationTestKit.TrainableThresholds with { MinOkImages = 13 }, None));
        Assert.Equal(DatasetDbStatus.Conflict, (await Repo.SaveEvaluationAsync(token, EvaluationTestKit.Row(id, stamp, EvaluationDbVerdict.Red), None)).Status);
        await Kit.AssertOnlyRedIsStoredAsync(token, id);
    }

    /// <summary>Rule b: no active defect type.</summary>
    [SqlFact]
    public async Task A_verdict_that_allows_training_is_refused_without_an_active_defect_type()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.TrainableProjectAsync(token);

        Assert.Equal(DatasetDbStatus.Done, await Dataset.UpdateDefectTypeAsync(token, project.DefectTypeId, "Scratch", false, None));
        await Kit.AssertOnlyRedIsStoredAsync(token, project.ProjectId);

        // A second type, inactive too: still none active.
        var second = await Dataset.AddDefectTypeAsync(token, project.ProjectId, "Dent", None);
        Assert.Equal(DatasetDbStatus.Done, await Dataset.UpdateDefectTypeAsync(token, second.DefectTypeId!.Value, "Dent", false, None));
        await Kit.AssertOnlyRedIsStoredAsync(token, project.ProjectId);

        Assert.Equal(DatasetDbStatus.Done, await Dataset.UpdateDefectTypeAsync(token, project.DefectTypeId, "Scratch", true, None));
        await Kit.AssertAllVerdictsAreStoredAsync(token, project.ProjectId);
    }

    /// <summary>Rule c: fewer marked pictures than MinImagesPerDefectType.</summary>
    [SqlFact]
    public async Task A_verdict_that_allows_training_is_refused_with_fewer_marked_pictures_than_one_type_needs()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.TrainableProjectAsync(token);

        // Two masks removed: 5 marked pictures, 6 needed. The images stay defect images, so it
        // is the marks that are counted, not the labels.
        foreach (var image in project.DefectTrainImageIds.Take(2))
        {
            Assert.Equal(DatasetDbStatus.Done, (await Dataset.DeleteAnnotationAsync(token, image, None)).Status);
        }

        await Kit.AssertOnlyRedIsStoredAsync(token, project.ProjectId);

        // The threshold lowered to what there is: allowed again.
        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectThresholdsAsync(token, project.ProjectId, EvaluationTestKit.TrainableThresholds with { MinImagesPerDefectType = 5 }, None));
        await Kit.AssertAllVerdictsAreStoredAsync(token, project.ProjectId);

        // And raised above the 7 marks of an intact dataset: refused again.
        var intact = await Kit.TrainableProjectAsync(token);
        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectThresholdsAsync(token, intact.ProjectId, EvaluationTestKit.TrainableThresholds with { MinImagesPerDefectType = 8 }, None));
        await Kit.AssertOnlyRedIsStoredAsync(token, intact.ProjectId);
    }

    /// <summary>Rule d: OK images, none of them in test.</summary>
    [SqlFact]
    public async Task A_verdict_that_allows_training_is_refused_when_no_ok_image_is_in_test()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.TrainableProjectAsync(token);

        Assert.Equal(DatasetDbStatus.Done, (await Dataset.DeleteImageAsync(token, project.OkTestImageId, None)).Status);
        await Kit.AssertOnlyRedIsStoredAsync(token, project.ProjectId);

        Assert.Equal(DatasetDbStatus.Done, (await Dataset.AddImageAsync(token, DatasetTestKit.NewImage(project.ProjectId, DatasetSplit.Test), None)).Status);
        await Kit.AssertAllVerdictsAreStoredAsync(token, project.ProjectId);
    }

    /// <summary>Rule e: defect images, none of them in test.</summary>
    [SqlFact]
    public async Task A_verdict_that_allows_training_is_refused_when_no_defect_image_is_in_test()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.TrainableProjectAsync(token);

        // 6 marked pictures remain, as many as needed: only rule e is broken.
        Assert.Equal(DatasetDbStatus.Done, (await Dataset.DeleteImageAsync(token, project.DefectTestImageId, None)).Status);
        await Kit.AssertOnlyRedIsStoredAsync(token, project.ProjectId);

        // A defect image in test, even without a mask, satisfies the rule.
        Assert.Equal(DatasetDbStatus.Done, (await Dataset.AddImageAsync(token, DatasetTestKit.NewImage(project.ProjectId, DatasetSplit.Test) with { Label = ImageLabel.Defect }, None)).Status);
        await Kit.AssertAllVerdictsAreStoredAsync(token, project.ProjectId);
    }

    [SqlFact]
    public async Task Save_refuses_invalid_input()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.TrainableProjectAsync(token)).ProjectId;
        var stamp = (await Repo.GetDatasetStampAsync(token, id, None)).Stamp!;

        var good =EvaluationTestKit.Row(id, stamp, EvaluationDbVerdict.Yellow, score: 80, errors: 0, warnings: 2);
        var cases = new (string Label, NewEvaluationRow Row)[]
        {
            ("score 101 green", good with { Verdict = EvaluationDbVerdict.Green, Score = 101, WarningCount = 0 }),
            ("score 256 green", good with { Verdict = EvaluationDbVerdict.Green, Score = 256, WarningCount = 0 }),
            ("score -1 green", good with { Verdict = EvaluationDbVerdict.Green, Score = -1, WarningCount = 0 }),
            ("score 90 yellow", good with { Score = 90 }),
            ("score 50 red", good with { Verdict = EvaluationDbVerdict.Red, Score = 50, ErrorCount = 1 }),
            ("red without errors", good with { Verdict = EvaluationDbVerdict.Red, Score = 10, ErrorCount = 0 }),
            ("yellow with an error", good with { Score = 10, ErrorCount = 1 }),
            ("yellow without warnings", good with { WarningCount = 0 }),
            ("green with a warning", good with { Verdict = EvaluationDbVerdict.Green, WarningCount = 1 }),
            ("green with an error", good with { Verdict = EvaluationDbVerdict.Green, ErrorCount = 1, WarningCount = 0 }),
            ("negative errors", good with { Verdict = EvaluationDbVerdict.Red, Score = 10, ErrorCount = -1 }),
            ("negative warnings", good with { Verdict = EvaluationDbVerdict.Green, WarningCount = -1 }),
            ("negative duration", good with { DurationMs = -1 }),
            ("empty engine version", good with { EngineVersion = "" }),
            ("21-character engine version", good with { EngineVersion = new string('1', 21) }),
            ("engine version with a space", good with { EngineVersion = "0.5 0" }),
            ("engine version with a trailing space", good with { EngineVersion = "0.5.0 " }),
            ("engine version with a slash", good with { EngineVersion = "../0.5" }),
            ("report that is not JSON", good with { Report = "not json" }),
            ("empty report", good with { Report = "" }),
            ("truncated JSON", good with { Report = "{\"a\":" }),
            ("report one character too long", good with { Report = EvaluationTestKit.JsonOfLength(262_145) }),
            ("much too long report", good with { Report = EvaluationTestKit.JsonOfLength(3_000_000) }),
        };

        var before = await Kit.SnapshotAsync();
        var failures = new List<string>();
        foreach (var c in cases)
        {
            var result = await Repo.SaveEvaluationAsync(token, c.Row, None);
            if (result != new SaveEvaluationRecord(DatasetDbStatus.InvalidInput, null))
            {
                failures.Add($"{c.Label}: {result}");
            }
        }

        // Verdict text and NULLs: only from a direct call.
        foreach (var verdict in new[] { "Yellow", "YELLOW", "yellow ", " yellow", "yellow\0", "purple", "", "yello" })
        {
            var status = await Kit.Dataset.StatusAsync("app.usp_DatasetEvaluations_Save", (new SaveArgs(token, id, stamp) with { Verdict = verdict }).ToParameters());
            if (status != 2)
            {
                failures.Add($"verdict '{verdict}': {status}");
            }
        }

        var nulls = new SaveArgs[]
        {
            new(token, null, stamp),
            new SaveArgs(token, id, null),
            new SaveArgs(token, id, stamp) with { Score = null },
            new SaveArgs(token, id, stamp) with { Verdict = null },
            new SaveArgs(token, id, stamp) with { ErrorCount = null },
            new SaveArgs(token, id, stamp) with { WarningCount = null },
            new SaveArgs(token, id, stamp) with { DurationMs = null },
            new SaveArgs(token, id, stamp) with { EngineVersion = null },
            new SaveArgs(token, id, stamp) with { Report = null },
        };
        for (var i = 0; i < nulls.Length; i++)
        {
            var status = await Kit.Dataset.StatusAsync("app.usp_DatasetEvaluations_Save", nulls[i].ToParameters());
            if (status != 2)
            {
                failures.Add($"null case {i}: {status}");
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
        Assert.Equal(before, await Kit.SnapshotAsync());

        // The well-formed call itself, the longest report and the longest engine version are accepted.
        Assert.Equal((byte)0, await Kit.Dataset.StatusAsync("app.usp_DatasetEvaluations_Save", new SaveArgs(token, id, stamp).ToParameters()));
        Assert.Equal(DatasetDbStatus.Done, (await Repo.SaveEvaluationAsync(token, good with { Report = EvaluationTestKit.JsonOfLength(262_144), EngineVersion = "1.2.3-rc.4+cu132_abc" }, None)).Status);
    }

    [SqlFact]
    public async Task Save_checks_in_the_order_of_the_contract()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = await Kit.Dataset.CreateProjectAsync(token);
        var stamp = (await Repo.GetDatasetStampAsync(token, id, None)).Stamp!;
        var invalid = EvaluationTestKit.Row(id, stamp, EvaluationDbVerdict.Red) with { Score = 99 };

        // 4: a project that does not exist (2 first when the input is invalid too).
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.SaveEvaluationAsync(token, EvaluationTestKit.Row(int.MaxValue, stamp, EvaluationDbVerdict.Red), None)).Status);
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.SaveEvaluationAsync(token, invalid with { ProjectId = int.MaxValue }, None)).Status);

        // 6 before 5: archived with a stale stamp and a verdict the OK count does not allow.
        Assert.Equal(DatasetDbStatus.Done, await Dataset.SetProjectArchivedAsync(token, id, true, None));
        Assert.Equal(DatasetDbStatus.Archived, (await Repo.SaveEvaluationAsync(token, EvaluationTestKit.Row(id, RandomNumberGenerator.GetBytes(32), EvaluationDbVerdict.Green), None)).Status);
        Assert.Equal(DatasetDbStatus.Archived, (await Repo.SaveEvaluationAsync(token, EvaluationTestKit.Row(id, stamp, EvaluationDbVerdict.Red), None)).Status);
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.SaveEvaluationAsync(token, invalid, None)).Status);
        Assert.Equal(0, await Kit.CountEvaluationsAsync(id));
    }

    // ----- List and Get -----

    [SqlFact]
    public async Task List_is_newest_first_and_only_the_latest_state_is_current()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = await Kit.Dataset.CreateProjectAsync(token);
        Assert.Empty((await Repo.ListEvaluationsAsync(token, id, None)).Evaluations);

        var first = await Kit.SaveRedAsync(token, id);
        var second = await Kit.SaveRedAsync(token, id);
        var listed = (await Repo.ListEvaluationsAsync(token, id, None)).Evaluations;
        Assert.Equal([second, first], listed.Select(e => e.EvaluationId));
        Assert.All(listed, e => Assert.True(e.IsCurrent));

        // A change makes both outdated; a new evaluation is current, the old ones are not.
        Assert.Equal(DatasetDbStatus.Done, (await Dataset.AddImageAsync(token, DatasetTestKit.NewImage(id), None)).Status);
        Assert.All((await Repo.ListEvaluationsAsync(token, id, None)).Evaluations, e => Assert.False(e.IsCurrent));
        var third = await Kit.SaveRedAsync(token, id);
        listed = (await Repo.ListEvaluationsAsync(token, id, None)).Evaluations;
        Assert.Equal([third, second, first], listed.Select(e => e.EvaluationId));
        Assert.Equal([true, false, false], listed.Select(e => e.IsCurrent));
        Assert.Equal([1, 0, 0], listed.Select(e => e.ImageCount));

        // Evaluations of other projects are not listed.
        var other = await Kit.Dataset.CreateProjectAsync(token);
        await Kit.SaveRedAsync(token, other);
        Assert.Equal(3, (await Repo.ListEvaluationsAsync(token, id, None)).Evaluations.Count);

        // An archived project can still be listed and read.
        Assert.Equal(DatasetDbStatus.Done, await Dataset.SetProjectArchivedAsync(token, id, true, None));
        Assert.Equal(3, (await Repo.ListEvaluationsAsync(token, id, None)).Evaluations.Count);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.GetEvaluationAsync(token, third, None)).Status);

        var missing = await Repo.ListEvaluationsAsync(token, int.MaxValue, None);
        Assert.Equal(DatasetDbStatus.NotFound, missing.Status);
        Assert.Empty(missing.Evaluations);
        Assert.Equal((byte)2, await Kit.Dataset.StatusAsync("app.usp_DatasetEvaluations_List", DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", null)));
    }

    [SqlFact]
    public async Task The_newest_50_evaluations_of_a_project_are_kept()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = await Kit.Dataset.CreateProjectAsync(token);
        var other = await Kit.Dataset.CreateProjectAsync(token);
        var otherId = await Kit.SaveRedAsync(token, other);

        var ids = new List<long>();
        for (var i = 0; i < 55; i++)
        {
            ids.Add(await Kit.SaveRedAsync(token, id));
            Assert.Equal(Math.Min(i + 1, 50), await Kit.CountEvaluationsAsync(id));
        }

        var listed = (await Repo.ListEvaluationsAsync(token, id, None)).Evaluations;
        Assert.Equal(ids.Skip(5).Reverse(), listed.Select(e => e.EvaluationId));

        // The trimmed ones are gone; the other project's evaluation is untouched.
        foreach (var old in ids.Take(5))
        {
            Assert.Equal(DatasetDbStatus.NotFound, (await Repo.GetEvaluationAsync(token, old, None)).Status);
        }

        Assert.Equal(DatasetDbStatus.Done, (await Repo.GetEvaluationAsync(token, otherId, None)).Status);
        Assert.Equal(1, await Kit.CountEvaluationsAsync(other));
    }

    [SqlFact]
    public async Task Get_returns_the_stored_report_unchanged()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = (await Kit.TrainableProjectAsync(token)).ProjectId;
        var stamp = (await Repo.GetDatasetStampAsync(token, id, None)).Stamp!;

        // Non-ASCII text, a character outside the BMP, escapes and white space inside the JSON.
        const string report = "{\n  \"schema\": 1,\n  \"note\": \"Zgârietură pe capac — 名前 🙂 \\\"quoted\\\" \\u0001\",\n  \"values\": [1, 2.5, -3e2, true, null]\n}";
        var saved = await Repo.SaveEvaluationAsync(token, EvaluationTestKit.Row(id, stamp, EvaluationDbVerdict.Green, score: 97, errors: 0, warnings: 0) with
        {
            Report = report,
            EngineVersion = "0.5.0",
            DurationMs = 777,
        }, None);
        Assert.Equal(DatasetDbStatus.Done, saved.Status);

        var detail = await Repo.GetEvaluationAsync(token, saved.EvaluationId!.Value, None);
        Assert.Equal(DatasetDbStatus.Done, detail.Status);
        Assert.Equal(report, detail.Report);
        Assert.Equal(id, detail.ProjectId);
        Assert.Equal("0.5.0", detail.EngineVersion);
        var row = detail.Evaluation!;
        Assert.Equal(saved.EvaluationId, row.EvaluationId);
        Assert.Equal((97, EvaluationDbVerdict.Green, 0, 0, 777), (row.Score, row.Verdict, row.ErrorCount, row.WarningCount, row.DurationMs));
        Assert.Equal((18, 11, 7, 2), (row.ImageCount, row.OkCount, row.DefectCount, row.TestCount));
        Assert.Equal(SharedDatabaseFixture.AdminName, row.CreatedBy);
        Assert.Equal(DateTimeKind.Utc, row.CreatedAtUtc.Kind);
        Assert.True(row.IsCurrent);
        Assert.Equal(row, Assert.Single((await Repo.ListEvaluationsAsync(token, id, None)).Evaluations));

        // After a change it is no longer current.
        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectThresholdsAsync(token, id, new QualityThresholds(10, 5, 990), None));
        Assert.False((await Repo.GetEvaluationAsync(token, saved.EvaluationId!.Value, None)).Evaluation!.IsCurrent);

        Assert.Equal(new EvaluationDetailRecord(DatasetDbStatus.NotFound, null, null, null, null), await Repo.GetEvaluationAsync(token, long.MaxValue, None));
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.GetEvaluationAsync(token, 0, None)).Status);
        Assert.Equal((byte)2, await Kit.Dataset.StatusAsync("app.usp_DatasetEvaluations_Get", DatasetTestKit.Token(token), DatasetTestKit.BigInt("@EvaluationId", null)));
    }

    // ----- Upgrade -----

    /// <summary>
    /// A database at schema 3 that already holds projects, images and masks is brought to 4 by
    /// applying migration 004 alone, in its own transaction, as db/setup.ps1 does.
    /// </summary>
    [SqlFact]
    public async Task Migration_004_upgrades_a_populated_version_3_database()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10, upToMigration: 3);
        using (var setup = database.CreateApp())
        {
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateFirstAdminAsync("Upg.Admin", "upgrade admin pass 1"));
        }

        var dataset = new DatasetTestKit(database);
        var token = await dataset.TokenAsync("Upg.Admin", "upgrade admin pass 1");
        var (projectId, imageId, _) = await dataset.CreateProjectWithDataAsync(token);
        Assert.Equal(DatasetDbStatus.Done, (await dataset.Repository.AddImageAsync(token, DatasetTestKit.NewImage(projectId, DatasetSplit.Test), CancellationToken.None)).Status);
        var archived = await dataset.CreateProjectAsync(token);
        Assert.Equal(DatasetDbStatus.Done, await dataset.Repository.SetProjectArchivedAsync(token, archived, true, CancellationToken.None));

        Assert.Equal(3, await dataset.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));
        await database.ApplyMigrationAsync(4);
        Assert.Equal(4, await dataset.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));

        // Existing projects have the defaults, their data is intact.
        var kit = new EvaluationTestKit(database);
        var projects = (await dataset.Repository.ListProjectsAsync(token, true, CancellationToken.None)).Projects;
        Assert.Equal(2, projects.Count);
        Assert.All(projects, p => Assert.Equal(QualityThresholds.Default, p.Thresholds));
        Assert.Equal(new ProjectCounts(2, 1, 1, 1, 1), Assert.Single(projects, p => p.ProjectId == projectId).Counts);

        // The new procedures work on the old data.
        var stamp = await kit.Repository.GetDatasetStampAsync(token, projectId, CancellationToken.None);
        Assert.Equal(DatasetDbStatus.Done, stamp.Status);
        var saved = await kit.Repository.SaveEvaluationAsync(token, EvaluationTestKit.Row(projectId, stamp.Stamp!, EvaluationDbVerdict.Red), CancellationToken.None);
        Assert.Equal(DatasetDbStatus.Done, saved.Status);
        Assert.True(Assert.Single((await kit.Repository.ListEvaluationsAsync(token, projectId, CancellationToken.None)).Evaluations).IsCurrent);
        Assert.Equal(DatasetDbStatus.Done, (await dataset.Repository.SetImageLabelAsync(token, imageId, ImageLabel.Ok, CancellationToken.None)).Status);
        Assert.False((await kit.Repository.GetEvaluationAsync(token, saved.EvaluationId!.Value, CancellationToken.None)).Evaluation!.IsCurrent);
        Assert.Equal(DatasetDbStatus.Done, await kit.Repository.SetProjectThresholdsAsync(token, projectId, new QualityThresholds(20, 10, 950), CancellationToken.None));
        Assert.Equal(DatasetDbStatus.Archived, await kit.Repository.SetProjectThresholdsAsync(token, archived, new QualityThresholds(20, 10, 950), CancellationToken.None));

        // Applying it again is refused, and changes nothing.
        var ex = await Assert.ThrowsAsync<SqlException>(() => database.ApplyMigrationAsync(4));
        Assert.Contains("already been applied", ex.Message, StringComparison.Ordinal);
        Assert.Equal(4, await dataset.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));
    }
}

/// <summary>What <see cref="EvaluationTestKit.TrainableProjectAsync"/> built.</summary>
internal sealed record TrainableProject(int ProjectId, int DefectTypeId, long OkTestImageId, long DefectTestImageId, IReadOnlyList<long> DefectTrainImageIds);

/// <summary>Direct-call arguments of <c>app.usp_DatasetEvaluations_Save</c>; null sends NULL.</summary>
internal sealed record SaveArgs(byte[]? SessionToken, int? ProjectId, byte[]? DatasetStamp)
{
    public byte? Score { get; init; } = 10;

    public string? Verdict { get; init; } = "red";

    public int? ErrorCount { get; init; } = 1;

    public int? WarningCount { get; init; } = 0;

    public int? DurationMs { get; init; } = 100;

    public string? EngineVersion { get; init; } = "0.5.0";

    public string? Report { get; init; } = "{}";

    public SqlParameter[] ToParameters() =>
    [
        DatasetTestKit.Token(SessionToken),
        DatasetTestKit.Int("@ProjectId", ProjectId),
        DatasetTestKit.Binary("@DatasetStamp", DatasetStamp),
        DatasetTestKit.TinyInt("@Score", Score),
        DatasetTestKit.VarChar("@Verdict", Verdict),
        DatasetTestKit.Int("@ErrorCount", ErrorCount),
        DatasetTestKit.Int("@WarningCount", WarningCount),
        DatasetTestKit.Int("@DurationMs", DurationMs),
        DatasetTestKit.VarChar("@EngineVersion", EngineVersion),
        new SqlParameter("@Report", SqlDbType.NVarChar, -1) { Value = (object?)Report ?? DBNull.Value },
    ];
}

/// <summary>Shared by the evaluation tests: the repository under test, helpers and inspection as the server administrator.</summary>
internal sealed class EvaluationTestKit
{
    /// <summary>The five procedures of migration 004.</summary>
    public static readonly string[] Procedures =
    [
        "app.usp_Projects_SetThresholds",
        "app.usp_DatasetEvaluations_GetStamp",
        "app.usp_DatasetEvaluations_Save",
        "app.usp_DatasetEvaluations_List",
        "app.usp_DatasetEvaluations_Get",
    ];

    public EvaluationTestKit(SqlTestDatabase db)
    {
        Dataset = new DatasetTestKit(db);
        Repository = new SqlAuthRepository(new SqlConnectionFactory(Options.Create(new DatabaseOptions { ConnectionString = db.AppConnectionString })));
    }

    public DatasetTestKit Dataset { get; }

    internal IEvaluationRepository Repository { get; }

    internal static NewEvaluationRow Row(int projectId, byte[] stamp, EvaluationDbVerdict verdict, int? score = null, int? errors = null, int? warnings = null) => new(
        projectId,
        stamp,
        score ?? verdict switch { EvaluationDbVerdict.Red => 30, EvaluationDbVerdict.Yellow => 75, _ => 95 },
        verdict,
        errors ?? (verdict == EvaluationDbVerdict.Red ? 2 : 0),
        warnings ?? (verdict == EvaluationDbVerdict.Yellow ? 1 : 0),
        5000,
        "0.5.0",
        """{"schema":1,"findings":[]}""");

    /// <summary>A JSON array holding one string, exactly <paramref name="length"/> characters long in total.</summary>
    public static string JsonOfLength(int length) => "[\"" + new string('a', length - 4) + "\"]";

    /// <summary>A project with <paramref name="ok"/> OK training images and MinOkImages set to <paramref name="minOk"/>.</summary>
    public async Task<int> ProjectWithOkImagesAsync(byte[] token, int ok, int minOk)
    {
        var id = await Dataset.CreateProjectAsync(token);
        Assert.Equal(DatasetDbStatus.Done, await Repository.SetProjectThresholdsAsync(token, id, new QualityThresholds(minOk, 30, 990), CancellationToken.None));
        for (var i = 0; i < ok; i++)
        {
            Assert.Equal(DatasetDbStatus.Done, (await Dataset.Repository.AddImageAsync(token, DatasetTestKit.NewImage(id), CancellationToken.None)).Status);
        }

        return id;
    }

    /// <summary>
    /// A project on which the database lets a yellow or green verdict through: thresholds 10 / 6,
    /// one active defect type, 10 OK training images and 1 OK test image, 6 marked defect
    /// training images and 1 marked defect test image (18 images, 11 OK, 7 defect, 2 in test,
    /// 7 marked). Each rule of usp_DatasetEvaluations_Save can be broken on its own from here:
    /// removing the OK or the defect test image, or two masks, breaks exactly one rule.
    /// </summary>
    public async Task<TrainableProject> TrainableProjectAsync(byte[] token)
    {
        var none = CancellationToken.None;
        var id = await Dataset.CreateProjectAsync(token);
        Assert.Equal(DatasetDbStatus.Done, await Repository.SetProjectThresholdsAsync(token, id, TrainableThresholds, none));
        var type = await Dataset.Repository.AddDefectTypeAsync(token, id, "Scratch", none);
        Assert.Equal(DatasetDbStatus.Done, type.Status);

        async Task<long> AddAsync(ImageLabel label, DatasetSplit split)
        {
            var added = await Dataset.Repository.AddImageAsync(token, DatasetTestKit.NewImage(id, split) with { Label = label }, none);
            Assert.Equal(DatasetDbStatus.Done, added.Status);
            if (label == ImageLabel.Defect)
            {
                Assert.Equal(DatasetDbStatus.Done, (await Dataset.Repository.SaveAnnotationAsync(token, added.ImageId!.Value, Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), 50, none)).Status);
            }

            return added.ImageId!.Value;
        }

        for (var i = 0; i < 10; i++)
        {
            await AddAsync(ImageLabel.Ok, DatasetSplit.Train);
        }

        var okTest = await AddAsync(ImageLabel.Ok, DatasetSplit.Test);
        var defectTrain = new List<long>();
        for (var i = 0; i < 6; i++)
        {
            defectTrain.Add(await AddAsync(ImageLabel.Defect, DatasetSplit.Train));
        }

        var defectTest = await AddAsync(ImageLabel.Defect, DatasetSplit.Test);
        return new TrainableProject(id, type.DefectTypeId!.Value, okTest, defectTest, defectTrain);
    }

    /// <summary>
    /// With the current stamp: a yellow and a green save are refused with 5 and store nothing,
    /// while the same call with a red verdict is stored.
    /// </summary>
    public async Task AssertOnlyRedIsStoredAsync(byte[] token, int projectId)
    {
        var none = CancellationToken.None;
        var stamp = (await Repository.GetDatasetStampAsync(token, projectId, none)).Stamp!;
        var before = await SnapshotAsync();
        foreach (var verdict in new[] { EvaluationDbVerdict.Yellow, EvaluationDbVerdict.Green })
        {
            Assert.Equal(new SaveEvaluationRecord(DatasetDbStatus.Conflict, null), await Repository.SaveEvaluationAsync(token, Row(projectId, stamp, verdict), none));
        }

        Assert.Equal(before, await SnapshotAsync());
        Assert.Equal(DatasetDbStatus.Done, (await Repository.SaveEvaluationAsync(token, Row(projectId, stamp, EvaluationDbVerdict.Red), none)).Status);
    }

    /// <summary>With the current stamp: yellow, green and red are all stored.</summary>
    public async Task AssertAllVerdictsAreStoredAsync(byte[] token, int projectId)
    {
        var none = CancellationToken.None;
        var stamp = (await Repository.GetDatasetStampAsync(token, projectId, none)).Stamp!;
        foreach (var verdict in new[] { EvaluationDbVerdict.Yellow, EvaluationDbVerdict.Green, EvaluationDbVerdict.Red })
        {
            Assert.Equal(DatasetDbStatus.Done, (await Repository.SaveEvaluationAsync(token, Row(projectId, stamp, verdict), none)).Status);
        }
    }

    /// <summary>The thresholds of <see cref="TrainableProjectAsync"/>.</summary>
    public static QualityThresholds TrainableThresholds { get; } = new(10, 6, 990);

    /// <summary>Saves a red evaluation with the current stamp and returns its id.</summary>
    public async Task<long> SaveRedAsync(byte[] token, int projectId)
    {
        var stamp = (await Repository.GetDatasetStampAsync(token, projectId, CancellationToken.None)).Stamp!;
        var saved = await Repository.SaveEvaluationAsync(token, Row(projectId, stamp, EvaluationDbVerdict.Red), CancellationToken.None);
        Assert.Equal(DatasetDbStatus.Done, saved.Status);
        return saved.EvaluationId!.Value;
    }

    /// <summary>Parameters of the right types and shapes for each procedure, with the given token.</summary>
    public static SqlParameter[] WellFormedParameters(string procedure, byte[]? token, int projectId = int.MaxValue, long evaluationId = long.MaxValue, byte[]? stamp = null) => procedure switch
    {
        "app.usp_Projects_SetThresholds" => [DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", projectId), DatasetTestKit.Int("@MinOkImages", 50), DatasetTestKit.Int("@MinImagesPerDefectType", 20), SmallInt("@TargetAccuracyPermille", 950)],
        "app.usp_DatasetEvaluations_GetStamp" => [DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", projectId)],
        "app.usp_DatasetEvaluations_Save" => new SaveArgs(token, projectId, stamp ?? RandomNumberGenerator.GetBytes(32)).ToParameters(),
        "app.usp_DatasetEvaluations_List" => [DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", projectId)],
        "app.usp_DatasetEvaluations_Get" => [DatasetTestKit.Token(token), DatasetTestKit.BigInt("@EvaluationId", evaluationId)],
        _ => throw new ArgumentOutOfRangeException(nameof(procedure), procedure, "Unknown procedure."),
    };

    public static SqlParameter SmallInt(string name, short? value) => new(name, SqlDbType.SmallInt) { Value = (object?)value ?? DBNull.Value };

    // ----- Inspection as the server administrator -----

    /// <summary>Every row of dbo.Projects and dbo.DatasetEvaluations, as JSON: equal snapshots mean nothing was written there.</summary>
    public async Task<string> SnapshotAsync() =>
        await Dataset.ScalarAsAdminAsync<string>("SELECT ISNULL((SELECT * FROM dbo.Projects ORDER BY ProjectId FOR JSON PATH, INCLUDE_NULL_VALUES), N'[]');")
        + "\n"
        + await Dataset.ScalarAsAdminAsync<string>("SELECT ISNULL((SELECT * FROM dbo.DatasetEvaluations ORDER BY EvaluationId FOR JSON PATH, INCLUDE_NULL_VALUES), N'[]');");

    public Task<int> CountEvaluationsAsync(int projectId) =>
        Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.DatasetEvaluations WHERE ProjectId = @ProjectId;", DatasetTestKit.Int("@ProjectId", projectId));

    public async Task<byte[]?> StampAsAdminAsync(int projectId)
    {
        var value = await Dataset.ScalarAsAdminAsync<object>("SELECT internal.ufn_DatasetStamp(@ProjectId);", DatasetTestKit.Int("@ProjectId", projectId));
        return value as byte[];
    }

    public Task<byte[]> StoredStampAsync(long evaluationId) =>
        Dataset.ScalarAsAdminAsync<byte[]>("SELECT DatasetStamp FROM dbo.DatasetEvaluations WHERE EvaluationId = @Id;", DatasetTestKit.BigInt("@Id", evaluationId));

    /// <summary>
    /// The stamp computed here, in C#, from the rows read as the server administrator, following
    /// the canonical text documented in the header of migration 004. Equal to the database's
    /// value only if the database hashed the whole text, in exactly that format.
    /// </summary>
    public async Task<byte[]> ExpectedStampAsync(int projectId) =>
        SHA256.HashData(Encoding.ASCII.GetBytes(await ExpectedStampTextAsync(projectId)));

    /// <summary>The canonical text of <see cref="ExpectedStampAsync"/>.</summary>
    public async Task<string> ExpectedStampTextAsync(int projectId)
    {
        var p = DatasetTestKit.Int("@ProjectId", projectId);
        var project = Assert.Single(await Dataset.RowsAsAdminAsync(
            "SELECT ProjectId, MinOkImages, MinImagesPerDefectType, TargetAccuracyPermille, TestPercent, RoiX, RoiY, RoiWidth, RoiHeight FROM dbo.Projects WHERE ProjectId = @ProjectId;", p));
        var types = await Dataset.RowsAsAdminAsync(
            "SELECT ClassIndex, IsActive FROM dbo.DefectTypes WHERE ProjectId = @ProjectId ORDER BY ClassIndex;", DatasetTestKit.Int("@ProjectId", projectId));
        var images = await Dataset.RowsAsAdminAsync(
            "SELECT i.ImageId, i.Label, i.Split, a.MaskKey FROM dbo.Images AS i LEFT JOIN dbo.Annotations AS a ON a.ImageId = i.ImageId WHERE i.ProjectId = @ProjectId ORDER BY i.ImageId;",
            DatasetTestKit.Int("@ProjectId", projectId));

        static string N(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture)!;

        var text = new StringBuilder("licenta-dataset-stamp-v1");
        text.Append("|P").Append(N(project[0]))
            .Append("|K").Append(N(project[1])).Append(',').Append(N(project[2])).Append(',').Append(N(project[3]))
            .Append("|S").Append(N(project[4]))
            .Append("|R").Append(project[5] is null ? "none" : $"{N(project[5])},{N(project[6])},{N(project[7])},{N(project[8])}");
        text.Append("|T").Append(types.Count).Append(':')
            .AppendJoin(',', types.Select(t => N(t[0]) + ":" + ((bool)t[1]! ? "1" : "0")));
        text.Append("|I").Append(images.Count).Append(':')
            .AppendJoin(';', images.Select(i => $"{N(i[0])},{i[1]},{i[2]},{(i[3] is Guid g ? g.ToString("D").ToUpperInvariant() : "-")}"));
        text.Append("|end");

        return text.ToString();
    }
}
