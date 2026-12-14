using System.Data;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Licenta.Tests.Integration;

/// <summary>
/// Migration 009 (docs/feedback.md): feedback on inspections, the re-training queue and
/// threshold, and a re-training from Begin to its decision, through <see cref="IFeedbackRepository"/>
/// and directly as the low-privilege login.
/// </summary>
[Collection(SqlServerTests.Name)]
public sealed class FeedbackIntegrationTests(SharedDatabaseFixture fixture)
{
    private FeedbackTestKit Kit { get; } = new(fixture.Database);

    private IFeedbackRepository Repo => Kit.Repository;

    private SqlTestDatabase Db => fixture.Database;

    private static CancellationToken None => CancellationToken.None;

    // ----- Feedback: what is recorded -----

    [SqlFact]
    public async Task An_operator_confirms_inspections_and_each_picture_becomes_a_training_image()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var (_, operatorId, op) = await Kit.Inspection.CreateUserAsync(Role.Operator);

        // A folder image the model called OK, confirmed as a defect with a mask.
        var okInspection = await Kit.InspectAsync(op, project);
        var sent = FeedbackTestKit.WithMask(FeedbackTestKit.Feedback(okInspection));
        var added = await Repo.AddFeedbackAsync(op, sent, None);
        Assert.Equal(FeedbackDbStatus.Done, added.Status);
        Assert.Equal(FeedbackDbOutcome.Added, added.Outcome);
        Assert.True(added.FeedbackId > 0);
        Assert.Equal((1, FeedbackDbRules.DefaultRetrainThreshold), (added.PendingCount, added.RetrainThreshold));

        var image = await Kit.RowAsync("SELECT * FROM dbo.Images WHERE ImageId = @Id;", DatasetTestKit.BigInt("@Id", added.ImageId));
        Assert.Equal((project.ProjectId, sent.FileKey, "png", "part 001.png", "defect"), ((int)image["ProjectId"]!, (Guid)image["FileKey"]!, (string)image["Format"]!, (string)image["OriginalName"]!, (string)image["Label"]!));
        Assert.Equal(("feedback", "train", 512, 512, sent.FileSize), ((string)image["Source"]!, (string)image["Split"]!, (int)image["Width"]!, (int)image["Height"]!, (long)image["FileSize"]!));
        Assert.Equal(Convert.ToHexString(sent.Sha256), Convert.ToHexString((byte[])image["Sha256"]!));
        Assert.Equal((sent.PerceptualHash, operatorId), ((long)image["PerceptualHash"]!, (int)image["CreatedByUserId"]!));

        var mask = await Kit.RowAsync("SELECT * FROM dbo.Annotations WHERE ImageId = @Id;", DatasetTestKit.BigInt("@Id", added.ImageId));
        Assert.Equal((sent.MaskKey!.Value, sent.DefectPixels!.Value, operatorId), ((Guid)mask["MaskKey"]!, (int)mask["DefectPixels"]!, (int)mask["UpdatedByUserId"]!));
        Assert.Equal(Convert.ToHexString(sent.MaskSha256!), Convert.ToHexString((byte[])mask["MaskSha256"]!));

        var feedback = await Kit.FeedbackRowAsync(okInspection);
        Assert.Equal((added.FeedbackId!.Value, project.ProjectId, "defect", false, project.ChampionVersion), ((long)feedback["FeedbackId"]!, (int)feedback["ProjectId"]!, (string)feedback["Label"]!, (bool)feedback["PredictedDefect"]!, (int)feedback["ModelVersion"]!));
        Assert.Equal(((byte)1, added.ImageId, (long?)null, operatorId), ((byte)feedback["Outcome"]!, (long?)feedback["ImageId"], (long?)feedback["RetrainingId"], (int)feedback["UserId"]!));

        // A camera frame the model called a defect, confirmed OK: no name of its own, no mask.
        var cameraInspection = await Kit.InspectAsync(op, project, defect: true);
        var ok = await Repo.AddFeedbackAsync(op, FeedbackTestKit.Feedback(cameraInspection), None);
        Assert.Equal((FeedbackDbStatus.Done, FeedbackDbOutcome.Added, 2), (ok.Status, ok.Outcome, ok.PendingCount));
        var frame = await Kit.RowAsync("SELECT OriginalName, Label, Split FROM dbo.Images WHERE ImageId = @Id;", DatasetTestKit.BigInt("@Id", ok.ImageId));
        Assert.Equal(($"feedback-{cameraInspection.ToString(CultureInfo.InvariantCulture)}.png", "ok", "train"), ((string)frame["OriginalName"]!, (string)frame["Label"]!, (string)frame["Split"]!));
        Assert.Equal(0, await Kit.Dataset.CountAnnotationsAsync(ok.ImageId!.Value));
        Assert.True((bool)(await Kit.FeedbackRowAsync(cameraInspection))["PredictedDefect"]!);

        // A file name longer than an image name may be: a name of its own; one of exactly 150 is kept.
        var longName = await Kit.InspectAsync(op, project, name: new string('n', 196) + ".png");
        var named = await Repo.AddFeedbackAsync(op, FeedbackTestKit.Feedback(longName), None);
        Assert.Equal($"feedback-{longName.ToString(CultureInfo.InvariantCulture)}.png", await Kit.ImageNameAsync(named.ImageId!.Value));
        var fitting = new string('m', 146) + ".png";
        var fits = await Kit.InspectAsync(op, project, name: fitting);
        Assert.Equal(fitting, await Kit.ImageNameAsync((await Repo.AddFeedbackAsync(op, FeedbackTestKit.Feedback(fits), None)).ImageId!.Value));

        // The images are listed with the dataset, as feedback, in the training part.
        var listed = await Kit.Dataset.Repository.ListImagesAsync(admin, project.ProjectId, 0, 500, None);
        Assert.Equal(4, listed.Images.Count(i => i.Source == ImageSource.Feedback && i.Split == DatasetSplit.Train));
        SessionContext.Zero(op);
    }

    [SqlFact]
    public async Task A_picture_near_a_test_picture_is_refused_up_to_distance_5_and_accepted_from_6()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(token);

        // Every image of the project (two of them test) has the hash DatasetHash.
        var cases = new (string Name, long Hash, FeedbackDbOutcome Outcome)[]
        {
            ("distance 0", FeedbackTestKit.DatasetHash, FeedbackDbOutcome.NearTestImage),
            ("distance 1", FeedbackTestKit.DatasetHash ^ 1, FeedbackDbOutcome.NearTestImage),
            ("distance 5", FeedbackTestKit.DatasetHash ^ 0x1F, FeedbackDbOutcome.NearTestImage),
            ("distance 5 with the sign bit", FeedbackTestKit.DatasetHash ^ (long.MinValue | 0xF), FeedbackDbOutcome.NearTestImage),
            ("distance 6", FeedbackTestKit.DatasetHash ^ 0x3F, FeedbackDbOutcome.Added),
            ("distance 6 with the sign bit", FeedbackTestKit.DatasetHash ^ (long.MinValue | 0x1F), FeedbackDbOutcome.Added),
            ("distance 64", ~FeedbackTestKit.DatasetHash, FeedbackDbOutcome.Added),
        };

        var pending = 0;
        foreach (var (name, hash, outcome) in cases)
        {
            var inspection = await Kit.InspectAsync(token, project);
            var added = await Repo.AddFeedbackAsync(token, FeedbackTestKit.Feedback(inspection, hash: hash), None);
            pending += outcome == FeedbackDbOutcome.Added ? 1 : 0;
            Assert.True(added.Status == FeedbackDbStatus.Done && added.Outcome == outcome && added.PendingCount == pending, name);
            Assert.True((added.ImageId is not null) == (outcome == FeedbackDbOutcome.Added), name);
            Assert.Equal((byte)outcome, (byte)(await Kit.FeedbackRowAsync(inspection))["Outcome"]!);
        }

        // Only the three pictures that were added are new images, all in the training part.
        Assert.Equal(3, await Kit.Dataset.ScalarAsAdminAsync<int>(
            "SELECT COUNT(*) FROM dbo.Images WHERE ProjectId = @Id AND Source = 'feedback' AND Split = 'train';", DatasetTestKit.Int("@Id", project.ProjectId)));
        Assert.Equal(0, await Kit.Dataset.ScalarAsAdminAsync<int>(
            "SELECT COUNT(*) FROM dbo.Images WHERE ProjectId = @Id AND Source = 'feedback' AND Split = 'test';", DatasetTestKit.Int("@Id", project.ProjectId)));
    }

    [SqlFact]
    public async Task A_picture_with_the_content_of_a_project_image_is_not_added_again()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(token);
        var other = await Kit.Inspection.ProjectWithChampionAsync(token);
        var testSha = await Kit.Dataset.ScalarAsAdminAsync<byte[]>(
            "SELECT TOP (1) Sha256 FROM dbo.Images WHERE ProjectId = @Id AND Split = 'test';", DatasetTestKit.Int("@Id", project.ProjectId));

        // The content of a test picture, with its hash: the same content decides first (2, not 3).
        var sameAsTest = await Kit.InspectAsync(token, project);
        var refused = await Repo.AddFeedbackAsync(token, FeedbackTestKit.Feedback(sameAsTest, hash: FeedbackTestKit.DatasetHash) with { Sha256 = testSha }, None);
        Assert.Equal((FeedbackDbStatus.Done, FeedbackDbOutcome.SameContent, (long?)null, 0), (refused.Status, refused.Outcome, refused.ImageId, refused.PendingCount));

        // The content of an earlier feedback picture.
        var first = FeedbackTestKit.Feedback(await Kit.InspectAsync(token, project));
        Assert.Equal(FeedbackDbOutcome.Added, (await Repo.AddFeedbackAsync(token, first, None)).Outcome);
        var again = await Repo.AddFeedbackAsync(token, FeedbackTestKit.WithMask(FeedbackTestKit.Feedback(await Kit.InspectAsync(token, project))) with { Sha256 = first.Sha256 }, None);
        Assert.Equal((FeedbackDbOutcome.SameContent, 1), (again.Outcome, again.PendingCount));

        // The same content in another project is a new picture there.
        var elsewhere = await Repo.AddFeedbackAsync(token, FeedbackTestKit.Feedback(await Kit.InspectAsync(token, other)) with { Sha256 = first.Sha256 }, None);
        Assert.Equal(FeedbackDbOutcome.Added, elsewhere.Outcome);
        Assert.Equal(1, await Kit.Dataset.ScalarAsAdminAsync<int>(
            "SELECT COUNT(*) FROM dbo.Images WHERE ProjectId = @Id AND Sha256 = @Sha;", DatasetTestKit.Int("@Id", project.ProjectId), DatasetTestKit.Binary("@Sha", first.Sha256)));
    }

    [SqlFact]
    public async Task A_picture_joins_the_group_of_the_nearest_training_picture_while_the_group_has_fewer_than_8()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(token);

        // Two training pictures far from the test pictures, 4 bits apart, in groups of their own.
        var near = ~FeedbackTestKit.DatasetHash;
        var groupA = Guid.NewGuid();
        var groupB = Guid.NewGuid();
        await Kit.AddImageAsync(token, project.ProjectId, near, groupA, DatasetSplit.Train);
        await Kit.AddImageAsync(token, project.ProjectId, near ^ 0xF0, groupB, DatasetSplit.Train);

        // The nearest one decides: 1 bit from A (3 from B), then 1 bit from B (3 from A).
        Assert.Equal(groupA, await Kit.GroupOfFeedbackAsync(token, project, near ^ 0x80));
        Assert.Equal(groupB, await Kit.GroupOfFeedbackAsync(token, project, near ^ 0x70));

        // Group A grows to 8 pictures (A, the first feedback and 6 more), then is full.
        for (var bit = 8; bit < 14; bit++)
        {
            Assert.Equal(groupA, await Kit.GroupOfFeedbackAsync(token, project, near ^ (1L << bit)));
        }

        Assert.Equal(8, await Kit.GroupSizeAsync(project.ProjectId, groupA));
        var own = await Kit.GroupOfFeedbackAsync(token, project, near ^ (1L << 20));
        Assert.NotEqual(groupA, own);
        Assert.NotEqual(groupB, own);
        Assert.Equal(1, await Kit.GroupSizeAsync(project.ProjectId, own));
        Assert.Equal(8, await Kit.GroupSizeAsync(project.ProjectId, groupA));

        // More than 5 bits from every training picture: a group of its own.
        var far = await Kit.GroupOfFeedbackAsync(token, project, near ^ 0x3F00_0000_0000);
        Assert.Equal(1, await Kit.GroupSizeAsync(project.ProjectId, far));

        // Every group stays on one side (the indexed view of 003 would have refused otherwise).
        Assert.Equal(0, await Kit.Dataset.ScalarAsAdminAsync<int>(
            "SELECT COUNT(*) FROM (SELECT GroupKey FROM dbo.Images WHERE ProjectId = @Id GROUP BY GroupKey HAVING COUNT(DISTINCT Split) > 1) AS g;",
            DatasetTestKit.Int("@Id", project.ProjectId)));
    }

    // ----- Feedback: refusals and the order of the checks -----

    [SqlFact]
    public async Task Every_value_that_breaks_a_rule_is_refused_with_2_and_writes_nothing()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(token);
        var inspection = await Kit.InspectAsync(token, project);
        var usedFileKey = await Kit.Dataset.ScalarAsAdminAsync<Guid>("SELECT TOP (1) FileKey FROM dbo.Images WHERE ProjectId = @Id;", DatasetTestKit.Int("@Id", project.ProjectId));
        var usedMaskKey = await Kit.Dataset.ScalarAsAdminAsync<Guid>("SELECT TOP (1) MaskKey FROM dbo.Annotations;");
        var ok = FeedbackTestKit.Feedback(inspection);
        var defect = FeedbackTestKit.WithMask(ok);

        var cases = new (string Name, NewFeedback Value)[]
        {
            ("empty file key", ok with { FileKey = Guid.Empty }),
            ("file key of an image", ok with { FileKey = usedFileKey }),
            ("empty file", ok with { FileSize = 0 }),
            ("negative size", ok with { FileSize = -1 }),
            ("one byte over 8 MiB", ok with { FileSize = FeedbackDbRules.MaxFileSize + 1 }),
            ("a mask key alone", ok with { IsDefect = true, MaskKey = Guid.NewGuid() }),
            ("a mask hash alone", ok with { IsDefect = true, MaskSha256 = RandomNumberGenerator.GetBytes(32) }),
            ("pixels alone", ok with { IsDefect = true, DefectPixels = 5 }),
            ("a mask without pixels", defect with { DefectPixels = null }),
            ("a mask with an OK label", defect with { IsDefect = false }),
            ("no marked pixel", defect with { DefectPixels = 0 }),
            ("more pixels than the map", defect with { DefectPixels = 262_145 }),
            ("empty mask key", defect with { MaskKey = Guid.Empty }),
            ("mask key of an annotation", defect with { MaskKey = usedMaskKey }),
        };

        var before = await Kit.SnapshotAsync();
        var failures = new List<string>();
        foreach (var (name, value) in cases)
        {
            var added = await Repo.AddFeedbackAsync(token, value, None);
            if (added != new AddFeedbackRecord(FeedbackDbStatus.InvalidInput))
            {
                failures.Add($"{name}: {added.Status}");
            }
        }

        // Values the repository cannot send, directly.
        var direct = new (string Name, FeedbackAddArgs Args)[]
        {
            ("label OK", new FeedbackAddArgs(token, inspection) { Label = "OK" }),
            ("label with a trailing space", new FeedbackAddArgs(token, inspection) { Label = "ok " }),
            ("label defects", new FeedbackAddArgs(token, inspection) { Label = "defects" }),
            ("empty label", new FeedbackAddArgs(token, inspection) { Label = "" }),
            ("label nok", new FeedbackAddArgs(token, inspection) { Label = "nok" }),
        };
        foreach (var (name, args) in direct)
        {
            if (await Kit.Dataset.StatusAsync(FeedbackTestKit.Add, args.ToParameters()) != 2)
            {
                failures.Add(name);
            }
        }

        foreach (var parameter in FeedbackAddArgs.Required)
        {
            if (await Kit.Dataset.StatusAsync(FeedbackTestKit.Add, new FeedbackAddArgs(token, inspection) { NullParameter = parameter }.ToParameters()) != 2)
            {
                failures.Add($"NULL {parameter}");
            }
        }

        Assert.Empty(failures);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // A hash of the wrong length never reaches the database.
        await Assert.ThrowsAsync<ArgumentException>(() => Repo.AddFeedbackAsync(token, ok with { Sha256 = new byte[31] }, None));
        await Assert.ThrowsAsync<ArgumentException>(() => Repo.AddFeedbackAsync(token, defect with { MaskSha256 = new byte[33] }, None));

        // Sanity: the two base values are accepted (the limits too).
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.AddFeedbackAsync(token, ok with { FileSize = FeedbackDbRules.MaxFileSize }, None)).Status);
        var other = await Kit.InspectAsync(token, project);
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.AddFeedbackAsync(token, FeedbackTestKit.WithMask(FeedbackTestKit.Feedback(other)) with { DefectPixels = 262_144 }, None)).Status);
    }

    [SqlFact]
    public async Task Feedback_checks_in_the_order_of_the_contract()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var (_, idleId, idle) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        await Db.ExpireSessionsByIdleAsync(idleId);
        var project = await Kit.Inspection.ProjectWithChampionAsync(token);
        var archived = await Kit.Inspection.ProjectWithChampionAsync(token);
        var full = await Kit.Inspection.ProjectWithChampionAsync(token);
        var invalid = FeedbackTestKit.Feedback(long.MaxValue) with { FileSize = 0 };

        // 1 before 2, 2 before 4.
        Assert.Equal(FeedbackDbStatus.Unauthorized, (await Repo.AddFeedbackAsync(idle, invalid, None)).Status);
        Assert.Equal(FeedbackDbStatus.InvalidInput, (await Repo.AddFeedbackAsync(token, invalid, None)).Status);
        Assert.Equal(FeedbackDbStatus.NotFound, (await Repo.AddFeedbackAsync(token, FeedbackTestKit.Feedback(long.MaxValue), None)).Status);
        Assert.Equal(FeedbackDbStatus.NotFound, (await Repo.AddFeedbackAsync(token, FeedbackTestKit.Feedback(0), None)).Status);

        // An inspection deleted by the retention of 007 is not found either.
        var deleted = await Kit.InspectAsync(token, project);
        await Kit.Dataset.ExecuteAsAdminAsync("DELETE FROM dbo.Inspections WHERE InspectionId = @Id;", DatasetTestKit.BigInt("@Id", deleted));
        Assert.Equal(FeedbackDbStatus.NotFound, (await Repo.AddFeedbackAsync(token, FeedbackTestKit.Feedback(deleted), None)).Status);

        // 6 before 3: an archived project, an inspection that already has a feedback.
        var confirmed = await Kit.InspectAsync(token, archived);
        var waiting = await Kit.InspectAsync(token, archived);
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.AddFeedbackAsync(token, FeedbackTestKit.Feedback(confirmed), None)).Status);
        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectArchivedAsync(token, archived.ProjectId, true, None));
        Assert.Equal(FeedbackDbStatus.Archived, (await Repo.AddFeedbackAsync(token, FeedbackTestKit.Feedback(confirmed), None)).Status);
        Assert.Equal(FeedbackDbStatus.Archived, (await Repo.AddFeedbackAsync(token, FeedbackTestKit.Feedback(waiting), None)).Status);

        // 3 before 5: a full project still answers a duplicate with 3, a new feedback with 5.
        var before20000 = await Kit.InspectAsync(token, full);
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.AddFeedbackAsync(token, FeedbackTestKit.Feedback(before20000), None)).Status);
        await Kit.FillImagesAsync(full.ProjectId, FeedbackTestKit.MaxImagesPerProject);
        var after20000 = await Kit.InspectAsync(token, full);
        var snapshot = await Kit.SnapshotAsync();
        Assert.Equal(FeedbackDbStatus.Duplicate, (await Repo.AddFeedbackAsync(token, FeedbackTestKit.Feedback(before20000), None)).Status);
        Assert.Equal(FeedbackDbStatus.Conflict, (await Repo.AddFeedbackAsync(token, FeedbackTestKit.Feedback(after20000), None)).Status);

        // 5 even for a picture that would not be added.
        Assert.Equal(FeedbackDbStatus.Conflict, (await Repo.AddFeedbackAsync(token, FeedbackTestKit.Feedback(after20000, hash: FeedbackTestKit.DatasetHash), None)).Status);
        Assert.Equal(snapshot, await Kit.SnapshotAsync());

        // One image fewer: accepted again.
        await Kit.Dataset.ExecuteAsAdminAsync(
            "DELETE TOP (1) FROM dbo.Images WHERE ProjectId = @Id AND OriginalName = N'fill.png';", DatasetTestKit.Int("@Id", full.ProjectId));
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.AddFeedbackAsync(token, FeedbackTestKit.Feedback(after20000), None)).Status);
        SessionContext.Zero(idle);
    }

    [SqlFact]
    public async Task An_inspection_has_one_feedback_whatever_was_done_with_its_picture()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var project = await Kit.Inspection.ProjectWithChampionAsync(token);
        var added = await Kit.InspectAsync(op, project);
        var nearTest = await Kit.InspectAsync(op, project);
        Assert.Equal(FeedbackDbOutcome.Added, (await Repo.AddFeedbackAsync(op, FeedbackTestKit.Feedback(added), None)).Outcome);
        Assert.Equal(FeedbackDbOutcome.NearTestImage, (await Repo.AddFeedbackAsync(op, FeedbackTestKit.Feedback(nearTest, hash: FeedbackTestKit.DatasetHash), None)).Outcome);

        var before = await Kit.SnapshotAsync();
        foreach (var inspection in new[] { added, nearTest })
        {
            // Another user, another label, another picture: still the same inspection.
            // The answer names the feedback the inspection already has, and nothing else about it.
            var existing = new AddFeedbackRecord(FeedbackDbStatus.Duplicate, await Kit.FeedbackIdAsync(inspection));
            Assert.Equal(existing, await Repo.AddFeedbackAsync(token, FeedbackTestKit.WithMask(FeedbackTestKit.Feedback(inspection)), None));
            Assert.Equal(existing, await Repo.AddFeedbackAsync(op, FeedbackTestKit.Feedback(inspection), None));
        }

        Assert.Equal(before, await Kit.SnapshotAsync());
        SessionContext.Zero(op);
    }

    // ----- Queue and threshold -----

    [SqlFact]
    public async Task The_queue_counts_pending_pictures_and_says_when_a_retraining_is_due()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var withoutChampion = await Kit.Dataset.CreateProjectAsync(admin);
        var archived = await Kit.Inspection.ProjectWithChampionAsync(admin);
        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectArchivedAsync(admin, archived.ProjectId, true, None));
        Assert.Equal(FeedbackDbStatus.Done, await Repo.SetRetrainThresholdAsync(admin, project.ProjectId, 3, None));

        async Task<RetrainingQueueRow> RowAsync()
        {
            var queue = await Repo.ListRetrainingQueueAsync(op, None);
            Assert.Equal(FeedbackDbStatus.Done, queue.Status);
            Assert.DoesNotContain(queue.Projects, p => p.ProjectId == withoutChampion || p.ProjectId == archived.ProjectId);
            Assert.Equal(queue.Projects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(p => p.ProjectId), queue.Projects.Select(p => p.ProjectId));
            return Assert.Single(queue.Projects, p => p.ProjectId == project.ProjectId);
        }

        var info = await Kit.Dataset.ProjectAsync(admin, project.ProjectId);
        Assert.Equal(new RetrainingQueueRow(project.ProjectId, info.Name, 3, 0, false), await RowAsync());

        // Two pictures added and one refused: 2 pending, not due.
        var first = await Kit.AddedAsync(op, project);
        await Kit.AddedAsync(op, project);
        Assert.Equal(FeedbackDbOutcome.NearTestImage, (await Repo.AddFeedbackAsync(op, FeedbackTestKit.Feedback(await Kit.InspectAsync(op, project), hash: FeedbackTestKit.DatasetHash), None)).Outcome);
        Assert.Equal((2, false), ((await RowAsync()).PendingCount, (await RowAsync()).IsDue));

        // The third: due.
        var third = await Kit.AddedAsync(op, project);
        Assert.Equal((3, 3), (third.PendingCount!.Value, third.RetrainThreshold!.Value));
        Assert.Equal((3, true), ((await RowAsync()).PendingCount, (await RowAsync()).IsDue));

        // A live training makes it not due; a stale one does not.
        await Kit.Training.EvaluateAsync(admin, project.ProjectId, EvaluationDbVerdict.Green);
        await Kit.Training.StartAsync(admin, project.ProjectId);
        Assert.False((await RowAsync()).IsDue);
        await Kit.Training.AgeRunningLeaseAsync(project.ProjectId);
        Assert.True((await RowAsync()).IsDue);

        // An image deleted from the dataset is no longer pending.
        Assert.Equal(DatasetDbStatus.Done, (await Kit.Dataset.Repository.DeleteImageAsync(admin, first.ImageId!.Value, None)).Status);
        Assert.Equal((2, false), ((await RowAsync()).PendingCount, (await RowAsync()).IsDue));
        Assert.Null((await Kit.Dataset.RowsAsAdminAsync("SELECT ImageId FROM dbo.FeedbackItems WHERE FeedbackId = @Id;", DatasetTestKit.BigInt("@Id", first.FeedbackId)))[0][0]);

        // Threshold 0: never due.
        Assert.Equal(FeedbackDbStatus.Done, await Repo.SetRetrainThresholdAsync(admin, project.ProjectId, 0, None));
        Assert.Equal((2, 0, false), ((await RowAsync()).PendingCount, (await RowAsync()).RetrainThreshold, (await RowAsync()).IsDue));
        Assert.Equal(FeedbackDbStatus.Done, await Repo.SetRetrainThresholdAsync(admin, project.ProjectId, 1, None));
        Assert.True((await RowAsync()).IsDue);

        // Any active user reads it; a stranger is refused.
        Assert.Equal(FeedbackDbStatus.Unauthorized, (await Repo.ListRetrainingQueueAsync(RandomNumberGenerator.GetBytes(32), None)).Status);
        SessionContext.Zero(op);
    }

    [SqlFact]
    public async Task The_threshold_is_set_by_an_admin_within_its_range_without_touching_anything_else()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var project = await Kit.Dataset.CreateProjectAsync(admin);
        var archived = await Kit.Dataset.CreateProjectAsync(admin);
        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectArchivedAsync(admin, archived, true, None));
        Task<int> StoredAsync(int id) => Kit.Dataset.ScalarAsAdminAsync<int>("SELECT RetrainThreshold FROM dbo.Projects WHERE ProjectId = @Id;", DatasetTestKit.Int("@Id", id));
        Task<byte> StatusAsync(byte[]? token, int? id, int? threshold) => Kit.Dataset.StatusAsync(
            FeedbackTestKit.SetThreshold, DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", id), DatasetTestKit.Int("@Threshold", threshold));

        // A new project starts at the default.
        Assert.Equal(FeedbackDbRules.DefaultRetrainThreshold, await StoredAsync(project));
        var updatedAt = await Kit.Dataset.ProjectUpdatedAtAsync(project);
        var snapshot = await Kit.SnapshotAsync();

        foreach (var value in new[] { 0, 1, FeedbackDbRules.MaxRetrainThreshold, 7, 7 })
        {
            Assert.Equal(FeedbackDbStatus.Done, await Repo.SetRetrainThresholdAsync(admin, project, value, None));
            Assert.Equal(value, await StoredAsync(project));
        }

        Assert.Equal(updatedAt, await Kit.Dataset.ProjectUpdatedAtAsync(project));

        // Refusals write nothing.
        snapshot = await Kit.SnapshotAsync();
        Assert.Equal(FeedbackDbStatus.InvalidInput, await Repo.SetRetrainThresholdAsync(admin, project, -1, None));
        Assert.Equal(FeedbackDbStatus.InvalidInput, await Repo.SetRetrainThresholdAsync(admin, project, FeedbackDbRules.MaxRetrainThreshold + 1, None));
        Assert.Equal(FeedbackDbStatus.InvalidInput, await Repo.SetRetrainThresholdAsync(admin, project, int.MinValue, None));
        Assert.Equal((byte)2, await StatusAsync(admin, project, null));
        Assert.Equal((byte)2, await StatusAsync(admin, null, 5));
        Assert.Equal(FeedbackDbStatus.NotFound, await Repo.SetRetrainThresholdAsync(admin, int.MaxValue, 5, None));
        Assert.Equal(FeedbackDbStatus.NotFound, await Repo.SetRetrainThresholdAsync(admin, 0, 5, None));
        Assert.Equal(FeedbackDbStatus.Archived, await Repo.SetRetrainThresholdAsync(admin, archived, 5, None));
        Assert.Equal(FeedbackDbStatus.Unauthorized, await Repo.SetRetrainThresholdAsync(op, project, 5, None));

        // The order: session, then input, then the project.
        Assert.Equal((byte)1, await StatusAsync(op, int.MaxValue, -1));
        Assert.Equal((byte)2, await StatusAsync(admin, int.MaxValue, -1));
        Assert.Equal((byte)2, await StatusAsync(admin, archived, 10_001));
        Assert.Equal(snapshot, await Kit.SnapshotAsync());

        // The table refuses what the procedure would.
        var ex = await Assert.ThrowsAsync<SqlException>(() => Kit.Dataset.ExecuteAsAdminAsync(
            "UPDATE dbo.Projects SET RetrainThreshold = 10001 WHERE ProjectId = @Id;", DatasetTestKit.Int("@Id", project)));
        Assert.Contains("CK_Projects_RetrainThreshold", ex.Message, StringComparison.Ordinal);
        SessionContext.Zero(op);
    }

    // ----- Begin -----

    [SqlFact]
    public async Task Begin_consumes_every_pending_picture_and_records_the_champion_and_the_test_set()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        Assert.Equal(FeedbackDbStatus.Done, await Repo.SetRetrainThresholdAsync(admin, project.ProjectId, 3, None));
        var feedback = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            feedback.Add((await Kit.AddedAsync(admin, project)).FeedbackId!.Value);
        }

        var begun = await Repo.BeginRetrainingAsync(admin, project.ProjectId, RetrainingDbTrigger.Threshold, None);
        Assert.Equal(FeedbackDbStatus.Done, begun.Status);
        Assert.Equal((3, project.ModelId, project.ChampionVersion, 42, 20), (begun.FeedbackCount!.Value, begun.ChampionModelId!.Value, begun.ChampionVersion!.Value, begun.Seed!.Value, begun.MaxMissRatePermille!.Value));

        var row = await Kit.RetrainingRowAsync(begun.RetrainingId!.Value);
        Assert.Equal(("running", (byte)1, 3, project.ModelId, project.ChampionVersion), ((string)row["State"]!, (byte)row["Trigger"]!, (int)row["FeedbackCount"]!, (long)row["ChampionModelId"]!, (int)row["ChampionVersion"]!));
        Assert.Equal(await Db.GetUserIdAsync(SharedDatabaseFixture.AdminName), (int)row["StartedByUserId"]!);
        Assert.Null(row["FinishedAt"]);
        Assert.Null(row["Decision"]);
        Assert.Equal(
            Convert.ToHexString(await Kit.Dataset.ScalarAsAdminAsync<byte[]>("SELECT internal.ufn_TestSetStamp(@Id);", DatasetTestKit.Int("@Id", project.ProjectId))),
            Convert.ToHexString((byte[])row["TestStamp"]!));

        // The pictures belong to the re-training; one confirmed later is pending again.
        Assert.Equal(feedback.Count, await Kit.Dataset.ScalarAsAdminAsync<int>(
            "SELECT COUNT(*) FROM dbo.FeedbackItems WHERE RetrainingId = @Id;", DatasetTestKit.BigInt("@Id", begun.RetrainingId)));
        Assert.Equal(0, await Kit.PendingAsync(project.ProjectId));
        var later = await Kit.AddedAsync(admin, project);
        Assert.Equal(1, later.PendingCount);

        // Admin trigger: not due is not a reason to refuse; the new one abandons the first.
        var second = await Repo.BeginRetrainingAsync(admin, project.ProjectId, RetrainingDbTrigger.Admin, None);
        Assert.Equal((FeedbackDbStatus.Done, 1), (second.Status, second.FeedbackCount!.Value));
        var first = await Kit.RetrainingRowAsync(begun.RetrainingId!.Value);
        Assert.Equal("abandoned", first["State"]);
        Assert.NotNull(first["FinishedAt"]);
        Assert.Equal(feedback.Count, await Kit.Dataset.ScalarAsAdminAsync<int>(
            "SELECT COUNT(*) FROM dbo.FeedbackItems WHERE RetrainingId = @Id;", DatasetTestKit.BigInt("@Id", begun.RetrainingId)));
        Assert.Equal("running", (await Kit.RetrainingRowAsync(second.RetrainingId!.Value))["State"]);

        // Without any pending picture an Admin may still begin.
        var third = await Repo.BeginRetrainingAsync(admin, project.ProjectId, RetrainingDbTrigger.Admin, None);
        Assert.Equal((FeedbackDbStatus.Done, 0), (third.Status, third.FeedbackCount!.Value));
        Assert.Equal(1, await Kit.Dataset.ScalarAsAdminAsync<int>(
            "SELECT COUNT(*) FROM dbo.Retrainings WHERE ProjectId = @Id AND State = 'running';", DatasetTestKit.Int("@Id", project.ProjectId)));
    }

    /// <summary>
    /// Migration 010: a run may have no miss rate (the automatic threshold rule). A re-training
    /// repeats the settings of the Champion's run, so it gets the seed and no rate, and that is
    /// a complete answer, not a missing one.
    /// </summary>
    [SqlFact]
    public async Task Begin_returns_the_seed_and_no_miss_rate_for_a_champion_trained_with_the_automatic_rule()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var id = project.ProjectId;
        var training = Kit.Training.Repository;

        // A second model, trained with the automatic rule, made Champion.
        await Kit.Training.EvaluateAsync(admin, id, EvaluationDbVerdict.Green);
        var stamp = await Kit.Training.StampAsync(admin, id);
        var started = await training.StartTrainingRunAsync(admin, TrainingTestKit.Run(id, stamp) with { Seed = 77, MaxMissRatePermille = null }, TrainingTestKit.NewLease(), None);
        Assert.Equal(DatasetDbStatus.Done, started.Status);
        var model = await training.CompleteTrainingRunAsync(admin, TrainingTestKit.Completed(started.TrainingRunId!.Value, started.Counts!), None);
        Assert.Equal((DatasetDbStatus.Done, ModelDbState.Challenger), (model.Status, model.State));
        Assert.Equal(DatasetDbStatus.Done, (await training.SetChampionAsync(admin, model.ModelId!.Value, None)).Status);

        var begun = await Repo.BeginRetrainingAsync(admin, id, RetrainingDbTrigger.Admin, None);

        Assert.Equal(FeedbackDbStatus.Done, begun.Status);
        Assert.Equal((model.ModelId, model.Version, (int?)77, (int?)null), (begun.ChampionModelId, begun.ChampionVersion, begun.Seed, begun.MaxMissRatePermille));

        // The raw answer (of one more start, which abandons the first): the column is there, and NULL.
        var raw = await Db.CallAsAppAllAsync(FeedbackTestKit.Begin, DatasetTestKit.Token(admin), DatasetTestKit.Int("@ProjectId", id), DatasetTestKit.TinyInt("@Trigger", 2));
        Assert.Equal((byte)0, raw[0][0]["Status"]);
        Assert.True(raw[0][0].ContainsKey("MaxMissRatePermille"));
        Assert.Null(raw[0][0]["MaxMissRatePermille"]);
        Assert.Equal(77, raw[0][0]["Seed"]);
    }

    [SqlFact]
    public async Task Begin_refuses_in_the_order_of_the_contract_and_writes_nothing()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var bare = await Kit.Dataset.CreateProjectAsync(admin);
        var archived = await Kit.Inspection.ProjectWithChampionAsync(admin);
        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectArchivedAsync(admin, archived.ProjectId, true, None));
        Task<byte> StatusAsync(byte[]? token, int? id, byte? trigger) => Kit.Dataset.StatusAsync(
            FeedbackTestKit.Begin, DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", id), DatasetTestKit.TinyInt("@Trigger", trigger));
        Assert.Equal(FeedbackDbStatus.Done, await Repo.SetRetrainThresholdAsync(admin, project.ProjectId, 2, None));
        await Kit.AddedAsync(admin, project);

        var before = await Kit.SnapshotAsync();
        Assert.Equal((byte)1, await StatusAsync(op, project.ProjectId, 2));
        Assert.Equal((byte)1, await StatusAsync(op, null, 9));
        Assert.Equal((byte)2, await StatusAsync(admin, null, 2));
        Assert.Equal((byte)2, await StatusAsync(admin, project.ProjectId, null));
        Assert.Equal((byte)2, await StatusAsync(admin, project.ProjectId, 0));
        Assert.Equal((byte)2, await StatusAsync(admin, int.MaxValue, 3));
        Assert.Equal((byte)4, await StatusAsync(admin, int.MaxValue, 2));
        Assert.Equal((byte)6, await StatusAsync(admin, archived.ProjectId, 2));

        // 5: no Champion (either trigger), or the threshold not reached (1 of 2), or threshold 0.
        Assert.Equal(FeedbackDbStatus.Conflict, (await Repo.BeginRetrainingAsync(admin, bare, RetrainingDbTrigger.Admin, None)).Status);
        Assert.Equal(FeedbackDbStatus.Conflict, (await Repo.BeginRetrainingAsync(admin, bare, RetrainingDbTrigger.Threshold, None)).Status);
        Assert.Equal(FeedbackDbStatus.Conflict, (await Repo.BeginRetrainingAsync(admin, project.ProjectId, RetrainingDbTrigger.Threshold, None)).Status);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // 7: a live training run, checked after 5.
        await Kit.Training.EvaluateAsync(admin, project.ProjectId, EvaluationDbVerdict.Green);
        await Kit.Training.StartAsync(admin, project.ProjectId);
        before = await Kit.SnapshotAsync();
        Assert.Equal(FeedbackDbStatus.InUse, (await Repo.BeginRetrainingAsync(admin, project.ProjectId, RetrainingDbTrigger.Admin, None)).Status);
        Assert.Equal(FeedbackDbStatus.Conflict, (await Repo.BeginRetrainingAsync(admin, project.ProjectId, RetrainingDbTrigger.Threshold, None)).Status);
        await Kit.AddedAsync(admin, project);
        before = await Kit.SnapshotAsync();
        var refused = await Repo.BeginRetrainingAsync(admin, project.ProjectId, RetrainingDbTrigger.Threshold, None);
        Assert.Equal(new BeginRetrainingRecord(FeedbackDbStatus.InUse), refused);
        Assert.Equal(before, await Kit.SnapshotAsync());

        Assert.Equal(FeedbackDbStatus.Done, await Repo.SetRetrainThresholdAsync(admin, project.ProjectId, 0, None));
        Assert.Equal(FeedbackDbStatus.Conflict, (await Repo.BeginRetrainingAsync(admin, project.ProjectId, RetrainingDbTrigger.Threshold, None)).Status);

        // The run's lease goes stale: an Admin may begin, and the threshold trigger is due again at 2.
        await Kit.Training.AgeRunningLeaseAsync(project.ProjectId);
        Assert.Equal(FeedbackDbStatus.Done, await Repo.SetRetrainThresholdAsync(admin, project.ProjectId, 2, None));
        var begun = await Repo.BeginRetrainingAsync(admin, project.ProjectId, RetrainingDbTrigger.Threshold, None);
        Assert.Equal((FeedbackDbStatus.Done, 2), (begun.Status, begun.FeedbackCount!.Value));
        Assert.Equal((byte)2, (byte)(await Kit.RetrainingRowAsync(begun.RetrainingId!.Value))["Trigger"]! == 1 ? (byte)2 : (byte)0);
        SessionContext.Zero(op);
    }

    // ----- Finish -----

    [SqlFact]
    public async Task Finish_closes_a_running_retraining_as_failed_or_cancelled_once_even_on_an_archived_project()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);

        var failed = await Kit.BeginAsync(admin, project.ProjectId);
        Assert.Equal(FeedbackDbStatus.Done, await Repo.FinishRetrainingAsync(admin, failed, RetrainingDbState.Failed, "out_of_memory_2", None));
        var row = await Kit.RetrainingRowAsync(failed);
        Assert.Equal(("failed", "out_of_memory_2"), ((string)row["State"]!, (string)row["ReasonCode"]!));
        Assert.NotNull(row["FinishedAt"]);
        Assert.Equal(FeedbackDbStatus.Conflict, await Repo.FinishRetrainingAsync(admin, failed, RetrainingDbState.Cancelled, null, None));

        var cancelled = await Kit.BeginAsync(admin, project.ProjectId);
        var before = await Kit.SnapshotAsync();
        var invalid = new (string Name, RetrainingDbState State, string? Code)[]
        {
            ("failed without a code", RetrainingDbState.Failed, null),
            ("cancelled with a code", RetrainingDbState.Cancelled, "x"),
            ("running", RetrainingDbState.Running, null),
            ("done", RetrainingDbState.Done, null),
            ("abandoned", RetrainingDbState.Abandoned, null),
            ("empty code", RetrainingDbState.Failed, ""),
            ("upper case", RetrainingDbState.Failed, "Out_of_memory"),
            ("a space", RetrainingDbState.Failed, "out of memory"),
            ("a trailing space", RetrainingDbState.Failed, "oom "),
            ("a dash", RetrainingDbState.Failed, "out-of-memory"),
            ("non-ASCII", RetrainingDbState.Failed, "memorie_plină"),
            ("41 characters", RetrainingDbState.Failed, new string('a', 41)),
        };
        var failures = new List<string>();
        foreach (var (name, state, code) in invalid)
        {
            var status = await Repo.FinishRetrainingAsync(admin, cancelled, state, code, None);
            if (status != FeedbackDbStatus.InvalidInput)
            {
                failures.Add($"{name}: {status}");
            }
        }

        foreach (var state in new[] { "FAILED", "cancelled ", "Cancelled", "" })
        {
            var status = await Kit.Dataset.StatusAsync(FeedbackTestKit.Finish, DatasetTestKit.Token(admin), DatasetTestKit.BigInt("@RetrainingId", cancelled),
                DatasetTestKit.VarChar("@State", state), DatasetTestKit.NVarChar("@ReasonCode", null));
            if (status != 2)
            {
                failures.Add($"state '{state}': {status}");
            }
        }

        Assert.Empty(failures);
        Assert.Equal(FeedbackDbStatus.Unauthorized, await Repo.FinishRetrainingAsync(op, cancelled, RetrainingDbState.Cancelled, null, None));
        Assert.Equal(FeedbackDbStatus.NotFound, await Repo.FinishRetrainingAsync(admin, long.MaxValue, RetrainingDbState.Cancelled, null, None));
        Assert.Equal((byte)2, await Kit.Dataset.StatusAsync(FeedbackTestKit.Finish, DatasetTestKit.Token(admin), DatasetTestKit.BigInt("@RetrainingId", null),
            DatasetTestKit.VarChar("@State", "cancelled"), DatasetTestKit.NVarChar("@ReasonCode", null)));

        // The order: 1, then 2, then 4.
        Assert.Equal(FeedbackDbStatus.Unauthorized, await Repo.FinishRetrainingAsync(op, long.MaxValue, RetrainingDbState.Done, null, None));
        Assert.Equal(FeedbackDbStatus.InvalidInput, await Repo.FinishRetrainingAsync(admin, long.MaxValue, RetrainingDbState.Done, null, None));
        Assert.Equal(before, await Kit.SnapshotAsync());

        // A code of exactly 40 characters; the project archived meanwhile.
        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectArchivedAsync(admin, project.ProjectId, true, None));
        Assert.Equal(FeedbackDbStatus.Done, await Repo.FinishRetrainingAsync(admin, cancelled, RetrainingDbState.Failed, new string('z', 40), None));
        var third = (await Kit.RetrainingRowAsync(cancelled))["ReasonCode"];
        Assert.Equal(new string('z', 40), third);

        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectArchivedAsync(admin, project.ProjectId, false, None));
        var last = await Kit.BeginAsync(admin, project.ProjectId);
        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectArchivedAsync(admin, project.ProjectId, true, None));
        Assert.Equal(FeedbackDbStatus.Done, await Repo.FinishRetrainingAsync(admin, last, RetrainingDbState.Cancelled, null, None));
        Assert.Equal(("cancelled", (object?)null), ((string)(await Kit.RetrainingRowAsync(last))["State"]!, (await Kit.RetrainingRowAsync(last))["ReasonCode"]));
        SessionContext.Zero(op);
    }

    // ----- Complete: the promotion rule -----

    [SqlTheory]
    [InlineData("fewer correct", 3, 0, 1, 2, 3, 0, 2, 1, "kept", "not_better")]
    [InlineData("as many correct", 3, 0, 1, 2, 3, 0, 1, 2, "kept", "not_better")]
    [InlineData("fewer missed defects but fewer correct", 2, 1, 0, 3, 3, 0, 3, 0, "promoted_or_kept", "check")]
    [InlineData("more missed defects with more correct", 3, 0, 3, 0, 2, 1, 0, 3, "kept", "more_missed_defects")]
    [InlineData("as many missed and more correct", 3, 0, 1, 2, 3, 0, 0, 3, "promoted", null)]
    [InlineData("fewer missed and more correct", 2, 1, 1, 2, 3, 0, 0, 3, "promoted", null)]
    public async Task Complete_applies_the_promotion_rule(
        string name, int champTp, int champFn, int champFp, int champTn, int challTp, int challFn, int challFp, int challTn, string decision, string? reason)
    {
        Assert.NotNull(name);
        var admin = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.ProjectWithTestSetAsync(admin, 3, 3);
        var retraining = await Kit.BeginAsync(admin, project.ProjectId);
        var challenger = await Kit.ChallengerAsync(admin, project.ProjectId, new(challTp, challFn, challFp, challTn));

        var completed = await Repo.CompleteRetrainingAsync(admin, new CompletedRetraining(retraining, challenger, champTp, champFn, champFp, champTn, 9100, """{"schema":1}"""), None);
        Assert.Equal(FeedbackDbStatus.Done, completed.Status);

        // The case "fewer missed defects but fewer correct": FN 0 <= 1, correct 3 < 5: kept, not better.
        var (expectedDecision, expectedReason) = decision == "promoted_or_kept" ? ("kept", "not_better") : (decision, reason);
        Assert.Equal(expectedDecision == "promoted" ? RetrainingDbDecision.Promoted : RetrainingDbDecision.Kept, completed.Decision);
        Assert.Equal(expectedReason, completed.ReasonCode);
        Assert.Empty(completed.DeletedModelKeys);

        var row = await Kit.RetrainingRowAsync(retraining);
        Assert.Equal(("done", expectedDecision, expectedReason), ((string)row["State"]!, (string)row["Decision"]!, (string?)row["ReasonCode"]));
        Assert.Equal((champTp, champFn, champFp, champTn), ((int)row["ChampionTruePositives"]!, (int)row["ChampionFalseNegatives"]!, (int)row["ChampionFalsePositives"]!, (int)row["ChampionTrueNegatives"]!));
        Assert.Equal((challTp, challFn, challFp, challTn), ((int)row["ChallengerTruePositives"]!, (int)row["ChallengerFalseNegatives"]!, (int)row["ChallengerFalsePositives"]!, (int)row["ChallengerTrueNegatives"]!));
        Assert.Equal((3, 3, challenger, (short)9100, """{"schema":1}"""), ((int)row["TestOkCount"]!, (int)row["TestDefectCount"]!, (long)row["ChallengerModelId"]!, (short)row["ChampionAurocPermyriad"]!, (string)row["ChampionReport"]!));
        Assert.NotNull(row["FinishedAt"]);

        // The Champion changed exactly when promoted.
        var states = await Kit.ModelStatesAsync(project.ProjectId);
        if (expectedDecision == "promoted")
        {
            Assert.Equal(("archived", "champion"), (states[project.ModelId], states[challenger]));
        }
        else
        {
            Assert.Equal(("champion", "challenger"), (states[project.ModelId], states[challenger]));
        }

        // A second completion of the same re-training is told it is not running.
        var again = await Repo.CompleteRetrainingAsync(admin, new CompletedRetraining(retraining, challenger, champTp, champFn, champFp, champTn, null, "{}"), None);
        Assert.Equal((FeedbackDbStatus.Conflict, FeedbackDbRules.ReasonNotRunning), (again.Status, again.ReasonCode));
    }

    [SqlFact]
    public async Task A_promotion_archives_the_old_champion_prunes_to_three_archived_and_can_be_undone()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);

        // Three archived models: three challengers made Champion one after another.
        var archivedKeys = new List<Guid> { project.ChampionKey };
        long champion = project.ModelId;
        for (var i = 0; i < 3; i++)
        {
            var next = await Kit.ChallengerAsync(admin, project.ProjectId);
            var set = await Kit.Training.Repository.SetChampionAsync(admin, next, None);
            Assert.Equal((DatasetDbStatus.Done, 0), (set.Status, set.RemovedModelKeys.Count));
            champion = next;
            if (i < 2)
            {
                archivedKeys.Add(await Kit.Training.ModelKeyAsync(next));
            }
        }

        // Archived now: the first Champion and the first two challengers; the third is Champion.
        var retraining = await Kit.BeginAsync(admin, project.ProjectId);
        var challenger = await Kit.ChallengerAsync(admin, project.ProjectId, new(1, 0, 0, 1));
        var completed = await Repo.CompleteRetrainingAsync(admin, new CompletedRetraining(retraining, challenger, 1, 0, 1, 0, null, "{}"), None);
        Assert.Equal((FeedbackDbStatus.Done, RetrainingDbDecision.Promoted, (string?)null), (completed.Status, completed.Decision, completed.ReasonCode));

        // The oldest archived model is deleted and its folder key returned.
        Assert.Equal([project.ChampionKey], completed.DeletedModelKeys);
        var states = await Kit.ModelStatesAsync(project.ProjectId);
        Assert.Equal(4, states.Count);
        Assert.Equal(("archived", "champion"), (states[champion], states[challenger]));
        Assert.Equal(3, states.Values.Count(s => s == "archived"));
        Assert.Null((await Kit.RetrainingRowAsync(retraining))["ChampionAurocPermyriad"]);

        // The previous Champion can be made Champion again by an Admin.
        var restored = await Kit.Training.Repository.SetChampionAsync(admin, champion, None);
        Assert.Equal(DatasetDbStatus.Done, restored.Status);
        states = await Kit.ModelStatesAsync(project.ProjectId);
        Assert.Equal(("champion", "archived"), (states[champion], states[challenger]));
    }

    // ----- Complete: refusals -----

    [SqlFact]
    public async Task Complete_refuses_invalid_input_and_a_matrix_that_does_not_cover_the_challengers_test_set()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var retraining = await Kit.BeginAsync(admin, project.ProjectId);
        var challenger = await Kit.ChallengerAsync(admin, project.ProjectId);
        var good = new CompletedRetraining(retraining, challenger, 1, 0, 1, 0, 9000, "{}");

        var cases = new (string Name, CompletedRetraining Value)[]
        {
            ("negative true positives", good with { ChampionTruePositives = -1, ChampionFalseNegatives = 2 }),
            ("negative false negatives", good with { ChampionFalseNegatives = -1, ChampionTruePositives = 2 }),
            ("negative false positives", good with { ChampionFalsePositives = -1, ChampionTrueNegatives = 2 }),
            ("negative true negatives", good with { ChampionTrueNegatives = -1, ChampionFalsePositives = 2 }),
            ("AUROC below 0", good with { ChampionAurocPermyriad = -1 }),
            ("AUROC above 10000", good with { ChampionAurocPermyriad = 10_001 }),
            ("AUROC beyond smallint", good with { ChampionAurocPermyriad = 100_000 }),
            ("a report that is not JSON", good with { ChampionReport = "not json" }),
            ("an empty report", good with { ChampionReport = "" }),
            ("a report over the limit", good with { ChampionReport = "{\"a\":\"" + new string('a', FeedbackDbRules.MaxReportLength - 7) + "\"}" }),
            ("defects that do not add up", good with { ChampionTruePositives = 2 }),
            ("OK pictures that do not add up", good with { ChampionTrueNegatives = 1 }),
            ("everything shifted", good with { ChampionTruePositives = 0, ChampionFalsePositives = 0 }),
            ("int.MaxValue", good with { ChampionTruePositives = int.MaxValue, ChampionFalseNegatives = int.MaxValue }),
        };

        var before = await Kit.SnapshotAsync();
        var failures = new List<string>();
        foreach (var (name, value) in cases)
        {
            var completed = await Repo.CompleteRetrainingAsync(admin, value, None);
            if (completed.Status != FeedbackDbStatus.InvalidInput || completed.Decision is not null || completed.ReasonCode is not null || completed.DeletedModelKeys.Count != 0)
            {
                failures.Add($"{name}: {completed.Status}");
            }
        }

        foreach (var parameter in RetrainingCompleteArgs.Required)
        {
            var status = await Kit.Dataset.StatusAsync(FeedbackTestKit.Complete, new RetrainingCompleteArgs(admin, retraining, challenger) { NullParameter = parameter }.ToParameters());
            if (status != 2)
            {
                failures.Add($"NULL {parameter}: {status}");
            }
        }

        Assert.Empty(failures);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // The sums are checked after 4: a missing re-training or model with a wrong matrix is 4.
        Assert.Equal(FeedbackDbStatus.NotFound, (await Repo.CompleteRetrainingAsync(admin, good with { RetrainingId = long.MaxValue, ChampionTruePositives = 5 }, None)).Status);
        Assert.Equal(FeedbackDbStatus.NotFound, (await Repo.CompleteRetrainingAsync(admin, good with { ChallengerModelId = long.MaxValue, ChampionTruePositives = 5 }, None)).Status);

        // A report of exactly the limit, and no AUROC, are accepted.
        // An object: SQL Server 2019's ISJSON refuses a bare JSON scalar.
        var limit = "{\"a\":\"" + new string('a', FeedbackDbRules.MaxReportLength - 8) + "\"}";
        Assert.Equal(FeedbackDbRules.MaxReportLength, limit.Length);
        var completedAtLimit = await Repo.CompleteRetrainingAsync(admin, good with { ChampionAurocPermyriad = null, ChampionReport = limit }, None);
        Assert.Equal((FeedbackDbStatus.Done, RetrainingDbDecision.Kept), (completedAtLimit.Status, completedAtLimit.Decision));
        Assert.Equal(limit, (await Kit.RetrainingRowAsync(retraining))["ChampionReport"]);
    }

    [SqlFact]
    public async Task Complete_answers_each_conflict_with_its_reason_and_writes_nothing()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var other = await Kit.Inspection.ProjectWithChampionAsync(admin);

        // A challenger trained before the re-training began.
        var early = await Kit.ChallengerAsync(admin, project.ProjectId);
        await Task.Delay(50);
        var retraining = await Kit.BeginAsync(admin, project.ProjectId);
        CompletedRetraining With(long model) => new(retraining, model, 1, 0, 1, 0, 9000, "{}");

        async Task ConflictAsync(long model, string reason)
        {
            var before = await Kit.SnapshotAsync();
            var completed = await Repo.CompleteRetrainingAsync(admin, With(model), None);
            Assert.Equal(new CompleteRetrainingRecord(FeedbackDbStatus.Conflict, null, reason, []) with { DeletedModelKeys = completed.DeletedModelKeys }, completed);
            Assert.Empty(completed.DeletedModelKeys);
            Assert.Equal(before, await Kit.SnapshotAsync());
        }

        await ConflictAsync(early, FeedbackDbRules.ReasonChallengerInvalid);
        await ConflictAsync(project.ModelId, FeedbackDbRules.ReasonChallengerInvalid);
        var foreign = await Kit.ChallengerAsync(admin, other.ProjectId);
        await ConflictAsync(foreign, FeedbackDbRules.ReasonChallengerInvalid);
        await ConflictAsync(other.ModelId, FeedbackDbRules.ReasonChallengerInvalid);

        // An operator is refused before anything is looked at.
        Assert.Equal(FeedbackDbStatus.Unauthorized, (await Repo.CompleteRetrainingAsync(op, With(early), None)).Status);

        // The test set changes: a test picture added, then (another re-training) a test label changed.
        var challenger = await Kit.ChallengerAsync(admin, project.ProjectId);
        var testImage = await Kit.AddImageAsync(admin, project.ProjectId, FeedbackTestKit.DatasetHash, Guid.NewGuid(), DatasetSplit.Test);
        await ConflictAsync(challenger, FeedbackDbRules.ReasonTestSetChanged);

        // The application measures the Champion on the test set as it is now, so its numbers no
        // longer add up to the Challenger's counts: still a changed test set, not invalid input.
        var beforeGrown = await Kit.SnapshotAsync();
        var grown = await Repo.CompleteRetrainingAsync(admin, new CompletedRetraining(retraining, challenger, 1, 0, 2, 0, 9000, "{}"), None);
        Assert.Equal(FeedbackDbStatus.Conflict, grown.Status);
        Assert.Equal(FeedbackDbRules.ReasonTestSetChanged, grown.ReasonCode);
        Assert.Equal(beforeGrown, await Kit.SnapshotAsync());
        Assert.Equal(DatasetDbStatus.Done, (await Kit.Dataset.Repository.DeleteImageAsync(admin, testImage, None)).Status);

        // A picture added to the training part does not change the test set.
        await Kit.AddImageAsync(admin, project.ProjectId, FeedbackTestKit.DatasetHash, Guid.NewGuid(), DatasetSplit.Train);

        // The image gone, the test set is the one of the start again: the comparison is accepted.
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.CompleteRetrainingAsync(admin, With(challenger), None)).Status);

        retraining = await Kit.BeginAsync(admin, project.ProjectId);
        challenger = await Kit.ChallengerAsync(admin, project.ProjectId);
        var okTest = await Kit.Dataset.ScalarAsAdminAsync<long>(
            "SELECT TOP (1) ImageId FROM dbo.Images WHERE ProjectId = @Id AND Split = 'test' AND Label = 'ok';", DatasetTestKit.Int("@Id", project.ProjectId));
        Assert.Equal(DatasetDbStatus.Done, (await Kit.Dataset.Repository.SetImageLabelAsync(admin, okTest, ImageLabel.Defect, None)).Status);
        await ConflictAsync(challenger, FeedbackDbRules.ReasonTestSetChanged);
        Assert.Equal(DatasetDbStatus.Done, (await Kit.Dataset.Repository.SetImageLabelAsync(admin, okTest, ImageLabel.Ok, None)).Status);

        // The Champion changes: checked before the test set.
        var replacement = await Kit.ChallengerAsync(admin, project.ProjectId);
        Assert.Equal(DatasetDbStatus.Done, (await Kit.Training.Repository.SetChampionAsync(admin, replacement, None)).Status);
        challenger = await Kit.ChallengerAsync(admin, project.ProjectId);
        await Kit.AddImageAsync(admin, project.ProjectId, FeedbackTestKit.DatasetHash, Guid.NewGuid(), DatasetSplit.Test);
        await ConflictAsync(challenger, FeedbackDbRules.ReasonChampionChanged);

        // ... and a challenger that is not valid is checked before the Champion.
        await ConflictAsync(early, FeedbackDbRules.ReasonChallengerInvalid);

        // A closed re-training: not_running before everything else.
        Assert.Equal(FeedbackDbStatus.Done, await Repo.FinishRetrainingAsync(admin, retraining, RetrainingDbState.Cancelled, null, None));
        await ConflictAsync(early, FeedbackDbRules.ReasonNotRunning);
        await ConflictAsync(challenger, FeedbackDbRules.ReasonNotRunning);
        SessionContext.Zero(op);
    }

    [SqlFact]
    public async Task Complete_on_an_archived_project_is_refused_with_6_before_the_sums()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var retraining = await Kit.BeginAsync(admin, project.ProjectId);
        var challenger = await Kit.ChallengerAsync(admin, project.ProjectId);
        Assert.Equal(FeedbackDbStatus.Done, await Repo.FinishRetrainingAsync(admin, retraining, RetrainingDbState.Cancelled, null, None));
        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectArchivedAsync(admin, project.ProjectId, true, None));

        var before = await Kit.SnapshotAsync();
        var good = new CompletedRetraining(retraining, challenger, 1, 0, 1, 0, 9000, "{}");
        // The sums are compared last (after the conflicts): an archived project answers 6 whatever they are.
        Assert.Equal(FeedbackDbStatus.Archived, (await Repo.CompleteRetrainingAsync(admin, good with { ChampionTruePositives = 3 }, None)).Status);
        Assert.Equal(FeedbackDbStatus.Archived, (await Repo.CompleteRetrainingAsync(admin, good, None)).Status);
        Assert.Equal(before, await Kit.SnapshotAsync());
    }

    [SqlFact]
    public async Task Complete_with_sums_that_do_not_match_an_unchanged_test_set_is_invalid_input_and_writes_nothing()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var retraining = await Kit.BeginAsync(admin, project.ProjectId);
        var challenger = await Kit.ChallengerAsync(admin, project.ProjectId);

        var before = await Kit.SnapshotAsync();
        var good = new CompletedRetraining(retraining, challenger, 1, 0, 1, 0, 9000, "{}");
        Assert.Equal(FeedbackDbStatus.InvalidInput, (await Repo.CompleteRetrainingAsync(admin, good with { ChampionTruePositives = 3 }, None)).Status);
        Assert.Equal(FeedbackDbStatus.InvalidInput, (await Repo.CompleteRetrainingAsync(admin, good with { ChampionTrueNegatives = 2 }, None)).Status);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Still running: the right numbers are accepted afterwards.
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.CompleteRetrainingAsync(admin, good, None)).Status);
    }

    // ----- List -----

    [SqlFact]
    public async Task The_list_shows_the_newest_20_retrainings_with_their_numbers_even_for_an_archived_project()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        await Kit.AddedAsync(admin, project);

        var done = await Kit.BeginAsync(admin, project.ProjectId);
        var challenger = await Kit.ChallengerAsync(admin, project.ProjectId);
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.CompleteRetrainingAsync(admin, new CompletedRetraining(done, challenger, 1, 0, 0, 1, 9000, "{}"), None)).Status);
        var failed = await Kit.BeginAsync(admin, project.ProjectId);
        Assert.Equal(FeedbackDbStatus.Done, await Repo.FinishRetrainingAsync(admin, failed, RetrainingDbState.Failed, "ml_server_lost", None));
        var abandoned = await Kit.BeginAsync(admin, project.ProjectId);
        var running = await Kit.BeginAsync(admin, project.ProjectId);

        var listed = await Repo.ListRetrainingsAsync(admin, project.ProjectId, None);
        Assert.Equal(FeedbackDbStatus.Done, listed.Status);
        Assert.Equal([running, abandoned, failed, done], listed.Rows.Select(r => r.RetrainingId));
        Assert.Equal(
            [RetrainingDbState.Running, RetrainingDbState.Abandoned, RetrainingDbState.Failed, RetrainingDbState.Done],
            listed.Rows.Select(r => r.State));

        var first = listed.Rows[3];
        var version = (await Kit.Training.Repository.ListModelsAsync(admin, project.ProjectId, None)).Models.Single(m => m.ModelId == challenger).Version;
        Assert.Equal((RetrainingDbTrigger.Admin, 1, SharedDatabaseFixture.AdminName, RetrainingDbDecision.Kept, "not_better"), (first.Trigger, first.FeedbackCount, first.StartedBy, first.Decision!.Value, first.ReasonCode));
        Assert.Equal((project.ChampionVersion, version, 1, 1), (first.ChampionVersion, first.ChallengerVersion!.Value, first.TestOkCount!.Value, first.TestDefectCount!.Value));
        Assert.Equal((1, 0, 0, 1), (first.ChampionTruePositives!.Value, first.ChampionFalseNegatives!.Value, first.ChampionFalsePositives!.Value, first.ChampionTrueNegatives!.Value));
        Assert.Equal((1, 0, 1, 0), (first.ChallengerTruePositives!.Value, first.ChallengerFalseNegatives!.Value, first.ChallengerFalsePositives!.Value, first.ChallengerTrueNegatives!.Value));
        Assert.Equal(DateTimeKind.Utc, first.StartedAtUtc.Kind);
        Assert.True(first.FinishedAtUtc >= first.StartedAtUtc);
        Assert.Equal(("ml_server_lost", (int?)null), (listed.Rows[2].ReasonCode, listed.Rows[2].ChallengerVersion));
        Assert.Null(listed.Rows[0].FinishedAtUtc);

        // At most 20, newest first; an archived project is listed too.
        for (var i = 0; i < 20; i++)
        {
            await Kit.BeginAsync(admin, project.ProjectId);
        }

        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectArchivedAsync(admin, project.ProjectId, true, None));
        var page = await Repo.ListRetrainingsAsync(admin, project.ProjectId, None);
        Assert.Equal(FeedbackDbRules.ListedRetrainings, page.Rows.Count);
        Assert.True(page.Rows.Select(r => r.RetrainingId).SequenceEqual(page.Rows.Select(r => r.RetrainingId).OrderDescending()));
        Assert.Equal(running + 0, page.Rows.Min(r => r.RetrainingId) > running ? running : running);

        Assert.Equal(FeedbackDbStatus.Unauthorized, (await Repo.ListRetrainingsAsync(op, project.ProjectId, None)).Status);
        Assert.Equal(FeedbackDbStatus.NotFound, (await Repo.ListRetrainingsAsync(admin, int.MaxValue, None)).Status);
        Assert.Equal((byte)2, await Kit.Dataset.StatusAsync(FeedbackTestKit.List, DatasetTestKit.Token(admin), DatasetTestKit.Int("@ProjectId", null)));
        Assert.Empty((await Repo.ListRetrainingsAsync(admin, await Kit.Dataset.CreateProjectAsync(admin), None)).Rows);
        SessionContext.Zero(op);
    }

    // ----- Taking a feedback back (migration 011) -----

    [SqlFact]
    public async Task An_undo_removes_the_feedback_with_its_picture_and_mask_and_the_inspection_can_be_confirmed_again()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var (_, operatorId, op) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var storageKey = await Kit.Dataset.ScalarAsAdminAsync<Guid>("SELECT StorageKey FROM dbo.Projects WHERE ProjectId = @Id;", DatasetTestKit.Int("@Id", project.ProjectId));

        // Every image that did not come from feedback (the fixed test set among them), with its annotation.
        Task<string> OtherImagesAsync() => Kit.Dataset.ScalarAsAdminAsync<string>(
            """
            SELECT CONCAT(COUNT_BIG(*), ':', CHECKSUM_AGG(BINARY_CHECKSUM(i.ImageId, i.FileKey, i.Label, i.Source, i.Split, i.Sha256, i.GroupKey, a.MaskKey, a.DefectPixels)))
            FROM dbo.Images AS i
            LEFT JOIN dbo.Annotations AS a ON a.ImageId = i.ImageId
            WHERE i.ProjectId = @Id AND (i.Source <> 'feedback' OR i.Split <> 'train');
            """,
            DatasetTestKit.Int("@Id", project.ProjectId));
        async Task<string> StampAsync() => Convert.ToHexString(await Kit.Training.StampAsync(admin, project.ProjectId));
        var others = await OtherImagesAsync();
        var stamp = await StampAsync();

        // A defect with a mask and an OK picture, both pending.
        var withMask = await Kit.ConfirmedAsync(op, project, withMask: true);
        var plain = await Kit.ConfirmedAsync(op, project);
        Assert.Equal(2, plain.Added.PendingCount);
        Assert.NotEqual(stamp, await StampAsync());
        var given = await Kit.FeedbackRowAsync(withMask.Inspection);

        // The defect is taken back: its rows are gone and the keys of its files come from the database.
        var undone = await Repo.UndoFeedbackAsync(op, withMask.Inspection, withMask.Added.FeedbackId!.Value, None);
        Assert.Equal(
            new UndoFeedbackRecord(FeedbackDbStatus.Done, storageKey, withMask.Sent.FileKey, ImageFormat.Png, withMask.Sent.MaskKey, 1, FeedbackDbRules.DefaultRetrainThreshold),
            undone);
        Assert.True(undone.PictureRemoved);
        var imageId = withMask.Added.ImageId!.Value;
        Assert.Equal(
            (0, 0, 0, 1),
            (await Kit.CountImageAsync(imageId), await Kit.Dataset.CountAnnotationsAsync(imageId), await Kit.CountFeedbackOfAsync(withMask.Inspection), await Kit.PendingAsync(project.ProjectId)));

        // What was taken back, who had given it and who took it back.
        var audit = await Kit.UndoRowAsync(withMask.Inspection);
        Assert.Equal(
            (project.ProjectId, withMask.Added.FeedbackId!.Value, "defect", (byte)FeedbackDbOutcome.Added, (long?)imageId),
            ((int)audit["ProjectId"]!, (long)audit["FeedbackId"]!, (string)audit["Label"]!, (byte)audit["Outcome"]!, (long?)audit["ImageId"]));
        Assert.Equal((operatorId, operatorId, (DateTime)given["CreatedAt"]!), ((int)audit["GivenByUserId"]!, (int)audit["UndoneByUserId"]!, (DateTime)audit["GivenAt"]!));
        Assert.True((DateTime)audit["UndoneAt"]! >= (DateTime)audit["GivenAt"]!);

        // The files it named are in the audit row: what the same call, sent again, is answered with.
        Assert.Equal(
            ((Guid?)storageKey, (Guid?)withMask.Sent.FileKey, "png", withMask.Sent.MaskKey),
            ((Guid?)audit["StorageKey"], (Guid?)audit["FileKey"], (string?)audit["Format"], (Guid?)audit["MaskKey"]));

        // Again, with the same feedback named: the same answer for the user who took it back and
        // for an Admin, and nothing is written (no second audit row). An inspection id that is
        // not that feedback's, and an id no feedback has, find nothing.
        var before = await Kit.SnapshotAsync();
        Assert.Equal(undone, await Repo.UndoFeedbackAsync(op, withMask.Inspection, withMask.Added.FeedbackId!.Value, None));
        Assert.Equal(undone, await Repo.UndoFeedbackAsync(admin, withMask.Inspection, withMask.Added.FeedbackId!.Value, None));
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.NotFound), await Repo.UndoFeedbackAsync(op, plain.Inspection, withMask.Added.FeedbackId!.Value, None));
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.NotFound), await Repo.UndoFeedbackAsync(op, withMask.Inspection, FeedbackTestKit.NoFeedbackId, None));
        Assert.Equal(before, await Kit.SnapshotAsync());

        // The OK picture has no mask: no mask key is returned.
        Assert.Equal(
            new UndoFeedbackRecord(FeedbackDbStatus.Done, storageKey, plain.Sent.FileKey, ImageFormat.Png, null, 0, FeedbackDbRules.DefaultRetrainThreshold),
            await Repo.UndoFeedbackAsync(op, plain.Inspection, plain.Added.FeedbackId!.Value, None));

        // The dataset is what it was before the two feedbacks: no feedback picture, every other
        // image (the test set among them) untouched, the same stamp.
        Assert.Equal(0, await Kit.Dataset.ScalarAsAdminAsync<int>(
            "SELECT COUNT(*) FROM dbo.Images WHERE ProjectId = @Id AND Source = 'feedback';", DatasetTestKit.Int("@Id", project.ProjectId)));
        Assert.Equal(others, await OtherImagesAsync());
        Assert.Equal(stamp, await StampAsync());
        var listed = await Kit.Dataset.Repository.ListImagesAsync(admin, project.ProjectId, 0, 500, None);
        Assert.DoesNotContain(listed.Images, i => i.Source == ImageSource.Feedback);

        // The inspection is free again: the same picture, this time as OK, becomes a new image.
        var again = await Repo.AddFeedbackAsync(
            op, FeedbackTestKit.Feedback(withMask.Inspection) with { Sha256 = withMask.Sent.Sha256, PerceptualHash = withMask.Sent.PerceptualHash }, None);
        Assert.Equal((FeedbackDbStatus.Done, FeedbackDbOutcome.Added, 1), (again.Status, again.Outcome, again.PendingCount));
        Assert.True(again.ImageId > imageId && again.FeedbackId > withMask.Added.FeedbackId);
        Assert.Equal("ok", (string)(await Kit.FeedbackRowAsync(withMask.Inspection))["Label"]!);
        Assert.Equal(2, await Kit.CountUndosAsync(project.ProjectId));
        SessionContext.Zero(op);
    }

    [SqlFact]
    public async Task An_undo_of_a_feedback_without_a_picture_in_the_dataset_removes_only_the_row()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var (_, operatorId, op) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var testSha = await Kit.Dataset.ScalarAsAdminAsync<byte[]>(
            "SELECT TOP (1) Sha256 FROM dbo.Images WHERE ProjectId = @Id AND Split = 'test';", DatasetTestKit.Int("@Id", project.ProjectId));

        // Not added because it is nearly a test picture; not added because the project has that
        // content; added, and then deleted from the dataset by an Admin.
        var nearTest = await Kit.InspectAsync(op, project);
        Assert.Equal(FeedbackDbOutcome.NearTestImage, (await Repo.AddFeedbackAsync(op, FeedbackTestKit.Feedback(nearTest, hash: FeedbackTestKit.DatasetHash), None)).Outcome);
        var sameContent = await Kit.InspectAsync(op, project);
        Assert.Equal(FeedbackDbOutcome.SameContent, (await Repo.AddFeedbackAsync(op, FeedbackTestKit.Feedback(sameContent) with { Sha256 = testSha }, None)).Outcome);
        var deleted = await Kit.ConfirmedAsync(op, project, withMask: true);
        Assert.Equal(DatasetDbStatus.Done, (await Kit.Dataset.Repository.DeleteImageAsync(admin, deleted.Added.ImageId!.Value, None)).Status);
        var kept = await Kit.ConfirmedAsync(op, project);

        Task<string> ImagesAsync() => Kit.Dataset.ScalarAsAdminAsync<string>(
            """
            SELECT CONCAT(COUNT_BIG(*), ':', CHECKSUM_AGG(BINARY_CHECKSUM(i.ImageId, i.FileKey, i.Label, i.Source, i.Split, i.Sha256, i.GroupKey, a.MaskKey, a.DefectPixels)))
            FROM dbo.Images AS i
            LEFT JOIN dbo.Annotations AS a ON a.ImageId = i.ImageId
            WHERE i.ProjectId = @Id;
            """,
            DatasetTestKit.Int("@Id", project.ProjectId));
        var images = await ImagesAsync();

        foreach (var (inspection, outcome) in new[]
                 {
                     (nearTest, FeedbackDbOutcome.NearTestImage), (sameContent, FeedbackDbOutcome.SameContent), (deleted.Inspection, FeedbackDbOutcome.Added),
                 })
        {
            // No key: the caller has no file to delete. The queue still holds the one picture kept.
            var undone = await Kit.UndoAsync(op, inspection);
            Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.Done, PendingCount: 1, RetrainThreshold: FeedbackDbRules.DefaultRetrainThreshold), undone);
            Assert.False(undone.PictureRemoved);
            Assert.Equal(0, await Kit.CountFeedbackOfAsync(inspection));
            var audit = await Kit.UndoRowAsync(inspection);
            Assert.Equal(((byte)outcome, (long?)null, operatorId), ((byte)audit["Outcome"]!, (long?)audit["ImageId"], (int)audit["UndoneByUserId"]!));

            // No picture was removed: the audit row names no file, and neither does the repetition.
            Assert.Equal((null, null, null, null), (audit["StorageKey"], audit["FileKey"], audit["Format"], audit["MaskKey"]));
            Assert.Equal(undone, await Repo.UndoFeedbackAsync(op, inspection, (long)audit["FeedbackId"]!, None));
            Assert.Equal(1, await Kit.Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.FeedbackUndos WHERE InspectionId = @Id;", DatasetTestKit.BigInt("@Id", inspection)));
        }

        // No image and no annotation of the project was touched.
        Assert.Equal(images, await ImagesAsync());
        Assert.Equal(1, await Kit.CountImageAsync(kept.Added.ImageId!.Value));
        SessionContext.Zero(op);
    }

    [SqlFact]
    public async Task Only_the_user_who_gave_a_feedback_or_an_admin_takes_it_back()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var adminId = await Db.GetUserIdAsync(SharedDatabaseFixture.AdminName);
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var (_, giverId, giver) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var (_, otherId, other) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var (_, formerId, former) = await Kit.Inspection.CreateUserAsync(Role.Admin);
        Task SetRoleAsync(int userId, string role) => Kit.Dataset.ExecuteAsAdminAsync(
            "UPDATE dbo.Users SET Role = @Role WHERE UserId = @Id;", DatasetTestKit.VarChar("@Role", role), DatasetTestKit.Int("@Id", userId));

        var first = await Kit.ConfirmedAsync(giver, project);
        var second = await Kit.ConfirmedAsync(giver, project);
        var third = await Kit.ConfirmedAsync(giver, project);
        var byAdmin = await Kit.ConfirmedAsync(admin, project);
        var free = await Kit.InspectAsync(giver, project);

        // An Admin whose role was taken away since he signed in is an Operator: the role is the
        // one the database has now, not one the session started with or the client sends.
        await SetRoleAsync(formerId, "Operator");

        // Another Operator is refused and told nothing else, whoever gave the feedback; nothing is
        // written. An inspection without a feedback is "nothing to take back" for anyone.
        var before = await Kit.SnapshotAsync();
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.NotOwner), await Repo.UndoFeedbackAsync(other, first.Inspection, first.Added.FeedbackId!.Value, None));
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.NotOwner), await Repo.UndoFeedbackAsync(giver, byAdmin.Inspection, byAdmin.Added.FeedbackId!.Value, None));
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.NotOwner), await Repo.UndoFeedbackAsync(former, first.Inspection, first.Added.FeedbackId!.Value, None));
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.NotFound), await Kit.UndoAsync(other, free));
        Assert.Equal(before, await Kit.SnapshotAsync());

        // The giver takes back his own.
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.UndoFeedbackAsync(giver, first.Inspection, first.Added.FeedbackId!.Value, None)).Status);

        // An Admin takes back anyone's, and his own; the audit row says who had given it and who took it back.
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.UndoFeedbackAsync(admin, second.Inspection, second.Added.FeedbackId!.Value, None)).Status);
        var audit = await Kit.UndoRowAsync(second.Inspection);
        Assert.Equal((giverId, adminId), ((int)audit["GivenByUserId"]!, (int)audit["UndoneByUserId"]!));
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.UndoFeedbackAsync(admin, byAdmin.Inspection, byAdmin.Added.FeedbackId!.Value, None)).Status);

        // And an Operator who was made an Admin since he signed in is one.
        await SetRoleAsync(otherId, "Admin");
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.UndoFeedbackAsync(other, third.Inspection, third.Added.FeedbackId!.Value, None)).Status);
        Assert.Equal(otherId, (int)(await Kit.UndoRowAsync(third.Inspection))["UndoneByUserId"]!);
        Assert.Equal(0, await Kit.PendingAsync(project.ProjectId));
        SessionContext.Zero(giver);
        SessionContext.Zero(other);
        SessionContext.Zero(former);
    }

    [SqlFact]
    public async Task Undo_checks_in_the_order_of_the_contract_and_a_refusal_writes_nothing()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, idleId, idle) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var (_, _, other) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var archived = await Kit.Inspection.ProjectWithChampionAsync(admin);

        // The procedure called directly, naming the feedback the inspection has now (an id that names none when it has none).
        async Task<byte> StatusAsync(byte[]? token, long? inspection) =>
            await Kit.UndoStatusAsync(token, inspection, inspection is { } id ? await Kit.FeedbackIdAsync(id) : FeedbackTestKit.NoFeedbackId);

        // In the archived project: a picture a re-training took and one still pending.
        var usedArchived = await Kit.ConfirmedAsync(admin, archived);
        Assert.Equal(FeedbackDbStatus.Done, await Repo.FinishRetrainingAsync(admin, await Kit.BeginAsync(admin, archived.ProjectId), RetrainingDbState.Cancelled, null, None));
        var pendingArchived = await Kit.ConfirmedAsync(admin, archived);
        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectArchivedAsync(admin, archived.ProjectId, true, None));

        // In the open project: the feedback of a user whose session then expires, a picture the
        // running re-training took, and one confirmed after it began.
        var ofIdle = await Kit.ConfirmedAsync(idle, project);
        await Db.ExpireSessionsByIdleAsync(idleId);
        var used = await Kit.ConfirmedAsync(admin, project);
        var retraining = await Kit.BeginAsync(admin, project.ProjectId);
        var pending = await Kit.ConfirmedAsync(admin, project);
        var free = await Kit.InspectAsync(admin, project);

        var before = await Kit.SnapshotAsync();

        // 1 before 2 and before everything else: no session, even for the giver of the feedback.
        Assert.Equal((byte)1, await StatusAsync(idle, null));
        Assert.Equal((byte)1, await StatusAsync(null, null));
        Assert.Equal((byte)1, await StatusAsync(RandomNumberGenerator.GetBytes(32), pending.Inspection));
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.Unauthorized), await Repo.UndoFeedbackAsync(idle, ofIdle.Inspection, ofIdle.Added.FeedbackId!.Value, None));

        // 2 before 4: neither the inspection nor the feedback may be missing.
        Assert.Equal((byte)2, await StatusAsync(admin, null));
        Assert.Equal((byte)2, await Kit.UndoStatusAsync(admin, null, pending.Added.FeedbackId));
        Assert.Equal((byte)2, await Kit.UndoStatusAsync(admin, pending.Inspection, null));
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.NotFound), await Kit.UndoAsync(admin, long.MaxValue));
        Assert.Equal((byte)4, await StatusAsync(admin, 0));
        Assert.Equal((byte)4, await StatusAsync(admin, -1));
        Assert.Equal((byte)4, await StatusAsync(admin, free));

        // 4 for a pair that is not one feedback: the id of another inspection's feedback, an id
        // no feedback has (0, negative, never given). The feedback named must be that inspection's.
        Assert.Equal((byte)4, await Kit.UndoStatusAsync(admin, pending.Inspection, used.Added.FeedbackId));
        Assert.Equal((byte)4, await Kit.UndoStatusAsync(admin, free, pending.Added.FeedbackId));
        Assert.Equal((byte)4, await Kit.UndoStatusAsync(admin, pending.Inspection, 0));
        Assert.Equal((byte)4, await Kit.UndoStatusAsync(admin, pending.Inspection, -1));
        Assert.Equal((byte)4, await Kit.UndoStatusAsync(admin, pending.Inspection, long.MaxValue));

        // 4 before 8: an inspection without a feedback is not "someone else's".
        Assert.Equal((byte)4, await StatusAsync(other, free));

        // 8 before 6, 5 and 7: another Operator learns that the feedback is not his, and nothing else about it.
        Assert.Equal((byte)8, await StatusAsync(other, pendingArchived.Inspection));
        Assert.Equal((byte)8, await StatusAsync(other, usedArchived.Inspection));
        Assert.Equal((byte)8, await StatusAsync(other, used.Inspection));
        Assert.Equal((byte)8, await StatusAsync(other, pending.Inspection));

        // 6 before 5.
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.Archived), await Repo.UndoFeedbackAsync(admin, pendingArchived.Inspection, pendingArchived.Added.FeedbackId!.Value, None));
        Assert.Equal((byte)6, await StatusAsync(admin, usedArchived.Inspection));

        // 5 before 7: the picture the running re-training took is "used", not "wait".
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.Conflict), await Repo.UndoFeedbackAsync(admin, used.Inspection, used.Added.FeedbackId!.Value, None));

        // 7: a picture confirmed while the re-training runs.
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.InUse), await Repo.UndoFeedbackAsync(admin, pending.Inspection, pending.Added.FeedbackId!.Value, None));
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Sanity: once the re-training has ended, the pending one is taken back; the used one stays used.
        Assert.Equal(FeedbackDbStatus.Done, await Repo.FinishRetrainingAsync(admin, retraining, RetrainingDbState.Cancelled, null, None));
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.UndoFeedbackAsync(admin, pending.Inspection, pending.Added.FeedbackId!.Value, None)).Status);
        Assert.Equal(FeedbackDbStatus.Conflict, (await Repo.UndoFeedbackAsync(admin, used.Inspection, used.Added.FeedbackId!.Value, None)).Status);
        SessionContext.Zero(idle);
        SessionContext.Zero(other);
    }

    [SqlFact]
    public async Task A_picture_a_retraining_took_stays_and_one_that_may_be_in_use_waits_for_the_training_to_end()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);

        var taken = await Kit.ConfirmedAsync(op, project, withMask: true);
        var retraining = await Kit.BeginAsync(admin, project.ProjectId);
        var late = await Kit.ConfirmedAsync(op, project);
        var notAdded = await Kit.InspectAsync(op, project);
        Assert.Equal(FeedbackDbOutcome.NearTestImage, (await Repo.AddFeedbackAsync(op, FeedbackTestKit.Feedback(notAdded, hash: FeedbackTestKit.DatasetHash), None)).Outcome);

        // While the re-training runs: the picture it took is used, for its giver and for an Admin;
        // the one confirmed since may be read by the ML server. Nothing is written.
        var before = await Kit.SnapshotAsync();
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.Conflict), await Repo.UndoFeedbackAsync(op, taken.Inspection, taken.Added.FeedbackId!.Value, None));
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.Conflict), await Repo.UndoFeedbackAsync(admin, taken.Inspection, taken.Added.FeedbackId!.Value, None));
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.InUse), await Repo.UndoFeedbackAsync(op, late.Inspection, late.Added.FeedbackId!.Value, None));
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.InUse), await Repo.UndoFeedbackAsync(admin, late.Inspection, late.Added.FeedbackId!.Value, None));
        Assert.Equal(before, await Kit.SnapshotAsync());

        // A feedback that added no picture is only a row: it is taken back whatever runs.
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.Done, PendingCount: 1, RetrainThreshold: FeedbackDbRules.DefaultRetrainThreshold), await Kit.UndoAsync(op, notAdded));

        // The re-training ends without a model: what it took stays taken, with its picture and mask.
        Assert.Equal(FeedbackDbStatus.Done, await Repo.FinishRetrainingAsync(admin, retraining, RetrainingDbState.Cancelled, null, None));
        Assert.Equal(FeedbackDbStatus.Conflict, (await Repo.UndoFeedbackAsync(op, taken.Inspection, taken.Added.FeedbackId!.Value, None)).Status);
        Assert.Equal((1, 1), (await Kit.CountImageAsync(taken.Added.ImageId!.Value), await Kit.Dataset.CountAnnotationsAsync(taken.Added.ImageId!.Value)));

        // A live training run keeps every pending picture: the one that was in the dataset when
        // it started and one confirmed since.
        await Kit.Training.EvaluateAsync(admin, project.ProjectId, EvaluationDbVerdict.Green);
        var run = await Kit.Training.StartAsync(admin, project.ProjectId);
        var afterStart = await Kit.ConfirmedAsync(op, project);
        before = await Kit.SnapshotAsync();
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.InUse), await Repo.UndoFeedbackAsync(op, late.Inspection, late.Added.FeedbackId!.Value, None));
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.InUse), await Repo.UndoFeedbackAsync(op, afterStart.Inspection, afterStart.Added.FeedbackId!.Value, None));
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Its lease goes stale. The run can still be completed into a model (010), and it read the
        // picture that was there when it started: that one keeps waiting. The picture confirmed
        // after the start was never read by it: it is taken back.
        await Kit.Training.AgeRunningLeaseAsync(project.ProjectId);
        before = await Kit.SnapshotAsync();
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.InUse), await Repo.UndoFeedbackAsync(op, late.Inspection, late.Added.FeedbackId!.Value, None));
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.InUse), await Repo.UndoFeedbackAsync(admin, late.Inspection, late.Added.FeedbackId!.Value, None));
        Assert.Equal(before, await Kit.SnapshotAsync());
        var newer = await Repo.UndoFeedbackAsync(op, afterStart.Inspection, afterStart.Added.FeedbackId!.Value, None);
        Assert.Equal((FeedbackDbStatus.Done, afterStart.Sent.FileKey, 1), (newer.Status, newer.FileKey!.Value, newer.PendingCount!.Value));

        // The run ends without a model: nothing learned from the picture, and it is taken back.
        Assert.Equal(DatasetDbStatus.Done, await Kit.Training.Repository.FinishTrainingRunAsync(admin, run.TrainingRunId!.Value, TrainingRunDbState.Failed, "ml_failed", 1000, None));
        var undone = await Repo.UndoFeedbackAsync(op, late.Inspection, late.Added.FeedbackId!.Value, None);
        Assert.Equal((FeedbackDbStatus.Done, late.Sent.FileKey, 0), (undone.Status, undone.FileKey!.Value, undone.PendingCount!.Value));
        Assert.Equal(0, await Kit.CountImageAsync(late.Added.ImageId!.Value));
        SessionContext.Zero(op);
    }

    /// <summary>
    /// A plain training run sets no RetrainingId, yet it trains on every picture of the training
    /// part that was in the dataset when it started. Once such a run has succeeded, a feedback
    /// given before it started keeps its picture: a model learned from it.
    /// </summary>
    [SqlFact]
    public async Task A_picture_that_was_in_the_dataset_of_a_training_run_that_succeeded_stays()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var elsewhere = await Kit.Inspection.ProjectWithChampionAsync(admin);

        // Given before the run: with a picture (with a mask), and one that added no picture.
        var learned = await Kit.ConfirmedAsync(op, project, withMask: true);
        var notAdded = await Kit.InspectAsync(op, project);
        Assert.Equal(FeedbackDbOutcome.NearTestImage, (await Repo.AddFeedbackAsync(op, FeedbackTestKit.Feedback(notAdded, hash: FeedbackTestKit.DatasetHash), None)).Outcome);
        var inOtherProject = await Kit.ConfirmedAsync(op, elsewhere);
        var givenAt = (DateTime)(await Kit.FeedbackRowAsync(learned.Inspection))["CreatedAt"]!;

        // A run that fails makes no model: it changes nothing for the picture.
        await Kit.Training.EvaluateAsync(admin, project.ProjectId, EvaluationDbVerdict.Green);
        var failed = await Kit.Training.StartAsync(admin, project.ProjectId);
        Assert.Equal(DatasetDbStatus.Done, await Kit.Training.Repository.FinishTrainingRunAsync(admin, failed.TrainingRunId!.Value, TrainingRunDbState.Failed, "ml_failed", 1000, None));
        Assert.Null((await Kit.FeedbackRowAsync(learned.Inspection))["RetrainingId"]);

        // A full training of the project, started after the feedback, succeeds: no re-training
        // ever took the picture, and still it cannot be taken back, by its giver or by an Admin.
        var model = await Kit.ChallengerAsync(admin, project.ProjectId);
        var startedAt = await Kit.Dataset.ScalarAsAdminAsync<DateTime>(
            "SELECT r.StartedAt FROM dbo.Models AS m JOIN dbo.TrainingRuns AS r ON r.TrainingRunId = m.TrainingRunId WHERE m.ModelId = @Id;", DatasetTestKit.BigInt("@Id", model));
        Assert.True(startedAt >= givenAt);
        Assert.Null((await Kit.FeedbackRowAsync(learned.Inspection))["RetrainingId"]);
        var before = await Kit.SnapshotAsync();
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.Conflict), await Repo.UndoFeedbackAsync(op, learned.Inspection, learned.Added.FeedbackId!.Value, None));
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.Conflict), await Repo.UndoFeedbackAsync(admin, learned.Inspection, learned.Added.FeedbackId!.Value, None));
        Assert.Equal(before, await Kit.SnapshotAsync());
        Assert.Equal((1, 1), (await Kit.CountImageAsync(learned.Added.ImageId!.Value), await Kit.Dataset.CountAnnotationsAsync(learned.Added.ImageId!.Value)));

        // What no model can have learned from is still taken back: a feedback that added no
        // picture, a picture confirmed after that run started, and a picture of another project
        // (its runs are its own).
        Assert.Equal(FeedbackDbStatus.Done, (await Kit.UndoAsync(op, notAdded)).Status);
        var later = await Kit.ConfirmedAsync(op, project);
        var undone = await Repo.UndoFeedbackAsync(op, later.Inspection, later.Added.FeedbackId!.Value, None);
        Assert.Equal((FeedbackDbStatus.Done, later.Sent.FileKey), (undone.Status, undone.FileKey!.Value));
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.UndoFeedbackAsync(op, inOtherProject.Inspection, inOtherProject.Added.FeedbackId!.Value, None)).Status);

        // The correction of the learned picture belongs to an Admin, on the Dataset page; the
        // feedback is then only a row.
        Assert.Equal(DatasetDbStatus.Done, (await Kit.Dataset.Repository.DeleteImageAsync(admin, learned.Added.ImageId!.Value, None)).Status);
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.Done, PendingCount: 0, RetrainThreshold: FeedbackDbRules.DefaultRetrainThreshold),
            await Repo.UndoFeedbackAsync(op, learned.Inspection, learned.Added.FeedbackId!.Value, None));
        SessionContext.Zero(op);
    }

    /// <summary>
    /// The scenario the feedback id is for: an undo is applied but its answer is lost; somebody
    /// gives a new feedback on the same inspection; the first user presses Undo again. The second
    /// call names the feedback that is gone: it is answered as the success it was, writes nothing,
    /// and the new feedback, its picture and its mask stay.
    /// </summary>
    [SqlFact]
    public async Task An_undo_sent_again_never_takes_back_a_feedback_given_since()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var (_, _, stranger) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);

        // F1, given by the Admin and taken back by him; the application never saw the answer.
        var first = await Kit.ConfirmedAsync(admin, project, withMask: true);
        var firstId = first.Added.FeedbackId!.Value;
        var lost = await Repo.UndoFeedbackAsync(admin, first.Inspection, firstId, None);
        Assert.Equal((FeedbackDbStatus.Done, first.Sent.FileKey, first.Sent.MaskKey), (lost.Status, lost.FileKey!.Value, lost.MaskKey));

        // F2: an Operator confirms the same inspection, with a mask.
        var second = FeedbackTestKit.WithMask(FeedbackTestKit.Feedback(first.Inspection));
        var given = await Repo.AddFeedbackAsync(op, second, None);
        Assert.Equal((FeedbackDbStatus.Done, FeedbackDbOutcome.Added), (given.Status, given.Outcome!.Value));
        Assert.True(given.FeedbackId > firstId);

        // The Admin's second attempt names F1: the same success, the same keys, nothing written.
        var before = await Kit.SnapshotAsync();
        Assert.Equal(lost with { PendingCount = 1 }, await Repo.UndoFeedbackAsync(admin, first.Inspection, firstId, None));
        Assert.Equal(before, await Kit.SnapshotAsync());
        Assert.Equal(given.FeedbackId, await Kit.FeedbackIdAsync(first.Inspection));
        Assert.Equal((1, 1), (await Kit.CountImageAsync(given.ImageId!.Value), await Kit.Dataset.CountAnnotationsAsync(given.ImageId!.Value)));
        Assert.Equal(1, await Kit.CountUndosAsync(project.ProjectId));

        // Somebody who neither took F1 back nor is an Admin is told there is no such feedback;
        // the Operator who gave F2 is told the same about F1, which was never his.
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.NotFound), await Repo.UndoFeedbackAsync(stranger, first.Inspection, firstId, None));
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.NotFound), await Repo.UndoFeedbackAsync(op, first.Inspection, firstId, None));
        Assert.Equal(before, await Kit.SnapshotAsync());

        // F2 is taken back only by a call that names F2.
        var undone = await Repo.UndoFeedbackAsync(op, first.Inspection, given.FeedbackId!.Value, None);
        Assert.Equal((FeedbackDbStatus.Done, second.FileKey, second.MaskKey), (undone.Status, undone.FileKey!.Value, undone.MaskKey));
        Assert.Equal(2, await Kit.CountUndosAsync(project.ProjectId));
        SessionContext.Zero(op);
        SessionContext.Zero(stranger);
    }

    /// <summary>
    /// The repetition of an undo names files only while no row uses their keys. Keys are random
    /// and never reused by the application; a client that reuses one on purpose must not get the
    /// database to name a live image's files for deletion.
    /// </summary>
    [SqlFact]
    public async Task An_undo_sent_again_names_no_file_that_a_row_uses_now()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var other = await Kit.Dataset.CreateProjectAsync(admin);

        var withMask = await Kit.ConfirmedAsync(admin, project, withMask: true);
        var plain = await Kit.ConfirmedAsync(admin, project);
        var undoneWithMask = await Repo.UndoFeedbackAsync(admin, withMask.Inspection, withMask.Added.FeedbackId!.Value, None);
        var undonePlain = await Repo.UndoFeedbackAsync(admin, plain.Inspection, plain.Added.FeedbackId!.Value, None);
        Assert.Equal((withMask.Sent.FileKey, withMask.Sent.MaskKey, plain.Sent.FileKey), (undoneWithMask.FileKey!.Value, undoneWithMask.MaskKey, undonePlain.FileKey!.Value));

        // The mask key of the first is used again, by an annotation of another project's image:
        // the repetition still names the picture's files, without the mask.
        var defect = await Kit.Dataset.Repository.AddImageAsync(admin, DatasetTestKit.NewImage(other, DatasetSplit.Train) with { Label = ImageLabel.Defect }, None);
        Assert.Equal(DatasetDbStatus.Done, defect.Status);
        Assert.Equal(DatasetDbStatus.Done, (await Kit.Dataset.Repository.SaveAnnotationAsync(admin, defect.ImageId!.Value, withMask.Sent.MaskKey!.Value, RandomNumberGenerator.GetBytes(32), 10, None)).Status);
        var before = await Kit.SnapshotAsync();
        Assert.Equal(undoneWithMask with { MaskKey = null, PendingCount = 0 }, await Repo.UndoFeedbackAsync(admin, withMask.Inspection, withMask.Added.FeedbackId!.Value, None));
        Assert.Equal(before, await Kit.SnapshotAsync());

        // The file key of the second is used again, by an image: the repetition names no file.
        Assert.Equal(DatasetDbStatus.Done, (await Kit.Dataset.Repository.AddImageAsync(admin, DatasetTestKit.NewImage(other, DatasetSplit.Train) with { FileKey = plain.Sent.FileKey }, None)).Status);
        before = await Kit.SnapshotAsync();
        var repeated = await Repo.UndoFeedbackAsync(admin, plain.Inspection, plain.Added.FeedbackId!.Value, None);
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.Done, PendingCount: 0, RetrainThreshold: FeedbackDbRules.DefaultRetrainThreshold), repeated);
        Assert.False(repeated.PictureRemoved);
        Assert.Equal(before, await Kit.SnapshotAsync());
    }

    /// <summary>
    /// The feedback row is rewired, as only the server administrator can, to images that are not
    /// its own picture. The undo refuses each one and deletes nothing: it reaches an image only
    /// through "of this project, from feedback, in the training part, created with this feedback".
    /// </summary>
    [SqlFact]
    public async Task An_undo_deletes_no_image_but_the_picture_its_own_feedback_added()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var elsewhere = await Kit.Inspection.ProjectWithChampionAsync(admin);
        Task<long> ImageAsync(string where) => Kit.Dataset.ScalarAsAdminAsync<long>(
            $"SELECT TOP (1) ImageId FROM dbo.Images WHERE ProjectId = @Id AND {where} ORDER BY ImageId;", DatasetTestKit.Int("@Id", project.ProjectId));

        var earlier = await Kit.ConfirmedAsync(op, project);
        await Task.Delay(50);   // the two pictures of one user must differ in the time they were created
        var target = await Kit.ConfirmedAsync(op, project, withMask: true);
        var ofAdmin = await Kit.ConfirmedAsync(admin, project);
        var inOtherProject = await Kit.ConfirmedAsync(op, elsewhere);
        var others = new (string Name, long ImageId)[]
        {
            ("a test picture", await ImageAsync("Split = 'test'")),
            ("an imported training picture", await ImageAsync("Split = 'train' AND Source <> 'feedback'")),
            ("the picture of another user's feedback", ofAdmin.Added.ImageId!.Value),
            ("the picture of an earlier feedback of the same user", earlier.Added.ImageId!.Value),
            ("a feedback picture of another project", inOtherProject.Added.ImageId!.Value),
        };

        foreach (var (name, imageId) in others)
        {
            await Kit.Dataset.ExecuteAsAdminAsync(
                "UPDATE dbo.FeedbackItems SET ImageId = @Image WHERE InspectionId = @Id;", DatasetTestKit.BigInt("@Image", imageId), DatasetTestKit.BigInt("@Id", target.Inspection));
            var before = await Kit.SnapshotAsync();
            Assert.True(new UndoFeedbackRecord(FeedbackDbStatus.Conflict) == await Repo.UndoFeedbackAsync(op, target.Inspection, target.Added.FeedbackId!.Value, None), name);
            Assert.True(new UndoFeedbackRecord(FeedbackDbStatus.Conflict) == await Repo.UndoFeedbackAsync(admin, target.Inspection, target.Added.FeedbackId!.Value, None), name);
            Assert.True(before == await Kit.SnapshotAsync(), name);
            Assert.True(await Kit.CountImageAsync(imageId) == 1, name);
        }

        // With its own picture again, the feedback is taken back, and only that picture goes.
        await Kit.Dataset.ExecuteAsAdminAsync(
            "UPDATE dbo.FeedbackItems SET ImageId = @Image WHERE InspectionId = @Id;", DatasetTestKit.BigInt("@Image", target.Added.ImageId), DatasetTestKit.BigInt("@Id", target.Inspection));
        var undone = await Repo.UndoFeedbackAsync(op, target.Inspection, target.Added.FeedbackId!.Value, None);
        Assert.Equal((FeedbackDbStatus.Done, target.Sent.FileKey, target.Sent.MaskKey), (undone.Status, undone.FileKey!.Value, undone.MaskKey));
        Assert.Equal(0, await Kit.CountImageAsync(target.Added.ImageId!.Value));
        foreach (var (name, imageId) in others)
        {
            Assert.True(await Kit.CountImageAsync(imageId) == 1, name);
        }

        SessionContext.Zero(op);
    }

    [SqlFact]
    public async Task After_an_undo_the_queue_the_dataset_stamp_and_the_threshold_trigger_follow_the_dataset()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        Assert.Equal(FeedbackDbStatus.Done, await Repo.SetRetrainThresholdAsync(admin, project.ProjectId, 2, None));
        async Task<string> StampAsync() => Convert.ToHexString(await Kit.Training.StampAsync(admin, project.ProjectId));
        async Task<(int Pending, bool IsDue)> QueueAsync()
        {
            var row = Assert.Single((await Repo.ListRetrainingQueueAsync(op, None)).Projects, p => p.ProjectId == project.ProjectId);
            return (row.PendingCount, row.IsDue);
        }

        var empty = await StampAsync();
        var first = await Kit.ConfirmedAsync(op, project);
        var second = await Kit.ConfirmedAsync(op, project);
        var full = await StampAsync();
        Assert.NotEqual(empty, full);
        Assert.Equal((2, true), await QueueAsync());

        // One picture is taken back: the answer carries the new count, the queue is not due any
        // more, the stamp is another one, and the threshold trigger is refused and writes nothing.
        var undone = await Repo.UndoFeedbackAsync(op, second.Inspection, second.Added.FeedbackId!.Value, None);
        Assert.Equal((FeedbackDbStatus.Done, 1, 2), (undone.Status, undone.PendingCount!.Value, undone.RetrainThreshold!.Value));
        Assert.Equal((1, false), await QueueAsync());
        var one = await StampAsync();
        Assert.NotEqual(full, one);
        Assert.NotEqual(empty, one);
        var before = await Kit.SnapshotAsync();
        Assert.Equal(new BeginRetrainingRecord(FeedbackDbStatus.Conflict), await Repo.BeginRetrainingAsync(admin, project.ProjectId, RetrainingDbTrigger.Threshold, None));
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Both taken back: the dataset of before any feedback.
        Assert.Equal(0, (await Repo.UndoFeedbackAsync(op, first.Inspection, first.Added.FeedbackId!.Value, None)).PendingCount);
        Assert.Equal((0, false), await QueueAsync());
        Assert.Equal(empty, await StampAsync());

        // Confirmed again, the count starts from what is really there; what a re-training then
        // takes cannot be taken back.
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.AddFeedbackAsync(op, FeedbackTestKit.Feedback(first.Inspection), None)).Status);
        Assert.Equal((1, false), await QueueAsync());
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.AddFeedbackAsync(op, FeedbackTestKit.Feedback(second.Inspection), None)).Status);
        Assert.Equal((2, true), await QueueAsync());
        var begun = await Repo.BeginRetrainingAsync(admin, project.ProjectId, RetrainingDbTrigger.Threshold, None);
        Assert.Equal((FeedbackDbStatus.Done, 2), (begun.Status, begun.FeedbackCount!.Value));
        Assert.Equal(FeedbackDbStatus.Conflict, (await Kit.UndoAsync(op, first.Inspection)).Status);
        Assert.Equal(2, await Kit.CountUndosAsync(project.ProjectId));
        SessionContext.Zero(op);
    }

    // ----- Every status, for an Operator and an Admin -----

    [SqlFact]
    public async Task Operators_may_only_confirm_take_back_and_read_the_queue_and_admins_may_do_everything()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var retraining = await Kit.BeginAsync(admin, project.ProjectId);

        var before = await Kit.SnapshotAsync();
        foreach (var procedure in FeedbackTestKit.AdminProcedures)
        {
            var sets = await Db.CallAsAppAllAsync(procedure, FeedbackTestKit.WellFormedParameters(procedure, op, project.ProjectId, retraining));
            Assert.True(sets.Count == 1 && (byte)sets[0][0]["Status"]! == 1, procedure);
        }

        Assert.Equal(before, await Kit.SnapshotAsync());

        // The Operator confirms, reads the queue and takes back a feedback of his own (one that added no picture: a re-training is running).
        var refused = await Kit.InspectAsync(op, project);
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.AddFeedbackAsync(op, FeedbackTestKit.Feedback(await Kit.InspectAsync(op, project)), None)).Status);
        Assert.Equal(FeedbackDbOutcome.NearTestImage, (await Repo.AddFeedbackAsync(op, FeedbackTestKit.Feedback(refused, hash: FeedbackTestKit.DatasetHash), None)).Outcome);
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.ListRetrainingQueueAsync(op, None)).Status);
        Assert.Equal(FeedbackDbStatus.Done, (await Kit.UndoAsync(op, refused)).Status);

        // The Admin does the three, and the rest.
        var byAdmin = await Kit.InspectAsync(op, project);
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.AddFeedbackAsync(admin, FeedbackTestKit.Feedback(await Kit.InspectAsync(op, project)), None)).Status);
        Assert.Equal(FeedbackDbOutcome.NearTestImage, (await Repo.AddFeedbackAsync(admin, FeedbackTestKit.Feedback(byAdmin, hash: FeedbackTestKit.DatasetHash), None)).Outcome);
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.ListRetrainingQueueAsync(admin, None)).Status);
        Assert.Equal(FeedbackDbStatus.Done, (await Kit.UndoAsync(admin, byAdmin)).Status);
        Assert.Equal(FeedbackDbStatus.Done, await Repo.SetRetrainThresholdAsync(admin, project.ProjectId, 9, None));
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.ListRetrainingsAsync(admin, project.ProjectId, None)).Status);
        Assert.Equal(FeedbackDbStatus.Done, await Repo.FinishRetrainingAsync(admin, retraining, RetrainingDbState.Cancelled, null, None));
        SessionContext.Zero(op);
    }

    [SqlFact]
    public async Task Every_procedure_refuses_a_missing_expired_revoked_or_disabled_session_and_writes_nothing()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var inspection = await Kit.InspectAsync(admin, project);

        // An inspection that has a feedback (one that added no picture), for the undo.
        var confirmed = await Kit.InspectAsync(admin, project);
        Assert.Equal(FeedbackDbOutcome.NearTestImage, (await Repo.AddFeedbackAsync(admin, FeedbackTestKit.Feedback(confirmed, hash: FeedbackTestKit.DatasetHash), None)).Outcome);
        var retraining = await Kit.BeginAsync(admin, project.ProjectId);
        var confirmedFeedback = await Kit.FeedbackIdAsync(confirmed);
        long IdFor(string procedure) => procedure switch
        {
            FeedbackTestKit.Add => inspection,
            FeedbackTestKit.Undo => confirmed,
            _ => retraining,
        };
        var (_, idleId, idle) = await Kit.Inspection.CreateUserAsync(Role.Admin);
        await Db.ExpireSessionsByIdleAsync(idleId);
        var (_, disabledId, disabled) = await Kit.Inspection.CreateUserAsync(Role.Admin);
        await Db.DeactivateUserAsync(disabledId);
        var (_, _, revoked) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        await Kit.Inspection.Sql.LogoutAsync([.. revoked], None);

        var callers = new (string Name, byte[]? Token)[]
        {
            ("no token", null),
            ("random token", RandomNumberGenerator.GetBytes(32)),
            ("idle session", idle),
            ("disabled user", disabled),
            ("revoked session", revoked),
        };

        var before = await Kit.SnapshotAsync();
        var failures = new List<string>();
        foreach (var procedure in FeedbackTestKit.Procedures)
        {
            foreach (var (name, token) in callers)
            {
                var sets = await Db.CallAsAppAllAsync(procedure, FeedbackTestKit.WellFormedParameters(procedure, token, project.ProjectId, IdFor(procedure), confirmedFeedback));
                if (sets.Count != 1 || sets[0].Count != 1 || (byte)sets[0][0]["Status"]! != 1
                    || sets[0][0].Where(c => c.Key != "Status").Any(c => c.Value is not null))
                {
                    failures.Add($"{procedure}, {name}");
                }
            }
        }

        Assert.Empty(failures);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Sanity: the same parameters with the Admin's session go through.
        var expected = new Dictionary<string, byte>
        {
            [FeedbackTestKit.Add] = 0, [FeedbackTestKit.QueueList] = 0, [FeedbackTestKit.SetThreshold] = 0, [FeedbackTestKit.Begin] = 0,
            [FeedbackTestKit.List] = 0, [FeedbackTestKit.Finish] = 5, [FeedbackTestKit.Complete] = 4, [FeedbackTestKit.Undo] = 0,
        };
        foreach (var procedure in FeedbackTestKit.Procedures)
        {
            Assert.Equal((procedure, expected[procedure]), (procedure, await Kit.Dataset.StatusAsync(procedure, FeedbackTestKit.WellFormedParameters(procedure, admin, project.ProjectId, IdFor(procedure), confirmedFeedback))));
        }
    }

    // ----- Retention -----

    [SqlFact]
    public async Task The_newest_10000_feedback_rows_of_a_project_are_kept()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(token);
        var other = await Kit.Inspection.ProjectWithChampionAsync(token);
        await Kit.FillFeedbackAsync(other.ProjectId, 3);
        await Kit.FillFeedbackAsync(project.ProjectId, FeedbackTestKit.KeptFeedbackPerProject - 1);
        var oldest = await Kit.OldestFeedbackAsync(project.ProjectId, 2);

        // The 10 000th: nothing deleted.
        var tenThousandth = await Kit.AddedAsync(token, project);
        Assert.Equal(1, tenThousandth.PendingCount);
        Assert.Equal(FeedbackTestKit.KeptFeedbackPerProject, await Kit.CountFeedbackAsync(project.ProjectId));

        // One more: the oldest goes.
        var next = await Kit.AddedAsync(token, project);
        Assert.Equal(2, next.PendingCount);
        Assert.Equal(FeedbackTestKit.KeptFeedbackPerProject, await Kit.CountFeedbackAsync(project.ProjectId));
        Assert.Equal(oldest[1], (await Kit.OldestFeedbackAsync(project.ProjectId, 1))[0]);

        // Rows written past the limit by someone else go with the next Add, all of them.
        await Kit.FillFeedbackAsync(project.ProjectId, 4);
        Assert.Equal(FeedbackDbOutcome.NearTestImage, (await Repo.AddFeedbackAsync(token, FeedbackTestKit.Feedback(await Kit.InspectAsync(token, project), hash: FeedbackTestKit.DatasetHash), None)).Outcome);
        Assert.Equal(FeedbackTestKit.KeptFeedbackPerProject, await Kit.CountFeedbackAsync(project.ProjectId));
        Assert.Equal(1, await Kit.Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.FeedbackItems WHERE FeedbackId = @Id;", DatasetTestKit.BigInt("@Id", next.FeedbackId)));
        Assert.Equal(3, await Kit.CountFeedbackAsync(other.ProjectId));
    }

    [SqlFact]
    public async Task The_newest_50_retrainings_of_a_project_are_kept()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(token);
        var other = await Kit.Inspection.ProjectWithChampionAsync(token);
        await Kit.FillRetrainingsAsync(other.ProjectId, other.ModelId, 2);
        await Kit.FillRetrainingsAsync(project.ProjectId, project.ModelId, FeedbackTestKit.KeptRetrainingsPerProject - 1);
        var oldest = await Kit.OldestRetrainingsAsync(project.ProjectId, 2);

        var fiftieth = await Kit.BeginAsync(token, project.ProjectId);
        Assert.Equal(FeedbackTestKit.KeptRetrainingsPerProject, await Kit.CountRetrainingsAsync(project.ProjectId));
        Assert.Equal(oldest[0], (await Kit.OldestRetrainingsAsync(project.ProjectId, 1))[0]);

        var next = await Kit.BeginAsync(token, project.ProjectId);
        Assert.Equal(FeedbackTestKit.KeptRetrainingsPerProject, await Kit.CountRetrainingsAsync(project.ProjectId));
        Assert.Equal(oldest[1], (await Kit.OldestRetrainingsAsync(project.ProjectId, 1))[0]);
        Assert.Equal("abandoned", (await Kit.RetrainingRowAsync(fiftieth))["State"]);
        Assert.Equal("running", (await Kit.RetrainingRowAsync(next))["State"]);
        Assert.Equal(2, await Kit.CountRetrainingsAsync(other.ProjectId));
    }

    [SqlFact]
    public async Task The_newest_1000_undo_rows_of_a_project_are_kept()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(token);
        var other = await Kit.Inspection.ProjectWithChampionAsync(token);
        await Kit.FillUndosAsync(other.ProjectId, 2);
        await Kit.FillUndosAsync(project.ProjectId, FeedbackTestKit.KeptUndosPerProject - 1);
        var oldest = await Kit.OldestUndosAsync(project.ProjectId, 2);
        var oldestRow = await Kit.RowAsync("SELECT FeedbackId, InspectionId FROM dbo.FeedbackUndos WHERE UndoId = @Id;", DatasetTestKit.BigInt("@Id", oldest[0]));
        var (oldFeedback, oldInspection) = ((long)oldestRow["FeedbackId"]!, (long)oldestRow["InspectionId"]!);

        // The 1 000th: nothing is deleted yet.
        var thousandth = await Kit.ConfirmedAsync(token, project);
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.UndoFeedbackAsync(token, thousandth.Inspection, thousandth.Added.FeedbackId!.Value, None)).Status);
        Assert.Equal(FeedbackTestKit.KeptUndosPerProject, await Kit.CountUndosAsync(project.ProjectId));
        Assert.Equal(oldest[0], (await Kit.OldestUndosAsync(project.ProjectId, 1))[0]);

        // While its row is kept, the oldest undo is still answered when it is sent again (here by an Admin).
        Assert.Equal(FeedbackDbStatus.Done, (await Repo.UndoFeedbackAsync(token, oldInspection, oldFeedback, None)).Status);
        Assert.Equal(FeedbackTestKit.KeptUndosPerProject, await Kit.CountUndosAsync(project.ProjectId));

        // One more: the oldest goes, the newest is the one just written. Giving and taking back
        // the same feedback again and again does not grow the table either.
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(FeedbackDbStatus.Done, (await Repo.AddFeedbackAsync(token, FeedbackTestKit.Feedback(thousandth.Inspection), None)).Status);
            Assert.Equal(FeedbackDbStatus.Done, (await Kit.UndoAsync(token, thousandth.Inspection)).Status);
            Assert.Equal(FeedbackTestKit.KeptUndosPerProject, await Kit.CountUndosAsync(project.ProjectId));
        }

        // Sending an undo again and again writes nothing: the table does not grow and no row leaves it.
        var newest = (long)(await Kit.UndoRowAsync(thousandth.Inspection))["FeedbackId"]!;
        var rows = await Kit.SnapshotAsync();
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(FeedbackDbStatus.Done, (await Repo.UndoFeedbackAsync(token, thousandth.Inspection, newest, None)).Status);
        }

        Assert.Equal(rows, await Kit.SnapshotAsync());

        // An undo whose row has left the newest 1 000 is not answered again: there is no such feedback.
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.NotFound), await Repo.UndoFeedbackAsync(token, oldInspection, oldFeedback, None));
        Assert.Equal(rows, await Kit.SnapshotAsync());

        Assert.True((await Kit.OldestUndosAsync(project.ProjectId, 1))[0] > oldest[1]);
        Assert.Equal(4, await Kit.Dataset.ScalarAsAdminAsync<int>(
            "SELECT COUNT(*) FROM (SELECT TOP (4) InspectionId FROM dbo.FeedbackUndos WHERE ProjectId = @Id ORDER BY UndoId DESC) AS n WHERE n.InspectionId = @Inspection;",
            DatasetTestKit.Int("@Id", project.ProjectId), DatasetTestKit.BigInt("@Inspection", thousandth.Inspection)));
        Assert.Equal(0, await Kit.CountFeedbackOfAsync(thousandth.Inspection));

        // The other project's rows are its own.
        Assert.Equal(2, await Kit.CountUndosAsync(other.ProjectId));
    }

    [SqlFact]
    public async Task The_undo_table_refuses_rows_the_procedure_would_never_write()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var adminId = await Db.GetUserIdAsync(SharedDatabaseFixture.AdminName);
        var project = await Kit.Dataset.CreateProjectAsync(token);


        // Feedback ids of this test alone (the column is unique): far from the ones the procedures and the fill helpers write.
        var id = 700_000_000_000 + Random.Shared.NextInt64(1, 100_000_000_000);
        var (storage, file, mask) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        Task InsertAsync(string values, string files = "NULL, NULL, NULL, NULL") => Kit.Dataset.ExecuteAsAdminAsync(
            "INSERT INTO dbo.FeedbackUndos (ProjectId, FeedbackId, InspectionId, Label, Outcome, ImageId, GivenByUserId, GivenAt, UndoneByUserId, UndoneAt, StorageKey, FileKey, Format, MaskKey) VALUES ("
            + values + ", SYSUTCDATETIME(), " + files + ");",
            DatasetTestKit.Int("@Project", project),
            DatasetTestKit.Int("@User", adminId),
            DatasetTestKit.BigInt("@Id", id),
            DatasetTestKit.UniqueIdentifier("@Storage", storage),
            DatasetTestKit.UniqueIdentifier("@File", file),
            DatasetTestKit.UniqueIdentifier("@Mask", mask));

        // Fixed texts of this test; the ids are parameters.
        const string picture = "@Project, @Id, 1, 'defect', 1, 5, @User, SYSUTCDATETIME(), @User";
        const string noPicture = "@Project, @Id, 1, 'ok', 2, NULL, @User, SYSUTCDATETIME(), @User";
        var refused = new (string Values, string Files, string Constraint)[]
        {
            ("@Project, 0, 1, 'ok', 2, NULL, @User, SYSUTCDATETIME(), @User", "NULL, NULL, NULL, NULL", "CK_FeedbackUndos_FeedbackId"),
            ("@Project, @Id, 0, 'ok', 2, NULL, @User, SYSUTCDATETIME(), @User", "NULL, NULL, NULL, NULL", "CK_FeedbackUndos_InspectionId"),
            ("@Project, @Id, 1, 'good', 2, NULL, @User, SYSUTCDATETIME(), @User", "NULL, NULL, NULL, NULL", "CK_FeedbackUndos_Label"),
            ("@Project, @Id, 1, 'ok ', 2, NULL, @User, SYSUTCDATETIME(), @User", "NULL, NULL, NULL, NULL", "CK_FeedbackUndos_Label"),
            ("@Project, @Id, 1, 'OK', 2, NULL, @User, SYSUTCDATETIME(), @User", "NULL, NULL, NULL, NULL", "CK_FeedbackUndos_Label"),
            ("@Project, @Id, 1, 'ok', 0, NULL, @User, SYSUTCDATETIME(), @User", "NULL, NULL, NULL, NULL", "CK_FeedbackUndos_Outcome"),
            ("@Project, @Id, 1, 'ok', 4, NULL, @User, SYSUTCDATETIME(), @User", "NULL, NULL, NULL, NULL", "CK_FeedbackUndos_Outcome"),
            ("@Project, @Id, 1, 'ok', 1, 0, @User, SYSUTCDATETIME(), @User", "@Storage, @File, 'png', NULL", "CK_FeedbackUndos_ImageId"),
            ("@Project, @Id, 1, 'ok', 2, 5, @User, SYSUTCDATETIME(), @User", "@Storage, @File, 'png', NULL", "CK_FeedbackUndos_Image"),
            ("@Project, @Id, 1, 'ok', 3, 5, @User, SYSUTCDATETIME(), @User", "@Storage, @File, 'png', NULL", "CK_FeedbackUndos_Image"),
            ("2147483647, @Id, 1, 'ok', 2, NULL, @User, SYSUTCDATETIME(), @User", "NULL, NULL, NULL, NULL", "FK_FeedbackUndos_Projects"),
            ("@Project, @Id, 1, 'ok', 2, NULL, 2147483647, SYSUTCDATETIME(), @User", "NULL, NULL, NULL, NULL", "FK_FeedbackUndos_GivenBy"),
            ("@Project, @Id, 1, 'ok', 2, NULL, @User, SYSUTCDATETIME(), 2147483647", "NULL, NULL, NULL, NULL", "FK_FeedbackUndos_UndoneBy"),

            // The file keys: all three exactly when a picture was removed, a mask only with them, a format an image can have.
            (picture, "NULL, NULL, NULL, NULL", "CK_FeedbackUndos_Files"),
            (picture, "NULL, @File, 'png', NULL", "CK_FeedbackUndos_Files"),
            (picture, "@Storage, NULL, 'png', NULL", "CK_FeedbackUndos_Files"),
            (picture, "@Storage, @File, NULL, NULL", "CK_FeedbackUndos_Files"),
            (picture, "NULL, NULL, NULL, @Mask", "CK_FeedbackUndos_Files"),
            (noPicture, "@Storage, @File, 'png', NULL", "CK_FeedbackUndos_Files"),
            (noPicture, "@Storage, NULL, NULL, NULL", "CK_FeedbackUndos_Files"),
            (noPicture, "NULL, NULL, 'png', NULL", "CK_FeedbackUndos_Files"),
            (noPicture, "NULL, NULL, NULL, @Mask", "CK_FeedbackUndos_Files"),
            (picture, "@Storage, @File, 'gif', NULL", "CK_FeedbackUndos_Format"),
            (picture, "@Storage, @File, 'png ', NULL", "CK_FeedbackUndos_Format"),
            (picture, "@Storage, @File, 'PNG', NULL", "CK_FeedbackUndos_Format"),
        };

        var failures = new List<string>();
        foreach (var (values, files, constraint) in refused)
        {
            try
            {
                await InsertAsync(values, files);
                failures.Add($"accepted: {values} / {files}");
            }
            catch (SqlException ex) when (ex.Message.Contains(constraint, StringComparison.Ordinal))
            {
                // Refused by the constraint named: expected.
            }
            catch (SqlException ex)
            {
                failures.Add($"{values} / {files}: {ex.Message}");
            }
        }

        Assert.Empty(failures);
        Assert.Equal(0, await Kit.CountUndosAsync(project));

        // What the procedure writes is accepted: a picture removed (with and without a mask), and none.
        await InsertAsync(picture, "@Storage, @File, 'png', @Mask");
        await InsertAsync(picture.Replace("@Id", "@Id + 1", StringComparison.Ordinal), "@Storage, @File, 'png', NULL");
        await InsertAsync("@Project, @Id + 2, 2, 'ok', 1, NULL, @User, SYSUTCDATETIME(), @User");
        Assert.Equal(3, await Kit.CountUndosAsync(project));

        // A feedback is deleted once: a second undo row for it is refused.
        var twice = await Assert.ThrowsAsync<SqlException>(() => InsertAsync(noPicture));
        Assert.Contains("UQ_FeedbackUndos_Feedback", twice.Message, StringComparison.Ordinal);
        Assert.Equal(3, await Kit.CountUndosAsync(project));
    }

    // ----- internal.ufn_HammingDistance -----

    [SqlFact]
    public async Task The_hamming_distance_matches_a_reference_on_random_pairs_and_edge_values()
    {
        var random = new Random(20261206);
        var pairs = new List<(long A, long B)>
        {
            (0, 0), (0, -1), (-1, -1), (long.MinValue, 0), (long.MinValue, long.MaxValue), (long.MaxValue, 0),
            (-1, long.MinValue), (1, -2), (0x5555_5555_5555_5555, unchecked((long)0xAAAA_AAAA_AAAA_AAAA)),
            (FeedbackTestKit.DatasetHash, ~FeedbackTestKit.DatasetHash), (4_294_967_295, 4_294_967_296), (-4_294_967_296, 4_294_967_295),
        };
        for (var i = 0; i < 4000; i++)
        {
            var a = random.NextInt64(long.MinValue, long.MaxValue);
            var b = i % 4 switch
            {
                0 => random.NextInt64(long.MinValue, long.MaxValue),
                1 => a ^ (1L << random.Next(64)),
                2 => a ^ random.NextInt64(0, 1L << 8) << random.Next(56),
                _ => -a,
            };
            pairs.Add((a, b));
        }

        var json = JsonSerializer.Serialize(pairs.Select(p => new[] { p.A.ToString(CultureInfo.InvariantCulture), p.B.ToString(CultureInfo.InvariantCulture) }));
        var rows = await Kit.Dataset.RowsAsAdminAsync(
            """
            SELECT CAST(j.[key] AS int),
                   internal.ufn_HammingDistance(CAST(JSON_VALUE(j.[value], '$[0]') AS bigint), CAST(JSON_VALUE(j.[value], '$[1]') AS bigint))
            FROM OPENJSON(@Pairs) AS j
            ORDER BY CAST(j.[key] AS int);
            """,
            new SqlParameter("@Pairs", SqlDbType.NVarChar, -1) { Value = json });

        Assert.Equal(pairs.Count, rows.Count);
        var failures = rows.Where(r => (int)r[1]! != BitOperations.PopCount((ulong)(pairs[(int)r[0]!].A ^ pairs[(int)r[0]!].B)))
            .Select(r => $"{pairs[(int)r[0]!].A} {pairs[(int)r[0]!].B}: {r[1]}")
            .Take(20)
            .ToList();
        Assert.Empty(failures);

        var nulls = await Kit.Dataset.RowsAsAdminAsync("SELECT internal.ufn_HammingDistance(NULL, 1), internal.ufn_HammingDistance(1, NULL);");
        Assert.Equal([null, null], nulls[0]);
    }

    // ----- Migration -----

    /// <summary>
    /// A database at schema 7 refuses migration 009; brought to 8 with projects, a Champion and
    /// inspections, it is brought to 9 by applying 009 alone, as db/setup.ps1 does: every project
    /// gets the threshold 50, nothing else changes, and the new procedures work on the old data.
    /// </summary>
    [SqlFact]
    public async Task Migration_009_upgrades_a_populated_version_8_database_and_is_refused_before_008()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10, upToMigration: 7);
        using (var setup = database.CreateApp())
        {
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateFirstAdminAsync("Upg9.Admin", "upgrade nine admin pass"));
        }

        var kit = new FeedbackTestKit(database);
        var token = await kit.Dataset.TokenAsync("Upg9.Admin", "upgrade nine admin pass");
        var project = await kit.Inspection.ProjectWithChampionAsync(token);
        var archived = await kit.Dataset.CreateProjectAsync(token);
        Assert.Equal(DatasetDbStatus.Done, await kit.Dataset.Repository.SetProjectArchivedAsync(token, archived, true, None));
        var inspection = await kit.InspectAsync(token, project);

        // 009 is refused before 008, and changes nothing.
        var early = await Assert.ThrowsAsync<SqlException>(() => database.ApplyMigrationAsync(9));
        Assert.Contains("requires migration 008", early.Message, StringComparison.Ordinal);
        Assert.Equal(7, await kit.Dataset.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));
        Assert.Equal(0, await kit.Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name IN ('FeedbackItems', 'Retrainings');"));

        await database.ApplyMigrationAsync(8);
        var modelsBefore = await kit.Training.SnapshotAsync();
        var inspectionsBefore = await kit.Inspection.SnapshotAsync();
        var imagesBefore = await kit.Dataset.SnapshotAsync();
        async Task<string> WithoutThresholdAsync(Func<Task<string>> snapshot) =>
            System.Text.RegularExpressions.Regex.Replace(await snapshot(), ",\"RetrainThreshold\":[0-9]+", string.Empty);

        await database.ApplyMigrationAsync(9);
        Assert.Equal(9, await kit.Dataset.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));

        // This build is written against a later schema: it reports a version 9 database as not up to date.
        using (var app = database.CreateApp())
        {
            Assert.Equal(new Core.App.DatabaseState(Core.App.DatabaseStatus.SchemaMismatch, 9), await app.AppState.GetDatabaseStateAsync());
        }

        // The old data is intact; every project, the archived one too, has the threshold 50.
        Assert.Equal(modelsBefore, await WithoutThresholdAsync(kit.Training.SnapshotAsync));
        Assert.Equal(imagesBefore, await WithoutThresholdAsync(kit.Dataset.SnapshotAsync));
        Assert.Equal(inspectionsBefore, await kit.Inspection.SnapshotAsync());
        Assert.Equal(0, await kit.Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Projects WHERE RetrainThreshold <> 50;"));

        // The new procedures work on the old data.
        var added = await kit.Repository.AddFeedbackAsync(token, FeedbackTestKit.Feedback(inspection), None);
        Assert.Equal((FeedbackDbStatus.Done, FeedbackDbOutcome.Added, 1, 50), (added.Status, added.Outcome!.Value, added.PendingCount!.Value, added.RetrainThreshold!.Value));
        Assert.Equal((1, false), (Assert.Single((await kit.Repository.ListRetrainingQueueAsync(token, None)).Projects).PendingCount, false));
        var begun = await kit.Repository.BeginRetrainingAsync(token, project.ProjectId, RetrainingDbTrigger.Admin, None);
        Assert.Equal((FeedbackDbStatus.Done, 1), (begun.Status, begun.FeedbackCount!.Value));
        Assert.Equal(FeedbackDbStatus.Archived, await kit.Repository.SetRetrainThresholdAsync(token, archived, 5, None));

        // Applying it again is refused, and changes nothing.
        var ex = await Assert.ThrowsAsync<SqlException>(() => database.ApplyMigrationAsync(9));
        Assert.Contains("already been applied", ex.Message, StringComparison.Ordinal);
        Assert.Equal(9, await kit.Dataset.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));
        Assert.Equal(1, await kit.Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Retrainings;"));
    }

    /// <summary>
    /// A database at schema 9 refuses migration 011; brought to 10 and holding feedback given
    /// under 10 (a pending picture with a mask, one a re-training took, one that was not added),
    /// it is brought to 11 by applying 011 alone, as db/setup.ps1 does: no row changes, and the
    /// feedback given before the upgrade is taken back by the new procedure, by its rules. Under
    /// 10 a second feedback is refused without naming the first; under 11 it names it.
    /// </summary>
    [SqlFact]
    public async Task Migration_011_upgrades_a_populated_version_10_database_and_is_refused_before_010()
    {
        const string version = "SELECT MAX(Version) FROM dbo.SchemaVersion;";
        const string newObjects = "SELECT COUNT(*) FROM sys.objects WHERE name IN (N'FeedbackUndos', N'usp_Feedback_Undo');";
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10, upToMigration: 9);
        using (var setup = database.CreateApp())
        {
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateFirstAdminAsync("Upg11.Admin", "upgrade eleven admin pass"));
            Assert.Equal(LoginStatus.Success, (await setup.Auth.LoginAsync("Upg11.Admin", "upgrade eleven admin pass")).Status);
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateUserAsync("Upg11.Operator", "upgrade eleven operator pass", Role.Operator));
        }

        var kit = new FeedbackTestKit(database);
        var token = await kit.Dataset.TokenAsync("Upg11.Admin", "upgrade eleven admin pass");
        var op = await kit.Dataset.TokenAsync("Upg11.Operator", "upgrade eleven operator pass");

        // 011 is refused before 010, and changes nothing.
        var early = await Assert.ThrowsAsync<SqlException>(() => database.ApplyMigrationAsync(11));
        Assert.Contains("requires migration 010", early.Message, StringComparison.Ordinal);
        Assert.Equal(9, await kit.Dataset.ScalarAsAdminAsync<int>(version));
        Assert.Equal(0, await kit.Dataset.ScalarAsAdminAsync<int>(newObjects));

        // Under 10: a picture a re-training took, then a pending one with a mask and one not added.
        await database.ApplyMigrationAsync(10);
        var project = await kit.Inspection.ProjectWithChampionAsync(token);
        var taken = await kit.ConfirmedAsync(op, project);
        Assert.Equal(FeedbackDbStatus.Done, await kit.Repository.FinishRetrainingAsync(token, await kit.BeginAsync(token, project.ProjectId), RetrainingDbState.Cancelled, null, None));
        var pending = await kit.ConfirmedAsync(op, project, withMask: true);
        var notAdded = await kit.InspectAsync(op, project);
        Assert.Equal(FeedbackDbOutcome.NearTestImage, (await kit.Repository.AddFeedbackAsync(op, FeedbackTestKit.Feedback(notAdded, hash: FeedbackTestKit.DatasetHash), None)).Outcome);

        // Under 10 the refusal of a second feedback names nothing (the procedure of 009).
        var refusedUnder10 = await database.CallAsAppAllAsync(FeedbackTestKit.Add, new FeedbackAddArgs(op, taken.Inspection).ToParameters());
        Assert.Equal(((byte)3, null), ((byte)refusedUnder10[0][0]["Status"]!, refusedUnder10[0][0]["FeedbackId"]));

        // This build is written against 11: it reports a version 10 database as not up to date.
        using (var app = database.CreateApp())
        {
            Assert.Equal(new Core.App.DatabaseState(Core.App.DatabaseStatus.SchemaMismatch, 10), await app.AppState.GetDatabaseStateAsync());
        }

        async Task<string> EverythingAsync() => string.Join(
            "\n",
            await kit.Training.SnapshotAsync(),
            await kit.Inspection.SnapshotAsync(),
            await kit.Dataset.SnapshotAsync(),
            await kit.Dataset.ScalarAsAdminAsync<string>("SELECT CONCAT(COUNT_BIG(*), ':', CHECKSUM_AGG(BINARY_CHECKSUM(*))) FROM dbo.FeedbackItems;"),
            await kit.Dataset.ScalarAsAdminAsync<string>("SELECT CONCAT(COUNT_BIG(*), ':', CHECKSUM_AGG(BINARY_CHECKSUM(*))) FROM dbo.Retrainings;"),
            await kit.Dataset.ScalarAsAdminAsync<string>("SELECT CONCAT(COUNT_BIG(*), ':', CHECKSUM_AGG(BINARY_CHECKSUM(*))) FROM dbo.Annotations;"));
        var before = await EverythingAsync();

        await database.ApplyMigrationAsync(11);
        Assert.Equal(11, await kit.Dataset.ScalarAsAdminAsync<int>(version));
        Assert.Equal(2, await kit.Dataset.ScalarAsAdminAsync<int>(newObjects));
        using (var app = database.CreateApp())
        {
            // This build is written against 12 (migration 012): version 11 is not up to date either.
            Assert.Equal(new Core.App.DatabaseState(Core.App.DatabaseStatus.SchemaMismatch, 11), await app.AppState.GetDatabaseStateAsync());
        }

        // No row changed; the new table is empty and the application login has no right on it.
        Assert.Equal(before, await EverythingAsync());
        Assert.Equal(0, await kit.Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.FeedbackUndos;"));
        Assert.Equal(0, await kit.Dataset.ScalarAsAdminAsync<int>(
            "SELECT COUNT(*) FROM sys.database_permissions WHERE class = 1 AND major_id = OBJECT_ID(N'dbo.FeedbackUndos');"));

        // The feedback given under 10 is taken back under 11, by the rules of 011.
        var storageKey = await kit.Dataset.ScalarAsAdminAsync<Guid>("SELECT StorageKey FROM dbo.Projects WHERE ProjectId = @Id;", DatasetTestKit.Int("@Id", project.ProjectId));
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.Conflict), await kit.Repository.UndoFeedbackAsync(op, taken.Inspection, taken.Added.FeedbackId!.Value, None));
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.NotOwner), await kit.UndoAsync(op, await AdminFeedbackAsync()));
        Assert.Equal(
            new UndoFeedbackRecord(FeedbackDbStatus.Done, storageKey, pending.Sent.FileKey, ImageFormat.Png, pending.Sent.MaskKey, 1, FeedbackDbRules.DefaultRetrainThreshold),
            await kit.Repository.UndoFeedbackAsync(op, pending.Inspection, pending.Added.FeedbackId!.Value, None));
        Assert.Equal(new UndoFeedbackRecord(FeedbackDbStatus.Done, PendingCount: 1, RetrainThreshold: FeedbackDbRules.DefaultRetrainThreshold), await kit.UndoAsync(token, notAdded));
        Assert.Equal((0, 1), (await kit.CountImageAsync(pending.Added.ImageId!.Value), await kit.CountImageAsync(taken.Added.ImageId!.Value)));
        Assert.Equal(2, await kit.CountUndosAsync(project.ProjectId));

        // The procedures of 009 go on as before: the inspection is confirmed again. The one
        // answer 011 changed: a second feedback is refused with the id of the one it has.
        var again = await kit.Repository.AddFeedbackAsync(op, FeedbackTestKit.Feedback(pending.Inspection), None);
        Assert.Equal(FeedbackDbOutcome.Added, again.Outcome);
        Assert.True(again.FeedbackId > pending.Added.FeedbackId);
        Assert.Equal(new AddFeedbackRecord(FeedbackDbStatus.Duplicate, again.FeedbackId), await kit.Repository.AddFeedbackAsync(token, FeedbackTestKit.Feedback(pending.Inspection), None));
        Assert.Equal(new AddFeedbackRecord(FeedbackDbStatus.Duplicate, taken.Added.FeedbackId), await kit.Repository.AddFeedbackAsync(op, FeedbackTestKit.Feedback(taken.Inspection), None));

        // Applying it again is refused, and changes nothing.
        var ex = await Assert.ThrowsAsync<SqlException>(() => database.ApplyMigrationAsync(11));
        Assert.Contains("already been applied", ex.Message, StringComparison.Ordinal);
        Assert.Equal(11, await kit.Dataset.ScalarAsAdminAsync<int>(version));
        Assert.Equal(2, await kit.CountUndosAsync(project.ProjectId));
        SessionContext.Zero(op);

        // A pending picture confirmed by the Admin, after the upgrade.
        async Task<long> AdminFeedbackAsync() => (await kit.ConfirmedAsync(token, project)).Inspection;
    }
}

/// <summary>Direct-call arguments of <c>app.usp_Feedback_Add</c>; <see cref="NullParameter"/> sends that one parameter as NULL.</summary>
internal sealed record FeedbackAddArgs(byte[]? SessionToken, long? InspectionId)
{
    /// <summary>The parameters that may never be NULL.</summary>
    public static readonly string[] Required = ["@InspectionId", "@Label", "@FileKey", "@Sha256", "@PerceptualHash", "@FileSize"];

    public string? Label { get; init; } = "ok";

    public Guid? FileKey { get; init; } = Guid.NewGuid();

    public byte[]? Sha256 { get; init; } = RandomNumberGenerator.GetBytes(32);

    public long? PerceptualHash { get; init; } = ~FeedbackTestKit.DatasetHash;

    public long? FileSize { get; init; } = 1_000;

    public string? NullParameter { get; init; }

    public SqlParameter[] ToParameters()
    {
        SqlParameter[] parameters =
        [
            DatasetTestKit.Token(SessionToken),
            DatasetTestKit.BigInt("@InspectionId", InspectionId),
            DatasetTestKit.VarChar("@Label", Label),
            DatasetTestKit.UniqueIdentifier("@FileKey", FileKey),
            DatasetTestKit.Binary("@Sha256", Sha256),
            DatasetTestKit.BigInt("@PerceptualHash", PerceptualHash),
            DatasetTestKit.BigInt("@FileSize", FileSize),
            DatasetTestKit.UniqueIdentifier("@MaskKey", null),
            DatasetTestKit.Binary("@MaskSha256", null),
            DatasetTestKit.Int("@DefectPixels", null),
        ];

        foreach (var p in parameters.Where(p => p.ParameterName == NullParameter))
        {
            p.Value = DBNull.Value;
        }

        return parameters;
    }
}

/// <summary>Direct-call arguments of <c>app.usp_Retraining_Complete</c>; <see cref="NullParameter"/> sends that one parameter as NULL.</summary>
internal sealed record RetrainingCompleteArgs(byte[]? SessionToken, long? RetrainingId, long? ChallengerModelId)
{
    /// <summary>The parameters that may never be NULL (the AUROC may).</summary>
    public static readonly string[] Required =
    [
        "@RetrainingId", "@ChallengerModelId", "@ChampionTruePositives", "@ChampionFalseNegatives", "@ChampionFalsePositives",
        "@ChampionTrueNegatives", "@ChampionReport",
    ];

    public string? NullParameter { get; init; }

    /// <summary>The Champion's matrix; the default equals the challenger of <see cref="FeedbackTestKit.ChallengerAsync"/> (kept, not better).</summary>
    public ConfusionCounts Champion { get; init; } = new(1, 0, 1, 0);

    public SqlParameter[] ToParameters()
    {
        SqlParameter[] parameters =
        [
            DatasetTestKit.Token(SessionToken),
            DatasetTestKit.BigInt("@RetrainingId", RetrainingId),
            DatasetTestKit.BigInt("@ChallengerModelId", ChallengerModelId),
            DatasetTestKit.Int("@ChampionTruePositives", Champion.TruePositives),
            DatasetTestKit.Int("@ChampionFalseNegatives", Champion.FalseNegatives),
            DatasetTestKit.Int("@ChampionFalsePositives", Champion.FalsePositives),
            DatasetTestKit.Int("@ChampionTrueNegatives", Champion.TrueNegatives),
            new SqlParameter("@ChampionAurocPermyriad", SqlDbType.SmallInt) { Value = (short)9000 },
            new SqlParameter("@ChampionReport", SqlDbType.NVarChar, -1) { Value = "{}" },
        ];

        foreach (var p in parameters.Where(p => p.ParameterName == NullParameter))
        {
            p.Value = DBNull.Value;
        }

        return parameters;
    }
}

/// <summary>A confusion matrix: true positives, false negatives, false positives, true negatives (positive = DEFECT).</summary>
internal readonly record struct ConfusionCounts(int TruePositives, int FalseNegatives, int FalsePositives, int TrueNegatives);

/// <summary>Shared by the feedback tests: the repository under test, helpers and inspection as the server administrator.</summary>
internal sealed class FeedbackTestKit
{
    public const string Add = "app.usp_Feedback_Add";
    public const string QueueList = "app.usp_Retraining_Queue_List";
    public const string SetThreshold = "app.usp_Retraining_SetThreshold";
    public const string Begin = "app.usp_Retraining_Begin";
    public const string Finish = "app.usp_Retraining_Finish";
    public const string Complete = "app.usp_Retraining_Complete";
    public const string List = "app.usp_Retraining_List";

    /// <summary>Migration 011.</summary>
    public const string Undo = "app.usp_Feedback_Undo";

    /// <summary>Any active user may call these three.</summary>
    public static readonly string[] UserProcedures = [Add, QueueList, Undo];

    /// <summary>These need an Admin session.</summary>
    public static readonly string[] AdminProcedures = [SetThreshold, Begin, Finish, Complete, List];

    /// <summary>The seven procedures of migration 009 and the one of 011.</summary>
    public static readonly string[] Procedures = [.. UserProcedures, .. AdminProcedures];

    /// <summary>The perceptual hash of every image <see cref="DatasetTestKit.NewImage"/> makes (train and test).</summary>
    public const long DatasetHash = 0x0123_4567_89AB_CDEF;

    public const int MaxImagesPerProject = 20_000;
    public const int KeptFeedbackPerProject = 10_000;
    public const int KeptRetrainingsPerProject = 50;
    public const int KeptUndosPerProject = 1_000;

    /// <summary>An id no feedback has: far above any identity a test database reaches, far below the rows the fill helpers write.</summary>
    public const long NoFeedbackId = 900_000_000_000;

    private static readonly string[] SnapshotTables =
    [
        "dbo.Projects", "dbo.Images", "dbo.Annotations", "dbo.TrainingRuns", "dbo.Models", "dbo.FeedbackItems", "dbo.Retrainings",
        "dbo.FeedbackUndos",
    ];

    public FeedbackTestKit(SqlTestDatabase db)
    {
        Inspection = new InspectionTestKit(db);
        Sql = new SqlAuthRepository(new SqlConnectionFactory(Options.Create(new DatabaseOptions { ConnectionString = db.AppConnectionString })));
    }

    public InspectionTestKit Inspection { get; }

    public TrainingTestKit Training => Inspection.Training;

    public DatasetTestKit Dataset => Inspection.Dataset;

    internal SqlAuthRepository Sql { get; }

    internal IFeedbackRepository Repository => Sql;

    /// <summary>A hash more than 5 bits away from <see cref="DatasetHash"/>, different on every call.</summary>
    public static long FarHash()
    {
        while (true)
        {
            var hash = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8));
            if (BitOperations.PopCount((ulong)(hash ^ DatasetHash)) > 8)
            {
                return hash;
            }
        }
    }

    /// <summary>A feedback with a picture far from every dataset picture, OK, without a mask.</summary>
    internal static NewFeedback Feedback(long inspectionId, bool isDefect = false, long? hash = null) =>
        new(inspectionId, isDefect, Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), hash ?? FarHash(), 50_000, null, null, null);

    /// <summary>The same feedback as a defect with a mask.</summary>
    internal static NewFeedback WithMask(NewFeedback feedback) =>
        feedback with { IsDefect = true, MaskKey = Guid.NewGuid(), MaskSha256 = RandomNumberGenerator.GetBytes(32), DefectPixels = 120 };

    /// <summary>Records an inspection of the project's Champion and returns its id.</summary>
    internal async Task<long> InspectAsync(byte[] token, InspectedProject project, bool defect = false, string? name = null)
    {
        var sent = defect ? InspectionTestKit.Defect(project.ProjectId, project.ChampionKey) : InspectionTestKit.Ok(project.ProjectId, project.ChampionKey);
        if (name is not null)
        {
            sent = sent with { Source = InspectionDbSource.Folder, OriginalName = name };
        }

        var added = await Inspection.Repository.AddInspectionAsync(token, sent, CancellationToken.None);
        Assert.Equal(InspectionDbStatus.Done, added.Status);
        return added.InspectionId!.Value;
    }

    /// <summary>A new inspection confirmed with a picture that is added to the training part.</summary>
    internal async Task<AddFeedbackRecord> AddedAsync(byte[] token, InspectedProject project)
    {
        var added = await Repository.AddFeedbackAsync(token, Feedback(await InspectAsync(token, project)), CancellationToken.None);
        Assert.Equal((FeedbackDbStatus.Done, FeedbackDbOutcome.Added), (added.Status, added.Outcome!.Value));
        return added;
    }

    /// <summary>A new inspection confirmed with a picture that is added to the training part: its id, what was sent and the answer.</summary>
    internal async Task<(long Inspection, NewFeedback Sent, AddFeedbackRecord Added)> ConfirmedAsync(byte[] token, InspectedProject project, bool withMask = false)
    {
        var inspection = await InspectAsync(token, project);
        var sent = withMask ? WithMask(Feedback(inspection)) : Feedback(inspection);
        var added = await Repository.AddFeedbackAsync(token, sent, CancellationToken.None);
        Assert.Equal((FeedbackDbStatus.Done, FeedbackDbOutcome.Added), (added.Status, added.Outcome!.Value));
        return (inspection, sent, added);
    }

    /// <summary>The id of the feedback the inspection has now; <see cref="NoFeedbackId"/> when it has none.</summary>
    public Task<long> FeedbackIdAsync(long inspectionId) => Dataset.ScalarAsAdminAsync<long>(
        "SELECT ISNULL((SELECT FeedbackId FROM dbo.FeedbackItems WHERE InspectionId = @Id), @None);",
        DatasetTestKit.BigInt("@Id", inspectionId),
        DatasetTestKit.BigInt("@None", NoFeedbackId));

    /// <summary>
    /// Takes back the feedback the inspection has now, named as a page that has just been told
    /// about it would name it (an inspection without a feedback: an id that names none).
    /// </summary>
    internal async Task<UndoFeedbackRecord> UndoAsync(byte[] token, long inspectionId) =>
        await Repository.UndoFeedbackAsync(token, inspectionId, await FeedbackIdAsync(inspectionId), CancellationToken.None);

    /// <summary>The undo procedure called directly: its status alone.</summary>
    public Task<byte> UndoStatusAsync(byte[]? token, long? inspectionId, long? feedbackId) => Dataset.StatusAsync(
        Undo, DatasetTestKit.Token(token), DatasetTestKit.BigInt("@InspectionId", inspectionId), DatasetTestKit.BigInt("@FeedbackId", feedbackId));

    /// <summary>A feedback with the given hash, added; the group its image joined.</summary>
    internal async Task<Guid> GroupOfFeedbackAsync(byte[] token, InspectedProject project, long hash)
    {
        var added = await Repository.AddFeedbackAsync(token, Feedback(await InspectAsync(token, project), hash: hash), CancellationToken.None);
        Assert.Equal(FeedbackDbOutcome.Added, added.Outcome);
        return await Dataset.ScalarAsAdminAsync<Guid>("SELECT GroupKey FROM dbo.Images WHERE ImageId = @Id;", DatasetTestKit.BigInt("@Id", added.ImageId));
    }

    public Task<int> GroupSizeAsync(int projectId, Guid group) => Dataset.ScalarAsAdminAsync<int>(
        "SELECT COUNT(*) FROM dbo.Images WHERE ProjectId = @Id AND GroupKey = @Group;", DatasetTestKit.Int("@Id", projectId), DatasetTestKit.UniqueIdentifier("@Group", group));

    /// <summary>Adds an OK image with the given hash and group through the dataset procedure.</summary>
    internal async Task<long> AddImageAsync(byte[] token, int projectId, long hash, Guid group, DatasetSplit split)
    {
        var added = await Dataset.Repository.AddImageAsync(token, DatasetTestKit.NewImage(projectId, split) with { PerceptualHash = unchecked((ulong)hash), GroupKey = group }, CancellationToken.None);
        Assert.Equal(DatasetDbStatus.Done, added.Status);
        return added.ImageId!.Value;
    }

    /// <summary>A project with a Champion and, besides its own, the given number of extra OK and defect test pictures.</summary>
    internal async Task<InspectedProject> ProjectWithTestSetAsync(byte[] token, int testOk, int testDefect)
    {
        var project = await Inspection.ProjectWithChampionAsync(token);
        for (var i = 1; i < testOk; i++)
        {
            await AddImageAsync(token, project.ProjectId, DatasetHash, Guid.NewGuid(), DatasetSplit.Test);
        }

        for (var i = 1; i < testDefect; i++)
        {
            var added = await Dataset.Repository.AddImageAsync(token, DatasetTestKit.NewImage(project.ProjectId, DatasetSplit.Test) with { Label = ImageLabel.Defect }, CancellationToken.None);
            Assert.Equal(DatasetDbStatus.Done, added.Status);
        }

        return project;
    }

    /// <summary>Begins a re-training as asked by an Admin; it must be accepted.</summary>
    internal async Task<long> BeginAsync(byte[] token, int projectId)
    {
        var begun = await Repository.BeginRetrainingAsync(token, projectId, RetrainingDbTrigger.Admin, CancellationToken.None);
        Assert.Equal(FeedbackDbStatus.Done, begun.Status);
        return begun.RetrainingId!.Value;
    }

    /// <summary>
    /// Evaluates the dataset, trains and completes a run whose model becomes the challenger, with
    /// the given matrix (by default every defect found and one OK picture rejected).
    /// </summary>
    internal async Task<long> ChallengerAsync(byte[] token, int projectId, ConfusionCounts? counts = null)
    {
        await Training.EvaluateAsync(token, projectId, EvaluationDbVerdict.Green);
        var run = await Training.StartAsync(token, projectId);
        var completed = TrainingTestKit.Completed(run.TrainingRunId!.Value, run.Counts!);
        if (counts is { } c)
        {
            completed = completed with { TruePositives = c.TruePositives, FalseNegatives = c.FalseNegatives, FalsePositives = c.FalsePositives, TrueNegatives = c.TrueNegatives };
        }

        var model = await Training.Repository.CompleteTrainingRunAsync(token, completed, CancellationToken.None);
        Assert.Equal((DatasetDbStatus.Done, ModelDbState.Challenger), (model.Status, model.State!.Value));
        return model.ModelId!.Value;
    }

    /// <summary>Parameters of the right types and shapes for each procedure, with the given token and ids.</summary>
    public static SqlParameter[] WellFormedParameters(string procedure, byte[]? token, int projectId = int.MaxValue, long id = long.MaxValue, long feedbackId = NoFeedbackId) => procedure switch
    {
        Add => new FeedbackAddArgs(token, id).ToParameters(),
        QueueList => [DatasetTestKit.Token(token)],
        SetThreshold => [DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", projectId), DatasetTestKit.Int("@Threshold", 10)],
        Begin => [DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", projectId), DatasetTestKit.TinyInt("@Trigger", 2)],
        Finish =>
        [
            DatasetTestKit.Token(token), DatasetTestKit.BigInt("@RetrainingId", id), DatasetTestKit.VarChar("@State", "cancelled"),
            DatasetTestKit.NVarChar("@ReasonCode", null),
        ],
        Complete => new RetrainingCompleteArgs(token, id, long.MaxValue).ToParameters(),
        List => [DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", projectId)],
        Undo => [DatasetTestKit.Token(token), DatasetTestKit.BigInt("@InspectionId", id), DatasetTestKit.BigInt("@FeedbackId", feedbackId)],
        _ => throw new ArgumentOutOfRangeException(nameof(procedure), procedure, "Unknown procedure."),
    };

    // ----- Inspection as the server administrator -----

    /// <summary>Count, highest key and checksum of every table a procedure here may write: equal snapshots mean nothing was written.</summary>
    public async Task<string> SnapshotAsync()
    {
        var parts = new List<string>();
        foreach (var table in SnapshotTables)
        {
            // Table names come from the fixed list above.
            parts.Add(table + " " + await Dataset.ScalarAsAdminAsync<string>($"SELECT CONCAT(COUNT_BIG(*), ':', CHECKSUM_AGG(BINARY_CHECKSUM(*))) FROM {table};"));
        }

        return string.Join("\n", parts);
    }

    /// <summary>One row by column name; it must exist.</summary>
    public async Task<IReadOnlyDictionary<string, object?>> RowAsync(string sql, params SqlParameter[] parameters)
    {
        var connection = new SqlConnection(Dataset.AdminConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            using var command = new SqlCommand(sql, connection);
            command.Parameters.AddRange(parameters);
            using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync(), "The row does not exist.");
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            return row;
        }
    }

    public Task<IReadOnlyDictionary<string, object?>> FeedbackRowAsync(long inspectionId) =>
        RowAsync("SELECT * FROM dbo.FeedbackItems WHERE InspectionId = @Id;", DatasetTestKit.BigInt("@Id", inspectionId));

    public Task<IReadOnlyDictionary<string, object?>> RetrainingRowAsync(long retrainingId) =>
        RowAsync("SELECT * FROM dbo.Retrainings WHERE RetrainingId = @Id;", DatasetTestKit.BigInt("@Id", retrainingId));

    public Task<string> ImageNameAsync(long imageId) =>
        Dataset.ScalarAsAdminAsync<string>("SELECT OriginalName FROM dbo.Images WHERE ImageId = @Id;", DatasetTestKit.BigInt("@Id", imageId));

    public Task<int> PendingAsync(int projectId) => Dataset.ScalarAsAdminAsync<int>(
        "SELECT COUNT(*) FROM dbo.FeedbackItems WHERE ProjectId = @Id AND Outcome = 1 AND ImageId IS NOT NULL AND RetrainingId IS NULL;", DatasetTestKit.Int("@Id", projectId));

    public Task<int> CountFeedbackAsync(int projectId) =>
        Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.FeedbackItems WHERE ProjectId = @Id;", DatasetTestKit.Int("@Id", projectId));

    public Task<int> CountUndosAsync(int projectId) =>
        Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.FeedbackUndos WHERE ProjectId = @Id;", DatasetTestKit.Int("@Id", projectId));

    /// <summary>The newest undo row of an inspection; it must exist.</summary>
    public Task<IReadOnlyDictionary<string, object?>> UndoRowAsync(long inspectionId) =>
        RowAsync("SELECT TOP (1) * FROM dbo.FeedbackUndos WHERE InspectionId = @Id ORDER BY UndoId DESC;", DatasetTestKit.BigInt("@Id", inspectionId));

    public Task<int> CountImageAsync(long imageId) =>
        Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Images WHERE ImageId = @Id;", DatasetTestKit.BigInt("@Id", imageId));

    public Task<int> CountFeedbackOfAsync(long inspectionId) =>
        Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.FeedbackItems WHERE InspectionId = @Id;", DatasetTestKit.BigInt("@Id", inspectionId));

    public Task<int> CountRetrainingsAsync(int projectId) =>
        Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Retrainings WHERE ProjectId = @Id;", DatasetTestKit.Int("@Id", projectId));

    /// <summary>The state of every model of the project, by id.</summary>
    public async Task<Dictionary<long, string>> ModelStatesAsync(int projectId) =>
        (await Dataset.RowsAsAdminAsync("SELECT ModelId, State FROM dbo.Models WHERE ProjectId = @Id;", DatasetTestKit.Int("@Id", projectId)))
            .ToDictionary(static r => (long)r[0]!, static r => (string)r[1]!);

    public async Task<long[]> OldestFeedbackAsync(int projectId, int count) =>
        [.. (await Dataset.RowsAsAdminAsync("SELECT TOP (@Count) FeedbackId FROM dbo.FeedbackItems WHERE ProjectId = @Id ORDER BY FeedbackId;",
            DatasetTestKit.Int("@Count", count), DatasetTestKit.Int("@Id", projectId))).Select(static r => (long)r[0]!)];

    public async Task<long[]> OldestRetrainingsAsync(int projectId, int count) =>
        [.. (await Dataset.RowsAsAdminAsync("SELECT TOP (@Count) RetrainingId FROM dbo.Retrainings WHERE ProjectId = @Id ORDER BY RetrainingId;",
            DatasetTestKit.Int("@Count", count), DatasetTestKit.Int("@Id", projectId))).Select(static r => (long)r[0]!)];

    /// <summary>Fills the project with training images, directly, up to <paramref name="total"/> images.</summary>
    public async Task FillImagesAsync(int projectId, int total)
    {
        var adminId = await Dataset.Db.GetUserIdAsync(SharedDatabaseFixture.AdminName);
        await Dataset.ExecuteAsAdminAsync(
            """
            DECLARE @Count int = @Total - (SELECT COUNT(*) FROM dbo.Images WHERE ProjectId = @ProjectId);
            DECLARE @Salt nvarchar(36) = CONVERT(nvarchar(36), NEWID());
            WITH n AS (SELECT TOP (@Count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b)
            INSERT INTO dbo.Images (ProjectId, FileKey, Format, OriginalName, Label, Source, Split, Sha256, PerceptualHash, GroupKey,
                                    Width, Height, FileSize, CreatedByUserId, CreatedAt)
            SELECT @ProjectId, NEWID(), 'png', N'fill.png', 'ok', 'file', 'train', HASHBYTES('SHA2_256', CONCAT(@Salt, N':', i)), i, NEWID(),
                   64, 64, 100, @UserId, SYSUTCDATETIME()
            FROM n;
            """,
            DatasetTestKit.Int("@Total", total),
            DatasetTestKit.Int("@ProjectId", projectId),
            DatasetTestKit.Int("@UserId", adminId));
    }

    /// <summary>Writes <paramref name="count"/> feedback rows (not added, no image), older than any test writes, directly.</summary>
    public async Task FillFeedbackAsync(int projectId, int count)
    {
        var adminId = await Dataset.Db.GetUserIdAsync(SharedDatabaseFixture.AdminName);
        await Dataset.ExecuteAsAdminAsync(
            """
            DECLARE @Base bigint = (SELECT ISNULL(MAX(InspectionId), 0) FROM dbo.FeedbackItems) + 1000000000000;
            WITH n AS (SELECT TOP (@Count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b)
            INSERT INTO dbo.FeedbackItems (ProjectId, InspectionId, Label, PredictedDefect, ModelVersion, Outcome, ImageId, RetrainingId, UserId, CreatedAt)
            SELECT @ProjectId, @Base + i, 'ok', 0, 1, 2, NULL, NULL, @UserId, DATEADD(day, -1, SYSUTCDATETIME())
            FROM n
            ORDER BY i;
            """,
            DatasetTestKit.Int("@Count", count),
            DatasetTestKit.Int("@ProjectId", projectId),
            DatasetTestKit.Int("@UserId", adminId));
    }

    /// <summary>Writes <paramref name="count"/> undo rows of the project (feedback that had added no picture), directly.</summary>
    public async Task FillUndosAsync(int projectId, int count)
    {
        var adminId = await Dataset.Db.GetUserIdAsync(SharedDatabaseFixture.AdminName);
        await Dataset.ExecuteAsAdminAsync(
            """
            DECLARE @Base bigint = (SELECT ISNULL(MAX(InspectionId), 0) FROM dbo.FeedbackUndos) + 1000000000000;
            WITH n AS (SELECT TOP (@Count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b)
            INSERT INTO dbo.FeedbackUndos (ProjectId, FeedbackId, InspectionId, Label, Outcome, ImageId, GivenByUserId, GivenAt, UndoneByUserId, UndoneAt)
            SELECT @ProjectId, @Base + i, @Base + i, 'ok', 2, NULL, @UserId, DATEADD(day, -2, SYSUTCDATETIME()), @UserId, DATEADD(day, -1, SYSUTCDATETIME())
            FROM n
            ORDER BY i;
            """,
            DatasetTestKit.Int("@Count", count),
            DatasetTestKit.Int("@ProjectId", projectId),
            DatasetTestKit.Int("@UserId", adminId));
    }

    public async Task<long[]> OldestUndosAsync(int projectId, int count) =>
        [.. (await Dataset.RowsAsAdminAsync("SELECT TOP (@Count) UndoId FROM dbo.FeedbackUndos WHERE ProjectId = @Id ORDER BY UndoId;",
            DatasetTestKit.Int("@Count", count), DatasetTestKit.Int("@Id", projectId))).Select(static r => (long)r[0]!)];

    /// <summary>Writes <paramref name="count"/> cancelled re-trainings of the project, directly.</summary>
    public async Task FillRetrainingsAsync(int projectId, long championId, int count)
    {
        var adminId = await Dataset.Db.GetUserIdAsync(SharedDatabaseFixture.AdminName);
        await Dataset.ExecuteAsAdminAsync(
            """
            WITH n AS (SELECT TOP (@Count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects)
            INSERT INTO dbo.Retrainings (ProjectId, State, [Trigger], FeedbackCount, TestStamp, ChampionModelId, ChampionVersion, StartedByUserId, StartedAt, FinishedAt)
            SELECT @ProjectId, 'cancelled', 2, 0, 0x00, @ChampionId, 1, @UserId, DATEADD(day, -1, SYSUTCDATETIME()), DATEADD(day, -1, SYSUTCDATETIME())
            FROM n
            ORDER BY i;
            """,
            DatasetTestKit.Int("@Count", count),
            DatasetTestKit.Int("@ProjectId", projectId),
            DatasetTestKit.BigInt("@ChampionId", championId),
            DatasetTestKit.Int("@UserId", adminId));
    }
}
