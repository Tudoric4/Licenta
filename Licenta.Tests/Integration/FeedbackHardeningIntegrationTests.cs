using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;

namespace Licenta.Tests.Integration;

/// <summary>
/// Attacks on migrations 009 and 011: privileges, an interrupted promotion, an interrupted undo,
/// races between feedback, undos, re-trainings and training runs, and secrets in plans. Races call the procedures directly, as
/// the low-privilege login: the repository retries a deadlock once, which would hide exactly what
/// these tests look for.
/// </summary>
[Collection(SqlServerTests.Name)]
public sealed class FeedbackHardeningIntegrationTests(SharedDatabaseFixture fixture, ITestOutputHelper output)
{
    private const string TrainingStart = "app.usp_TrainingRuns_Start";

    private FeedbackTestKit Kit { get; } = new(fixture.Database);

    private IFeedbackRepository Repo => Kit.Repository;

    private SqlTestDatabase Db => fixture.Database;

    private static CancellationToken None => CancellationToken.None;

    // ----- Privileges -----

    [SqlFact]
    public async Task Application_login_cannot_reach_the_new_tables_or_functions_directly()
    {
        string[] statements =
        [
            "SELECT TOP (1) * FROM dbo.FeedbackItems;",
            "SELECT COUNT(*) FROM dbo.FeedbackItems;",
            "DELETE FROM dbo.FeedbackItems;",
            "UPDATE dbo.FeedbackItems SET RetrainingId = NULL;",
            "INSERT INTO dbo.FeedbackItems (ProjectId, InspectionId, Label, PredictedDefect, ModelVersion, Outcome, UserId, CreatedAt) VALUES (1, 1, 'ok', 0, 1, 2, 1, SYSUTCDATETIME());",
            "SELECT TOP (1) * FROM dbo.Retrainings;",
            "DELETE FROM dbo.Retrainings;",
            "UPDATE dbo.Retrainings SET State = 'cancelled';",
            "UPDATE dbo.Projects SET RetrainThreshold = 1;",
            "SELECT internal.ufn_HammingDistance(1, 2);",
            "SELECT internal.ufn_TestSetStamp(1);",

            // Migration 011.
            "SELECT TOP (1) * FROM dbo.FeedbackUndos;",
            "SELECT COUNT(*) FROM dbo.FeedbackUndos;",
            "DELETE FROM dbo.FeedbackUndos;",
            "UPDATE dbo.FeedbackUndos SET UndoneByUserId = 1;",
            "INSERT INTO dbo.FeedbackUndos (ProjectId, FeedbackId, InspectionId, Label, Outcome, GivenByUserId, GivenAt, UndoneByUserId, UndoneAt) VALUES (1, 1, 1, 'ok', 2, 1, SYSUTCDATETIME(), 1, SYSUTCDATETIME());",
            "UPDATE dbo.FeedbackItems SET ImageId = 1;",
            "UPDATE dbo.FeedbackItems SET UserId = 1;",
            "TRUNCATE TABLE dbo.FeedbackUndos;",
        ];

        var failures = new List<string>();
        var connection = new SqlConnection(Db.AppConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            foreach (var sql in statements)
            {
                using var command = new SqlCommand(sql, connection);
                try
                {
                    await command.ExecuteNonQueryAsync();
                    failures.Add($"allowed: {sql}");
                }
                catch (SqlException ex) when (ex.Number == 229 || (ex.Number == 1088 && sql.StartsWith("TRUNCATE", StringComparison.Ordinal)))
                {
                    // The permission was denied: expected (a TRUNCATE without ALTER on the table says 1088).
                }
                catch (SqlException ex)
                {
                    failures.Add($"error {ex.Number} instead of 229: {sql}");
                }
            }
        }

        Assert.Empty(failures);
    }

    // ----- An interrupted promotion -----

    /// <summary>
    /// A promotion fails after the old Champion was archived (a test-only trigger refuses the
    /// challenger becoming Champion). The whole transaction is rolled back: the Champion is the
    /// same, the re-training still runs, nothing is written; once the fault is gone it succeeds.
    /// </summary>
    [SqlFact]
    public async Task An_interrupted_promotion_leaves_the_champion_and_the_retraining_as_they_were()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var retraining = await Kit.BeginAsync(admin, project.ProjectId);
        var challenger = await Kit.ChallengerAsync(admin, project.ProjectId);
        var promotable = new RetrainingCompleteArgs(admin, retraining, challenger) { Champion = new(0, 1, 1, 0) };

        try
        {
            await Kit.Dataset.ExecuteAsAdminAsync("CREATE TABLE dbo.TestFaultyPromotion (ProjectId int NOT NULL PRIMARY KEY);");
            await Kit.Dataset.ExecuteAsAdminAsync("INSERT INTO dbo.TestFaultyPromotion (ProjectId) VALUES (@Id);", DatasetTestKit.Int("@Id", project.ProjectId));
            await Kit.Dataset.ExecuteAsAdminAsync(
                """
                CREATE TRIGGER dbo.TR_TestFaultyPromotion ON dbo.Models AFTER UPDATE AS
                BEGIN
                    SET NOCOUNT ON;
                    IF EXISTS (SELECT 1 FROM inserted AS i JOIN dbo.TestFaultyPromotion AS f ON f.ProjectId = i.ProjectId WHERE i.State = 'champion')
                        THROW 50999, N'Test fault during a promotion.', 1;
                END;
                """);

            var before = await Kit.SnapshotAsync();
            var ex = await Assert.ThrowsAsync<SqlException>(() => Kit.Dataset.StatusAsync(FeedbackTestKit.Complete, promotable.ToParameters()));
            Assert.Equal(50999, ex.Number);
            Assert.Equal(before, await Kit.SnapshotAsync());

            // Through the repository: a generic failure, nothing written.
            await Assert.ThrowsAsync<DataAccessException>(() => Repo.CompleteRetrainingAsync(admin, new CompletedRetraining(retraining, challenger, 0, 1, 1, 0, null, "{}"), None));
            Assert.Equal(before, await Kit.SnapshotAsync());

            var states = await Kit.ModelStatesAsync(project.ProjectId);
            Assert.Equal(("champion", "challenger"), (states[project.ModelId], states[challenger]));
            Assert.Equal("running", (await Kit.RetrainingRowAsync(retraining))["State"]);
        }
        finally
        {
            await Kit.Dataset.ExecuteAsAdminAsync("DROP TRIGGER IF EXISTS dbo.TR_TestFaultyPromotion; DROP TABLE IF EXISTS dbo.TestFaultyPromotion;");
        }

        Assert.Equal((byte)0, await Kit.Dataset.StatusAsync(FeedbackTestKit.Complete, promotable.ToParameters()));
        var after = await Kit.ModelStatesAsync(project.ProjectId);
        Assert.Equal(("archived", "champion"), (after[project.ModelId], after[challenger]));
        Assert.Equal(("done", "promoted"), ((string)(await Kit.RetrainingRowAsync(retraining))["State"]!, (string)(await Kit.RetrainingRowAsync(retraining))["Decision"]!));
    }

    // ----- An interrupted undo -----

    /// <summary>
    /// An undo fails after the annotation, the feedback row and the image were deleted (a
    /// test-only trigger refuses the audit row). The whole transaction is rolled back: the
    /// feedback, its picture and its mask are as they were, no key was returned, so no file is
    /// deleted; once the fault is gone the same call succeeds.
    /// </summary>
    [SqlFact]
    public async Task An_interrupted_undo_leaves_the_feedback_its_picture_and_its_mask_as_they_were()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var given = await Kit.ConfirmedAsync(admin, project, withMask: true);
        var imageId = given.Added.ImageId!.Value;

        try
        {
            await Kit.Dataset.ExecuteAsAdminAsync("CREATE TABLE dbo.TestFaultyUndo (ProjectId int NOT NULL PRIMARY KEY);");
            await Kit.Dataset.ExecuteAsAdminAsync("INSERT INTO dbo.TestFaultyUndo (ProjectId) VALUES (@Id);", DatasetTestKit.Int("@Id", project.ProjectId));
            await Kit.Dataset.ExecuteAsAdminAsync(
                """
                CREATE TRIGGER dbo.TR_TestFaultyUndo ON dbo.FeedbackUndos AFTER INSERT AS
                BEGIN
                    SET NOCOUNT ON;
                    IF EXISTS (SELECT 1 FROM inserted AS i JOIN dbo.TestFaultyUndo AS f ON f.ProjectId = i.ProjectId)
                        THROW 50998, N'Test fault during an undo.', 1;
                END;
                """);

            var before = await Kit.SnapshotAsync();
            var ex = await Assert.ThrowsAsync<SqlException>(() => Kit.Dataset.StatusAsync(FeedbackTestKit.Undo, FeedbackTestKit.WellFormedParameters(FeedbackTestKit.Undo, admin, id: given.Inspection, feedbackId: given.Added.FeedbackId!.Value)));
            Assert.Equal(50998, ex.Number);
            Assert.Equal(before, await Kit.SnapshotAsync());

            // Through the repository: a generic failure, nothing written.
            await Assert.ThrowsAsync<DataAccessException>(() => Repo.UndoFeedbackAsync(admin, given.Inspection, given.Added.FeedbackId!.Value, None));
            Assert.Equal(before, await Kit.SnapshotAsync());
            Assert.Equal((1, 1, 1), (await Kit.CountImageAsync(imageId), await Kit.Dataset.CountAnnotationsAsync(imageId), await Kit.CountFeedbackOfAsync(given.Inspection)));
        }
        finally
        {
            await Kit.Dataset.ExecuteAsAdminAsync("DROP TRIGGER IF EXISTS dbo.TR_TestFaultyUndo; DROP TABLE IF EXISTS dbo.TestFaultyUndo;");
        }

        var undone = await Repo.UndoFeedbackAsync(admin, given.Inspection, given.Added.FeedbackId!.Value, None);
        Assert.Equal((FeedbackDbStatus.Done, given.Sent.FileKey, given.Sent.MaskKey), (undone.Status, undone.FileKey!.Value, undone.MaskKey));
        Assert.Equal((0, 0, 0), (await Kit.CountImageAsync(imageId), await Kit.Dataset.CountAnnotationsAsync(imageId), await Kit.CountFeedbackOfAsync(given.Inspection)));
    }

    // ----- The undo holds no lock on another project's annotations -----

    /// <summary>
    /// An undo of a picture without a mask is stopped half way (a side connection holds a shared
    /// lock on its feedback row, so the delete of that row waits), after it has read the picture's
    /// annotation. Meanwhile another project saves the mask of a newer image. With a key-range
    /// lock on the annotation read (HOLDLOCK on a key that does not exist), that save would wait
    /// for the undo: the range reaches the keys of every newer image, of any project. The read
    /// needs no range: annotations of the picture change only under its project's row, which the
    /// undo holds.
    /// </summary>
    [SqlFact]
    public async Task An_undo_in_progress_does_not_make_another_project_wait_to_save_a_mask()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var other = await Kit.Dataset.CreateProjectAsync(admin);
        var given = await Kit.ConfirmedAsync(admin, project);
        var feedbackId = given.Added.FeedbackId!.Value;

        // A defect image of another project, newer than the feedback picture and without a mask yet:
        // its annotation key lies in the gap right after the picture's.
        var defect = await Kit.Dataset.Repository.AddImageAsync(admin, DatasetTestKit.NewImage(other, DatasetSplit.Train) with { Label = ImageLabel.Defect }, None);
        Assert.Equal(DatasetDbStatus.Done, defect.Status);
        Assert.True(defect.ImageId > given.Added.ImageId);

        Task<UndoFeedbackRecord> undo;
        var holder = new SqlConnection(Kit.Dataset.AdminConnectionString);
        await using (holder.ConfigureAwait(false))
        {
            await holder.OpenAsync();
            using var transaction = (SqlTransaction)await holder.BeginTransactionAsync();
            int holderSession;
            using (var hold = new SqlCommand("SELECT @@SPID FROM dbo.FeedbackItems WITH (HOLDLOCK, ROWLOCK) WHERE FeedbackId = @Id;", holder, transaction))
            {
                hold.Parameters.Add(DatasetTestKit.BigInt("@Id", feedbackId));
                holderSession = Convert.ToInt32(await hold.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            }

            // The undo runs up to the delete of the feedback row and waits there, holding what it locked before.
            undo = Task.Run(() => Repo.UndoFeedbackAsync(admin, given.Inspection, feedbackId, None));
            var until = DateTime.UtcNow.AddSeconds(20);
            while (await Kit.Dataset.ScalarAsAdminAsync<int>(
                       "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @Session;", DatasetTestKit.Int("@Session", holderSession)) == 0)
            {
                Assert.False(undo.IsCompleted, "The undo was not held by the side connection.");
                Assert.True(DateTime.UtcNow < until, "The undo did not reach the held row in time.");
                await Task.Delay(20);
            }

            // The other project's mask is saved while the undo is still waiting.
            var save = Kit.Dataset.Repository.SaveAnnotationAsync(admin, defect.ImageId!.Value, Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), 10, None);
            var first = await Task.WhenAny(save, Task.Delay(TimeSpan.FromSeconds(8)));
            var waited = first != save;
            Assert.False(undo.IsCompleted, "The undo was not waiting any more: the check proved nothing.");

            await transaction.RollbackAsync();
            Assert.Equal(DatasetDbStatus.Done, (await save).Status);
            Assert.False(waited, "Saving a mask in another project waited for the undo.");
        }

        var undone = await undo;
        Assert.Equal((FeedbackDbStatus.Done, given.Sent.FileKey, (Guid?)null), (undone.Status, undone.FileKey!.Value, undone.MaskKey));
        Assert.Equal(1, await Kit.Dataset.CountAnnotationsAsync(defect.ImageId!.Value));
    }

    /// <summary>
    /// The queue list counts the pending pictures through one index that holds every column it
    /// needs (011). A count that went through another index and then looked each row up would
    /// hold the key of the first while waiting for the row, and a procedure that deletes a
    /// feedback row locks the two the other way round: a deadlock, met in the races below. Here a
    /// side connection keeps a feedback row changed and uncommitted (no index key of it is
    /// touched): the list must not wait for it.
    /// </summary>
    [SqlFact]
    public async Task The_queue_list_does_not_wait_for_a_feedback_row_that_another_transaction_holds()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var given = await Kit.ConfirmedAsync(admin, project);

        var holder = new SqlConnection(Kit.Dataset.AdminConnectionString);
        await using (holder.ConfigureAwait(false))
        {
            await holder.OpenAsync();
            using var transaction = (SqlTransaction)await holder.BeginTransactionAsync();
            using (var hold = new SqlCommand("UPDATE dbo.FeedbackItems SET ModelVersion = ModelVersion + 1 WHERE FeedbackId = @Id;", holder, transaction))
            {
                hold.Parameters.Add(DatasetTestKit.BigInt("@Id", given.Added.FeedbackId!.Value));
                Assert.Equal(1, await hold.ExecuteNonQueryAsync());
            }

            var list = Repo.ListRetrainingQueueAsync(admin, None);
            var first = await Task.WhenAny(list, Task.Delay(TimeSpan.FromSeconds(8)));
            var waited = first != list;
            await transaction.RollbackAsync();

            var queue = await list;
            Assert.False(waited, "The queue list waited for a feedback row held by another transaction.");
            Assert.Equal(1, Assert.Single(queue.Projects, p => p.ProjectId == project.ProjectId).PendingCount);
        }
    }

    // ----- Races -----

    /// <summary>
    /// Two feedbacks for one inspection at the same moment (by one or two users, with a picture
    /// that is added or refused): one is recorded (0), the other is told it is a duplicate (3),
    /// never an error; one feedback row and at most one image.
    /// </summary>
    [SqlFact]
    public async Task Concurrent_feedback_for_one_inspection_records_one_row()
    {
        const int rounds = 16;
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var failures = new ConcurrentBag<string>();

        for (var round = 0; round < rounds; round++)
        {
            var inspection = await Kit.InspectAsync(admin, project);
            var tokens = round % 2 == 0 ? new[] { admin, op } : [admin, admin];
            var hash = round % 4 < 2 ? ~FeedbackTestKit.DatasetHash : FeedbackTestKit.DatasetHash;
            var statuses = new ConcurrentBag<byte>();
            await RaceAsync(failures, round, Enumerable.Range(0, 2).Select<int, (string, Func<Task>)>(i => ($"add {i}", async () =>
                statuses.Add(await Kit.Dataset.StatusAsync(FeedbackTestKit.Add, new FeedbackAddArgs(tokens[i], inspection) { PerceptualHash = hash }.ToParameters())))).ToArray());

            if (statuses.Order().ToArray() is not [0, 3])
            {
                failures.Add($"round {round}: statuses {string.Join(",", statuses)}");
            }

            var rows = await Kit.Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.FeedbackItems WHERE InspectionId = @Id;", DatasetTestKit.BigInt("@Id", inspection));
            var images = await Kit.Dataset.ScalarAsAdminAsync<int>(
                "SELECT COUNT(*) FROM dbo.Images AS i JOIN dbo.FeedbackItems AS f ON f.ImageId = i.ImageId WHERE f.InspectionId = @Id;", DatasetTestKit.BigInt("@Id", inspection));
            if (rows != 1 || images > 1)
            {
                failures.Add($"round {round}: {rows} feedback rows, {images} images");
            }
        }

        Assert.Equal(rounds / 2, await Kit.Dataset.ScalarAsAdminAsync<int>(
            "SELECT COUNT(*) FROM dbo.Images WHERE ProjectId = @Id AND Source = 'feedback';", DatasetTestKit.Int("@Id", project.ProjectId)));
        Report(failures);
        Assert.Empty(failures);
        SessionContext.Zero(op);
    }

    /// <summary>
    /// A confirmed inspection; then, at the same moment, two undos of that feedback (by its giver
    /// and by an Admin) and, on odd rounds, a new feedback for the same inspection. No call may
    /// fail (a deadlock included). Exactly one undo removes the feedback; the other is told it is
    /// gone: the Admin is answered the same success (0, nothing written), the giver, who did not
    /// take it back himself, 4. A feedback that was let in meanwhile (0) is another feedback: no
    /// undo of this round touches it. After each round: the new feedback's row if it was let in
    /// and no row otherwise, every feedback picture of the project belongs to a feedback row and
    /// every row with a picture has it, and exactly one audit row for the round.
    /// </summary>
    [SqlFact]
    public async Task Concurrent_undos_and_feedback_for_one_inspection_leave_no_orphan_and_one_audit_row_per_undo()
    {
        const int rounds = 16;
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var failures = new ConcurrentBag<string>();
        var counts = new ConcurrentDictionary<string, int>();
        var succeeded = 0;

        for (var round = 0; round < rounds; round++)
        {
            var given = await Kit.ConfirmedAsync(op, project, withMask: round % 4 < 2);
            var inspection = given.Inspection;
            var feedbackId = given.Added.FeedbackId!.Value;
            var statuses = new ConcurrentBag<(string Call, byte Status)>();
            var racers = new List<(string, Func<Task>)>
            {
                ("undo by the giver", async () => statuses.Add(("undo", await Kit.UndoStatusAsync(op, inspection, feedbackId)))),
                ("undo by an admin", async () => statuses.Add(("undo", await Kit.UndoStatusAsync(admin, inspection, feedbackId)))),
            };
            if (round % 2 == 1)
            {
                racers.Add(("add", async () => statuses.Add(("add", await Kit.Dataset.StatusAsync(FeedbackTestKit.Add, new FeedbackAddArgs(op, inspection).ToParameters())))));
            }

            await RaceAsync(failures, round, racers.ToArray());

            foreach (var (call, status) in statuses)
            {
                counts.AddOrUpdate($"{call} {status}", 1, (_, n) => n + 1);
            }

            var undos = statuses.Where(s => s.Call == "undo").Select(s => s.Status).Order().ToArray();
            var adds = statuses.Where(s => s.Call == "add").Select(s => s.Status).ToArray();


            // [0, 0]: the giver first, then the Admin is answered the same success; [0, 4]: the
            // Admin first, then the giver finds no such feedback.
            var allowed = (undos is [0, 0] or [0, 4]) && (round % 2 == 0 ? adds is [] : adds is [0] or [3]);
            if (!allowed)
            {
                failures.Add($"round {round}: undo {string.Join(",", undos)}, add {string.Join(",", adds)}");
            }

            // One feedback was really taken back in this round, whatever the two undos were answered.
            succeeded++;
            var expectedRows = adds is [0] ? 1 : 0;
            var rows = await Kit.Dataset.RowsAsAdminAsync(
                """
                SELECT
                    (SELECT COUNT(*) FROM dbo.FeedbackItems WHERE InspectionId = @Inspection),
                    (SELECT COUNT(*) FROM dbo.Images AS i WHERE i.ProjectId = @Id AND i.Source = 'feedback'
                       AND NOT EXISTS (SELECT 1 FROM dbo.FeedbackItems AS f WHERE f.ImageId = i.ImageId)),
                    (SELECT COUNT(*) FROM dbo.FeedbackItems AS f WHERE f.ProjectId = @Id AND f.Outcome = 1
                       AND NOT EXISTS (SELECT 1 FROM dbo.Images AS i WHERE i.ImageId = f.ImageId)),
                    (SELECT COUNT(*) FROM dbo.Annotations AS a WHERE NOT EXISTS (SELECT 1 FROM dbo.Images AS i WHERE i.ImageId = a.ImageId)),
                    (SELECT COUNT(*) FROM dbo.FeedbackUndos WHERE ProjectId = @Id);
                """,
                DatasetTestKit.BigInt("@Inspection", inspection),
                DatasetTestKit.Int("@Id", project.ProjectId));
            var (feedback, orphanImages, lostImages, orphanMasks, audit) = ((int)rows[0][0]!, (int)rows[0][1]!, (int)rows[0][2]!, (int)rows[0][3]!, (int)rows[0][4]!);
            var newer = await Kit.FeedbackIdAsync(inspection);
            if (feedback != expectedRows || newer == feedbackId || orphanImages != 0 || lostImages != 0 || orphanMasks != 0 || audit != succeeded)
            {
                failures.Add($"round {round}: {feedback} feedback rows (expected {expectedRows}), {orphanImages} orphan images, {lostImages} rows without their image, {orphanMasks} orphan masks, {audit} audit rows for {succeeded} feedbacks taken back");
            }
        }

        output.WriteLine(string.Join(", ", counts.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}: {c.Value}")));
        Report(failures);
        Assert.Empty(failures);
        SessionContext.Zero(op);
    }

    /// <summary>
    /// Two pending pictures; then, all at once: the undo of each, a Begin, the start of a
    /// training run and the queue. No call may fail (a deadlock included). An undo answers 0, 5
    /// (the re-training took the picture first) or 7 (a training went live first), and what it
    /// answers is what happened: after 0 the row and the picture are gone, after 5 or 7 both are
    /// there; a re-training that began counts exactly the pictures it holds, all of them present.
    /// </summary>
    [SqlFact]
    public async Task Undos_racing_a_begin_and_a_training_start_never_remove_a_picture_a_retraining_took()
    {
        const int rounds = 12;
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.Inspection.CreateUserAsync(Role.Operator);
        var project = await Kit.Inspection.ProjectWithChampionAsync(admin);
        var id = project.ProjectId;
        var failures = new ConcurrentBag<string>();
        var counts = new ConcurrentDictionary<string, int>();

        for (var round = 0; round < rounds; round++)
        {
            // Nothing left running from the round before.
            await Kit.Training.AgeRunningLeaseAsync(id);
            await Kit.Dataset.ExecuteAsAdminAsync(
                "UPDATE dbo.Retrainings SET State = 'cancelled', FinishedAt = SYSUTCDATETIME() WHERE ProjectId = @Id AND State = 'running';", DatasetTestKit.Int("@Id", id));

            var pictures = new[] { await Kit.ConfirmedAsync(op, project, withMask: true), await Kit.ConfirmedAsync(admin, project) };
            await Kit.Training.EvaluateAsync(admin, id, EvaluationDbVerdict.Green);
            var stamp = await Kit.Training.StampAsync(admin, id);
            var statuses = new ConcurrentDictionary<string, byte>();
            var racers = new List<(string, Func<Task>)>
            {
                ("undo 0", async () => statuses["undo 0"] = await Kit.UndoStatusAsync(op, pictures[0].Inspection, pictures[0].Added.FeedbackId)),
                ("undo 1", async () => statuses["undo 1"] = await Kit.UndoStatusAsync(admin, pictures[1].Inspection, pictures[1].Added.FeedbackId)),
                ("begin", async () => statuses["begin"] = await Kit.Dataset.StatusAsync(
                    FeedbackTestKit.Begin, DatasetTestKit.Token(admin), DatasetTestKit.Int("@ProjectId", id), DatasetTestKit.TinyInt("@Trigger", 2))),
                ("queue", async () => statuses["queue"] = await Kit.Dataset.StatusAsync(FeedbackTestKit.QueueList, DatasetTestKit.Token(op))),
            };
            if (round % 2 == 1)
            {
                racers.Add(("start", async () => statuses["start"] = await Kit.Dataset.StatusAsync(TrainingStart, new StartArgs(admin, id, stamp).ToParameters())));
            }

            await RaceAsync(failures, round, racers.ToArray());

            if (statuses.Count != racers.Count)
            {
                failures.Add($"round {round}: {statuses.Count} of {racers.Count} calls answered");
                continue;
            }

            foreach (var (call, status) in statuses)
            {
                counts.AddOrUpdate($"{call.Split(' ')[0]} {status}", 1, (_, n) => n + 1);
                var allowed = call.Split(' ')[0] switch
                {
                    "undo" => status is 0 or 5 or 7,
                    "begin" => status is 0 or 7,
                    "start" => status is 0 or 5 or 7,
                    _ => status == 0,
                };
                if (!allowed)
                {
                    failures.Add($"round {round}: {call} {status}");
                }
            }

            for (var i = 0; i < pictures.Length; i++)
            {
                var status = statuses[$"undo {i}"];
                var rows = await Kit.Dataset.RowsAsAdminAsync(
                    """
                    SELECT
                        (SELECT COUNT(*) FROM dbo.FeedbackItems WHERE InspectionId = @Inspection),
                        (SELECT COUNT(*) FROM dbo.FeedbackItems WHERE InspectionId = @Inspection AND RetrainingId IS NOT NULL),
                        (SELECT COUNT(*) FROM dbo.Images WHERE ImageId = @Image),
                        (SELECT COUNT(*) FROM dbo.Annotations WHERE ImageId = @Image);
                    """,
                    DatasetTestKit.BigInt("@Inspection", pictures[i].Inspection),
                    DatasetTestKit.BigInt("@Image", pictures[i].Added.ImageId));
                var (feedback, taken, image, mask) = ((int)rows[0][0]!, (int)rows[0][1]!, (int)rows[0][2]!, (int)rows[0][3]!);
                var masks = i == 0 ? 1 : 0;
                var consistent = status switch
                {
                    0 => (feedback, taken, image, mask) == (0, 0, 0, 0),
                    5 => (feedback, taken, image, mask) == (1, 1, 1, masks),
                    _ => (feedback, image, mask) == (1, 1, masks),
                };
                if (!consistent)
                {
                    failures.Add($"round {round}: undo {i} answered {status}, but {feedback} feedback rows ({taken} taken), {image} images, {mask} masks");
                }
            }

            // The re-training that began holds what it counted, every picture present; no feedback picture without its row.
            var held = await Kit.Dataset.RowsAsAdminAsync(
                """
                SELECT
                    (SELECT COUNT(*) FROM dbo.Retrainings AS r WHERE r.ProjectId = @Id AND r.State = 'running'
                       AND r.FeedbackCount <> (SELECT COUNT(*) FROM dbo.FeedbackItems AS f JOIN dbo.Images AS i ON i.ImageId = f.ImageId WHERE f.RetrainingId = r.RetrainingId)),
                    (SELECT COUNT(*) FROM dbo.Images AS i WHERE i.ProjectId = @Id AND i.Source = 'feedback'
                       AND NOT EXISTS (SELECT 1 FROM dbo.FeedbackItems AS f WHERE f.ImageId = i.ImageId));
                """,
                DatasetTestKit.Int("@Id", id));
            if ((int)held[0][0]! != 0 || (int)held[0][1]! != 0)
            {
                failures.Add($"round {round}: {held[0][0]} re-trainings with a wrong count, {held[0][1]} orphan feedback pictures");
            }

            await CheckInvariantsAsync(failures, round, id);
        }

        output.WriteLine(string.Join(", ", counts.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}: {c.Value}")));
        Report(failures);
        Assert.Empty(failures);
        SessionContext.Zero(op);
    }

    [SqlFact]
    public Task Feedback_begin_complete_and_training_starts_of_one_project_do_not_deadlock() => RaceRetrainingAsync(1);

    [SqlFact]
    public Task Feedback_begin_complete_and_training_starts_of_two_projects_do_not_deadlock() => RaceRetrainingAsync(2);

    /// <summary>
    /// For each project, a re-training is running with a fresh challenger; then, all at once:
    /// three feedbacks, a second Begin, the Complete of the running re-training (a promotion on
    /// odd rounds) and the start of a training run. No call may fail (a deadlock included), every
    /// status is one the contract allows, and the invariants hold after each round.
    /// </summary>
    private async Task RaceRetrainingAsync(int projectCount)
    {
        const int rounds = 8;
        var admin = await Kit.Dataset.AdminTokenAsync();
        var projects = new List<InspectedProject>();
        for (var i = 0; i < projectCount; i++)
        {
            projects.Add(await Kit.Inspection.ProjectWithChampionAsync(admin));
        }

        var failures = new ConcurrentBag<string>();
        var counts = new ConcurrentDictionary<string, int>();
        for (var round = 0; round < rounds; round++)
        {
            var racers = new List<(string, Func<Task>)>();
            var statuses = new ConcurrentBag<(string Call, byte Status)>();
            foreach (var project in projects)
            {
                var id = project.ProjectId;
                await Kit.Training.AgeRunningLeaseAsync(id);
                var retraining = await Kit.BeginAsync(admin, id);
                var challenger = await Kit.ChallengerAsync(admin, id);
                await Kit.Training.EvaluateAsync(admin, id, EvaluationDbVerdict.Green);
                var stamp = await Kit.Training.StampAsync(admin, id);
                // Inspected by the current Champion (a promotion of an earlier round replaced it).
                var current = project with
                {
                    ChampionKey = await Kit.Dataset.ScalarAsAdminAsync<Guid>(
                        "SELECT ModelKey FROM dbo.Models WHERE ProjectId = @Id AND State = 'champion';", DatasetTestKit.Int("@Id", id)),
                };
                var inspections = new List<long>();
                for (var i = 0; i < 3; i++)
                {
                    inspections.Add(await Kit.InspectAsync(admin, current));
                }

                var complete = new RetrainingCompleteArgs(admin, retraining, challenger) { Champion = round % 2 == 1 ? new(0, 1, 1, 0) : new(1, 0, 1, 0) };
                racers.Add(("complete", async () => statuses.Add(("complete", await Kit.Dataset.StatusAsync(FeedbackTestKit.Complete, complete.ToParameters())))));
                racers.Add(("begin", async () => statuses.Add(("begin", await Kit.Dataset.StatusAsync(
                    FeedbackTestKit.Begin, DatasetTestKit.Token(admin), DatasetTestKit.Int("@ProjectId", id), DatasetTestKit.TinyInt("@Trigger", 2))))));
                racers.Add(("start", async () => statuses.Add(("start", await Kit.Dataset.StatusAsync(TrainingStart, new StartArgs(admin, id, stamp).ToParameters())))));
                racers.Add(("queue", async () => statuses.Add(("queue", await Kit.Dataset.StatusAsync(FeedbackTestKit.QueueList, DatasetTestKit.Token(admin))))));
                racers.AddRange(inspections.Select<long, (string, Func<Task>)>(inspection => ("add", async () =>
                    statuses.Add(("add", await Kit.Dataset.StatusAsync(FeedbackTestKit.Add, new FeedbackAddArgs(admin, inspection).ToParameters()))))));
            }

            await RaceAsync(failures, round, racers.ToArray());

            foreach (var (call, status) in statuses)
            {
                counts.AddOrUpdate($"{call} {status}", 1, (_, n) => n + 1);
                var allowed = call switch
                {
                    "complete" => status is 0 or 5,
                    "begin" => status is 0 or 7,
                    "start" => status is 0 or 5 or 7,
                    _ => status == 0,
                };
                if (!allowed)
                {
                    failures.Add($"round {round}: {call} {status}");
                }
            }

            if (statuses.Count != racers.Count)
            {
                failures.Add($"round {round}: {statuses.Count} of {racers.Count} calls answered");
            }

            foreach (var project in projects)
            {
                await CheckInvariantsAsync(failures, round, project.ProjectId);
            }
        }

        output.WriteLine(string.Join(", ", counts.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}: {c.Value}")));
        Report(failures);
        Assert.Empty(failures);
    }

    /// <summary>One running re-training at most, one Champion, every consumed feedback names a re-training of its project.</summary>
    private async Task CheckInvariantsAsync(ConcurrentBag<string> failures, int round, int projectId)
    {
        var rows = await Kit.Dataset.RowsAsAdminAsync(
            """
            SELECT
                (SELECT COUNT(*) FROM dbo.Retrainings WHERE ProjectId = @Id AND State = 'running'),
                (SELECT COUNT(*) FROM dbo.Models WHERE ProjectId = @Id AND State = 'champion'),
                (SELECT COUNT(*) FROM dbo.FeedbackItems AS f LEFT JOIN dbo.Retrainings AS r ON r.RetrainingId = f.RetrainingId
                 WHERE f.ProjectId = @Id AND f.RetrainingId IS NOT NULL AND (r.ProjectId IS NULL OR r.ProjectId <> f.ProjectId)),
                (SELECT COUNT(*) FROM dbo.Retrainings AS r JOIN dbo.Models AS m ON m.ModelId = r.ChallengerModelId
                 WHERE r.ProjectId = @Id AND r.Decision = 'promoted' AND m.State NOT IN ('champion', 'archived'));
            """,
            DatasetTestKit.Int("@Id", projectId));
        var (running, champions, foreign, lostPromotions) = ((int)rows[0][0]!, (int)rows[0][1]!, (int)rows[0][2]!, (int)rows[0][3]!);
        if (running > 1 || champions != 1 || foreign != 0 || lostPromotions != 0)
        {
            failures.Add($"round {round}, project {projectId}: running {running}, champions {champions}, foreign feedback {foreign}, lost promotions {lostPromotions}");
        }
    }

    // ----- Secrets never reach plans -----

    [SqlFact]
    public async Task Session_tokens_used_by_the_feedback_procedures_never_reach_query_store_or_cached_plans()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10);
        await database.EnableQueryStoreAsync();
        using (var setup = database.CreateApp())
        {
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateFirstAdminAsync("Fbq.Admin", "feedback qs admin pass 1"));
            Assert.Equal(LoginStatus.Success, (await setup.Auth.LoginAsync("Fbq.Admin", "feedback qs admin pass 1")).Status);
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateUserAsync("Fbq.Operator", "feedback qs operator pass", Role.Operator));
        }

        var kit = new FeedbackTestKit(database);
        var repo = kit.Repository;
        var admin = await kit.Dataset.TokenAsync("Fbq.Admin", "feedback qs admin pass 1");
        var op = await kit.Dataset.TokenAsync("Fbq.Operator", "feedback qs operator pass");
        var stranger = RandomNumberGenerator.GetBytes(32);

        // Every procedure, with the success path and each refusal.
        var project = await kit.Inspection.ProjectWithChampionAsync(admin);
        var bare = await kit.Dataset.CreateProjectAsync(admin);
        var inspection = await kit.InspectAsync(op, project);
        Assert.Equal(FeedbackDbStatus.Done, (await repo.AddFeedbackAsync(op, FeedbackTestKit.WithMask(FeedbackTestKit.Feedback(inspection)), None)).Status);
        Assert.Equal(FeedbackDbStatus.Duplicate, (await repo.AddFeedbackAsync(op, FeedbackTestKit.Feedback(inspection), None)).Status);
        Assert.Equal(FeedbackDbOutcome.NearTestImage, (await repo.AddFeedbackAsync(admin, FeedbackTestKit.Feedback(await kit.InspectAsync(admin, project), hash: FeedbackTestKit.DatasetHash), None)).Outcome);
        Assert.Equal(FeedbackDbStatus.NotFound, (await repo.AddFeedbackAsync(op, FeedbackTestKit.Feedback(long.MaxValue), None)).Status);
        Assert.Equal(FeedbackDbStatus.InvalidInput, (await repo.AddFeedbackAsync(op, FeedbackTestKit.Feedback(inspection) with { FileSize = 0 }, None)).Status);
        Assert.Equal(FeedbackDbStatus.Done, (await repo.ListRetrainingQueueAsync(op, None)).Status);
        Assert.Equal(FeedbackDbStatus.Done, await repo.SetRetrainThresholdAsync(admin, project.ProjectId, 1, None));
        Assert.Equal(FeedbackDbStatus.Unauthorized, await repo.SetRetrainThresholdAsync(op, project.ProjectId, 1, None));
        Assert.Equal(FeedbackDbStatus.Conflict, (await repo.BeginRetrainingAsync(admin, bare, RetrainingDbTrigger.Admin, None)).Status);
        var retraining = await kit.BeginAsync(admin, project.ProjectId);
        var challenger = await kit.ChallengerAsync(admin, project.ProjectId);
        Assert.Equal(FeedbackDbStatus.InvalidInput, (await repo.CompleteRetrainingAsync(admin, new CompletedRetraining(retraining, challenger, 5, 0, 1, 0, null, "{}"), None)).Status);
        Assert.Equal(FeedbackDbStatus.Done, (await repo.CompleteRetrainingAsync(admin, new CompletedRetraining(retraining, challenger, 0, 1, 1, 0, 8000, "{}"), None)).Status);
        Assert.Equal(FeedbackDbStatus.Conflict, (await repo.CompleteRetrainingAsync(admin, new CompletedRetraining(retraining, challenger, 0, 1, 1, 0, 8000, "{}"), None)).Status);
        var failed = await kit.BeginAsync(admin, project.ProjectId);
        Assert.Equal(FeedbackDbStatus.Done, await repo.FinishRetrainingAsync(admin, failed, RetrainingDbState.Failed, "test_failure", None));
        Assert.Equal(FeedbackDbStatus.Conflict, await repo.FinishRetrainingAsync(admin, failed, RetrainingDbState.Cancelled, null, None));
        Assert.Equal(FeedbackDbStatus.Done, (await repo.ListRetrainingsAsync(admin, project.ProjectId, None)).Status);
        Assert.Equal(FeedbackDbStatus.Unauthorized, (await repo.ListRetrainingsAsync(op, project.ProjectId, None)).Status);

        // The undo of 011: used (5), someone else's (8), nothing (4), in use (7), then done
        // with a picture and a mask, done without a picture, and by an Admin.
        // (Inspections are made by the current Champion: the promotion above replaced the first one.)
        Assert.Equal(FeedbackDbStatus.Conflict, (await kit.UndoAsync(op, inspection)).Status);
        var current = project with
        {
            ChampionKey = await kit.Dataset.ScalarAsAdminAsync<Guid>(
                "SELECT ModelKey FROM dbo.Models WHERE ProjectId = @Id AND State = 'champion';", DatasetTestKit.Int("@Id", project.ProjectId)),
        };
        var ofAdmin = await kit.ConfirmedAsync(admin, current);
        var ofOperator = await kit.ConfirmedAsync(op, current, withMask: true);
        var notAdded = await kit.InspectAsync(op, current);
        Assert.Equal(FeedbackDbOutcome.NearTestImage, (await repo.AddFeedbackAsync(op, FeedbackTestKit.Feedback(notAdded, hash: FeedbackTestKit.DatasetHash), None)).Outcome);
        Assert.Equal(FeedbackDbStatus.NotOwner, (await repo.UndoFeedbackAsync(op, ofAdmin.Inspection, ofAdmin.Added.FeedbackId!.Value, None)).Status);
        Assert.Equal(FeedbackDbStatus.NotFound, (await kit.UndoAsync(op, long.MaxValue)).Status);
        var running = await kit.BeginAsync(admin, project.ProjectId);
        var late = await kit.ConfirmedAsync(op, current);
        Assert.Equal(FeedbackDbStatus.InUse, (await repo.UndoFeedbackAsync(op, late.Inspection, late.Added.FeedbackId!.Value, None)).Status);
        Assert.Equal(FeedbackDbStatus.Done, await repo.FinishRetrainingAsync(admin, running, RetrainingDbState.Cancelled, null, None));
        Assert.Equal(FeedbackDbStatus.Done, (await repo.UndoFeedbackAsync(op, late.Inspection, late.Added.FeedbackId!.Value, None)).Status);

        // The same undo sent again: answered again for its user and an Admin (0), not for anyone else (4).
        Assert.Equal(FeedbackDbStatus.Done, (await repo.UndoFeedbackAsync(op, late.Inspection, late.Added.FeedbackId!.Value, None)).Status);
        Assert.Equal(FeedbackDbStatus.Done, (await repo.UndoFeedbackAsync(admin, late.Inspection, late.Added.FeedbackId!.Value, None)).Status);
        Assert.Equal(FeedbackDbStatus.Done, (await kit.UndoAsync(op, notAdded)).Status);
        Assert.Equal(FeedbackDbStatus.Conflict, (await repo.UndoFeedbackAsync(admin, ofOperator.Inspection, ofOperator.Added.FeedbackId!.Value, None)).Status);
        var again = await kit.ConfirmedAsync(op, current, withMask: true);
        Assert.Equal(FeedbackDbStatus.Done, (await repo.UndoFeedbackAsync(admin, again.Inspection, again.Added.FeedbackId!.Value, None)).Status);
        Assert.Equal(FeedbackDbStatus.NotFound, (await repo.UndoFeedbackAsync(op, again.Inspection, again.Added.FeedbackId!.Value, None)).Status);
        Assert.Equal((byte)2, await kit.UndoStatusAsync(op, null, again.Added.FeedbackId));
        Assert.Equal((byte)2, await kit.UndoStatusAsync(op, again.Inspection, null));

        async Task CallEveryProcedureAsync()
        {
            foreach (var procedure in FeedbackTestKit.Procedures)
            {
                var id = procedure is FeedbackTestKit.Add or FeedbackTestKit.Undo ? inspection : retraining;
                Assert.Equal((byte)1, await kit.Dataset.StatusAsync(procedure, FeedbackTestKit.WellFormedParameters(procedure, stranger, project.ProjectId, id)));
            }
        }

        // An undo that really runs every statement of the procedure (the refusal above stops at the session).
        async Task UndoAgainAsync()
        {
            var given = await kit.ConfirmedAsync(op, current, withMask: true);
            Assert.Equal(FeedbackDbStatus.Done, (await repo.UndoFeedbackAsync(op, given.Inspection, given.Added.FeedbackId!.Value, None)).Status);
            Assert.Equal(FeedbackDbStatus.Done, (await repo.UndoFeedbackAsync(op, given.Inspection, given.Added.FeedbackId!.Value, None)).Status);
        }

        await CallEveryProcedureAsync();
        await database.FlushQueryStoreAsync();

        // Sanity: each source is populated and searchable, so a zero below is meaningful.
        var table = await database.SearchPlansPopulatedAsync("FeedbackItems", s => s.QueryStorePlans > 0 && s.QueryStoreTexts > 0 && s.CachedPlans > 0, CallEveryProcedureAsync);
        var procedureText = await database.SearchPlansPopulatedAsync("usp_Retraining_Complete", s => s.CachedSqlTexts > 0, CallEveryProcedureAsync);
        var undoTable = await database.SearchPlansPopulatedAsync("FeedbackUndos", s => s.QueryStorePlans > 0 && s.QueryStoreTexts > 0 && s.CachedPlans > 0, UndoAgainAsync);
        var undoText = await database.SearchPlansPopulatedAsync("usp_Feedback_Undo", s => s.CachedSqlTexts > 0, CallEveryProcedureAsync);
        output.WriteLine($"sanity: {table} / {procedureText} / {undoTable} / {undoText}");
        Assert.True(table.QueryStorePlans > 0, "Query Store has no plan mentioning FeedbackItems.");
        Assert.True(table.QueryStoreTexts > 0, "Query Store has no query text mentioning FeedbackItems.");
        Assert.True(table.CachedPlans > 0, "The plan cache has no plan mentioning FeedbackItems.");
        Assert.True(procedureText.CachedSqlTexts > 0, "The plan cache has no SQL text for usp_Retraining_Complete.");
        Assert.True(undoTable.QueryStorePlans > 0, "Query Store has no plan mentioning FeedbackUndos.");
        Assert.True(undoTable.QueryStoreTexts > 0, "Query Store has no query text mentioning FeedbackUndos.");
        Assert.True(undoTable.CachedPlans > 0, "The plan cache has no plan mentioning FeedbackUndos.");
        Assert.True(undoText.CachedSqlTexts > 0, "The plan cache has no SQL text for usp_Feedback_Undo.");

        var leaks = new List<string>();
        foreach (var (kind, token) in new[] { ("admin token", admin), ("operator token", op), ("unknown token", stranger) })
        {
            var found = await database.SearchPlansAsync(Convert.ToHexString(token));
            if (found.Total > 0)
            {
                leaks.Add($"{kind} found: {found}");
            }
        }

        Assert.Empty(leaks);
        SessionContext.Zero(admin);
        SessionContext.Zero(op);
    }

    // ----- Helpers -----

    /// <summary>Runs the racers at the same moment; a SQL error of any of them (a deadlock included) is a failure.</summary>
    private static async Task RaceAsync(ConcurrentBag<string> failures, int round, (string Name, Func<Task> Body)[] racers)
    {
        using var start = new SemaphoreSlim(0);
        var tasks = racers.Select(racer => Task.Run(async () =>
        {
            await start.WaitAsync();
            try
            {
                await racer.Body();
            }
            catch (SqlException ex)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"round {round}, {racer.Name}: SQL error {ex.Number} {ex.Message}"));
            }
        })).ToArray();

        start.Release(tasks.Length);
        await Task.WhenAll(tasks);
    }

    private void Report(ConcurrentBag<string> failures)
    {
        foreach (var failure in failures.Take(100))
        {
            output.WriteLine(failure);
        }
    }
}
