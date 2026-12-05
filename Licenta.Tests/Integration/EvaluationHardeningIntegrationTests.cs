using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;

namespace Licenta.Tests.Integration;

/// <summary>
/// Attacks on migration 004: authorization, privileges, the dataset stamp, the race between an
/// evaluation being saved and the dataset changing, and the constraints that hold whoever writes.
/// Races call the procedures directly, as the low-privilege login: the repository retries a
/// deadlock once, which would hide exactly what these tests look for.
/// </summary>
[Collection(SqlServerTests.Name)]
public sealed class EvaluationHardeningIntegrationTests(SharedDatabaseFixture fixture, ITestOutputHelper output)
{
    private const string AdminPassword = "evaluation admin pass 1";

    private EvaluationTestKit Kit { get; } = new(fixture.Database);

    private IEvaluationRepository Repo => Kit.Repository;

    private IDatasetRepository Dataset => Kit.Dataset.Repository;

    private SqlTestDatabase Db => fixture.Database;

    private static CancellationToken None => CancellationToken.None;

    // ----- Authorization -----

    [SqlFact]
    public async Task Every_new_procedure_refuses_callers_without_a_valid_admin_session_and_writes_nothing()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var projectId = await Kit.ProjectWithOkImagesAsync(admin, ok: 10, minOk: 10);
        var evaluationId = await Kit.SaveRedAsync(admin, projectId);
        var stamp = (await Repo.GetDatasetStampAsync(admin, projectId, None)).Stamp!;

        var (expiredName, expiredId) = await CreateAdminAsync();
        var expired = await Kit.Dataset.TokenAsync(expiredName, AdminPassword);
        await Db.ExpireSessionsByIdleAsync(expiredId);

        var (disabledName, disabledId) = await CreateAdminAsync();
        var disabled = await Kit.Dataset.TokenAsync(disabledName, AdminPassword);
        await Db.DeactivateUserAsync(disabledId);

        var callers = new (string Name, byte[]? Token)[]
        {
            ("no token", null),
            ("random token", RandomNumberGenerator.GetBytes(32)),
            ("operator", await Kit.Dataset.OperatorTokenAsync()),
            ("expired admin session", expired),
            ("disabled admin", disabled),
        };

        var before = await Kit.SnapshotAsync();
        var failures = new List<string>();
        foreach (var procedure in EvaluationTestKit.Procedures)
        {
            foreach (var (name, token) in callers)
            {
                // Valid in every other respect: the current stamp, an existing project and evaluation.
                var sets = await Db.CallAsAppAllAsync(procedure, EvaluationTestKit.WellFormedParameters(procedure, token, projectId, evaluationId, stamp));
                if (sets.Count != 1 || sets[0].Count != 1 || (byte)sets[0][0]["Status"]! != 1
                    || sets[0][0].Where(c => c.Key != "Status").Any(c => c.Value is not null))
                {
                    failures.Add($"{procedure}, {name}: {sets.Count} result sets, first {string.Join(";", sets[0].Select(r => string.Join(",", r.Select(c => $"{c.Key}={c.Value}"))))}");
                }
            }
        }

        Assert.Empty(failures);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Sanity: the same parameters with the admin's token do go through.
        // (SetThresholds runs first and changes the stamp, so the current one is read each time.)
        foreach (var procedure in EvaluationTestKit.Procedures)
        {
            var current = (await Repo.GetDatasetStampAsync(admin, projectId, None)).Stamp!;
            Assert.Equal((byte)0, await Kit.Dataset.StatusAsync(procedure, EvaluationTestKit.WellFormedParameters(procedure, admin, projectId, evaluationId, current)));
        }

        SessionContext.Zero(admin);
    }

    // ----- Privileges -----

    [SqlFact]
    public async Task Application_login_cannot_reach_the_evaluation_table_or_the_stamp_function_directly()
    {
        string[] statements =
        [
            "SELECT TOP (1) * FROM dbo.DatasetEvaluations;",
            "SELECT COUNT(*) FROM dbo.DatasetEvaluations;",
            "DELETE FROM dbo.DatasetEvaluations;",
            "UPDATE dbo.DatasetEvaluations SET Score = 0;",
            "INSERT INTO dbo.DatasetEvaluations (ProjectId, DatasetStamp, Score, Verdict, ErrorCount, WarningCount, ImageCount, OkCount, DefectCount, TestCount, DurationMs, EngineVersion, Report, CreatedByUserId, CreatedAt) VALUES (1, 0x01, 100, 'green', 0, 0, 0, 0, 0, 0, 0, '1', N'{}', 1, SYSUTCDATETIME());",
            "SELECT internal.ufn_DatasetStamp(1);",
            "SELECT MinOkImages FROM dbo.Projects;",
            "UPDATE dbo.Projects SET MinOkImages = 10;",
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
                catch (SqlException ex) when (ex.Number == 229)
                {
                    // The permission was denied: expected.
                }
                catch (SqlException ex)
                {
                    failures.Add($"error {ex.Number} instead of 229: {sql}");
                }
            }
        }

        Assert.Empty(failures);
    }

    // ----- The stamp -----

    [SqlFact]
    public async Task Stamp_changes_with_every_change_that_can_change_an_evaluation_and_only_then()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var id = await Kit.Dataset.CreateProjectAsync(token);
        var seen = new List<(string Step, byte[] Stamp)>();

        async Task<byte[]> Current()
        {
            var stamp = (await Repo.GetDatasetStampAsync(token, id, None)).Stamp!;
            Assert.Equal(stamp, await Kit.StampAsAdminAsync(id));
            Assert.Equal(await Kit.ExpectedStampAsync(id), stamp);
            return stamp;
        }

        async Task Changes(string step, Func<Task> change)
        {
            var before = await Current();
            await change();
            var after = await Current();
            Assert.False(before.AsSpan().SequenceEqual(after), $"The stamp did not change after: {step}");
            seen.Add((step, after));
        }

        async Task Keeps(string step, Func<Task> change)
        {
            var before = await Current();
            await change();
            Assert.Equal(before, await Current());
        }

        await Changes("region of interest set", async () => Assert.Equal(DatasetDbStatus.Done, await Dataset.SetProjectRoiAsync(token, id, new RegionOfInterest(100, 200, 5000, 6000), None)));
        await Changes("region of interest removed", async () => Assert.Equal(DatasetDbStatus.Done, await Dataset.SetProjectRoiAsync(token, id, null, None)));

        var type = (await Dataset.AddDefectTypeAsync(token, id, "Scratch", None)).DefectTypeId!.Value;
        await Changes("defect type added", async () => Assert.Equal(DatasetDbStatus.Done, (await Dataset.AddDefectTypeAsync(token, id, "Dent", None)).Status));
        long ok = 0, defect = 0;
        await Changes("image added", async () => ok = (await Dataset.AddImageAsync(token, DatasetTestKit.NewImage(id), None)).ImageId!.Value);
        await Changes("test image added", async () => defect = (await Dataset.AddImageAsync(token, DatasetTestKit.NewImage(id, DatasetSplit.Test) with { Label = ImageLabel.Defect }, None)).ImageId!.Value);
        await Changes("label changed", async () => Assert.Equal(DatasetDbStatus.Done, (await Dataset.SetImageLabelAsync(token, ok, ImageLabel.Defect, None)).Status));
        await Changes("mask saved", async () => Assert.Equal(DatasetDbStatus.Done, (await Dataset.SaveAnnotationAsync(token, defect, Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), 10, None)).Status));
        await Changes("mask replaced", async () => Assert.Equal(DatasetDbStatus.Done, (await Dataset.SaveAnnotationAsync(token, defect, Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), 10, None)).Status));
        await Changes("mask deleted", async () => Assert.Equal(DatasetDbStatus.Done, (await Dataset.DeleteAnnotationAsync(token, defect, None)).Status));
        await Changes("mask saved again", async () => Assert.Equal(DatasetDbStatus.Done, (await Dataset.SaveAnnotationAsync(token, defect, Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), 10, None)).Status));
        await Changes("label changed back (mask removed)", async () => Assert.Equal(DatasetDbStatus.Done, (await Dataset.SetImageLabelAsync(token, defect, ImageLabel.Ok, None)).Status));

        var activeStamp = await Current();
        await Changes("defect type deactivated", async () => Assert.Equal(DatasetDbStatus.Done, await Dataset.UpdateDefectTypeAsync(token, type, "Scratch", false, None)));
        await Changes("defect type reactivated", async () => Assert.Equal(DatasetDbStatus.Done, await Dataset.UpdateDefectTypeAsync(token, type, "Scratch", true, None)));

        // The same state always gives the same stamp.
        Assert.Equal(activeStamp, await Current());

        await Changes("MinOkImages changed", async () => Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectThresholdsAsync(token, id, new QualityThresholds(50, 30, 990), None)));
        await Changes("MinImagesPerDefectType changed", async () => Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectThresholdsAsync(token, id, new QualityThresholds(50, 31, 990), None)));
        await Changes("TargetAccuracyPermille changed", async () => Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectThresholdsAsync(token, id, new QualityThresholds(50, 31, 991), None)));
        await Changes("thresholds back to the defaults", async () => Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectThresholdsAsync(token, id, QualityThresholds.Default, None)));
        Assert.Equal(activeStamp, await Current());

        await Keeps("project renamed", async () => Assert.Equal(DatasetDbStatus.Done, await Dataset.UpdateProjectAsync(token, id, DatasetTestKit.UniqueName("Renamed"), null, None)));
        await Keeps("description changed", async () => Assert.Equal(DatasetDbStatus.Done, await Dataset.UpdateProjectAsync(token, id, (await Kit.Dataset.ProjectAsync(token, id)).Name, "A new description", None)));
        await Keeps("defect type renamed", async () => Assert.Equal(DatasetDbStatus.Done, await Dataset.UpdateDefectTypeAsync(token, type, "Deep scratch", true, None)));
        await Keeps("thresholds set to the same values", async () => Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectThresholdsAsync(token, id, QualityThresholds.Default, None)));
        await Keeps("refused change", async () => Assert.Equal(DatasetDbStatus.Duplicate, (await Dataset.AddDefectTypeAsync(token, id, "Dent", None)).Status));

        await Changes("image deleted", async () => Assert.Equal(DatasetDbStatus.Done, (await Dataset.DeleteImageAsync(token, ok, None)).Status));

        // No two steps of this history produced the same stamp, except the three where an earlier
        // state came back: mask deleted (= after "label changed"), defect type reactivated and
        // thresholds back to the defaults (both = after "label changed back").
        output.WriteLine(string.Join("\n", seen.Select(s => $"{s.Step}: {Convert.ToHexString(s.Stamp)}")));
        Assert.Equal(seen.Count - 3, seen.Select(s => Convert.ToHexString(s.Stamp)).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(Convert.ToHexString(seen.Single(s => s.Step == "label changed").Stamp), Convert.ToHexString(seen.Single(s => s.Step == "mask deleted").Stamp));
    }

    [SqlFact]
    public async Task Stamp_hashes_the_whole_canonical_text_for_an_empty_and_a_large_project()
    {
        var token = await Kit.Dataset.AdminTokenAsync();

        var empty = await Kit.Dataset.CreateProjectAsync(token);
        Assert.Equal(await Kit.ExpectedStampAsync(empty), (await Repo.GetDatasetStampAsync(token, empty, None)).Stamp);

        // 30 000 images (about a megabyte of canonical text), a third of them with a mask, and
        // eight defect types, one inactive.
        const int images = 30_000;
        var large = await Kit.Dataset.CreateProjectAsync(token);
        Assert.Equal(DatasetDbStatus.Done, await Dataset.SetProjectRoiAsync(token, large, new RegionOfInterest(1, 2, 9000, 9998), None));
        for (var i = 0; i < 8; i++)
        {
            var added = await Dataset.AddDefectTypeAsync(token, large, "Type " + i.ToString(CultureInfo.InvariantCulture), None);
            if (i == 3)
            {
                Assert.Equal(DatasetDbStatus.Done, await Dataset.UpdateDefectTypeAsync(token, added.DefectTypeId!.Value, "Type 3", false, None));
            }
        }

        await Kit.Dataset.ExecuteAsAdminAsync(
            """
            WITH n AS (SELECT TOP (@Count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS k
                       FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b)
            INSERT INTO dbo.Images (ProjectId, FileKey, Format, OriginalName, Label, Source, Split, Sha256, PerceptualHash,
                                    GroupKey, Width, Height, FileSize, CreatedByUserId, CreatedAt)
            SELECT @ProjectId, NEWID(), 'png', N'bulk.png', CASE WHEN k % 3 = 0 THEN 'defect' ELSE 'ok' END, 'file',
                   CASE WHEN k % 5 = 0 THEN 'test' ELSE 'train' END,
                   CAST(HASHBYTES('SHA2_256', CONCAT('bulk', @ProjectId, ':', k)) AS binary(32)), k, NEWID(), 640, 480, 1000,
                   (SELECT MIN(UserId) FROM dbo.Users), SYSUTCDATETIME()
            FROM n;

            INSERT INTO dbo.Annotations (ImageId, MaskKey, MaskSha256, DefectPixels, UpdatedByUserId, UpdatedAt)
            SELECT ImageId, NEWID(), CAST(CRYPT_GEN_RANDOM(32) AS binary(32)), 10, CreatedByUserId, SYSUTCDATETIME()
            FROM dbo.Images WHERE ProjectId = @ProjectId AND Label = 'defect';
            """,
            DatasetTestKit.Int("@ProjectId", large),
            DatasetTestKit.Int("@Count", images));
        Assert.Equal(images, await Kit.Dataset.CountProjectImagesAsync(large));

        var stamp = (await Repo.GetDatasetStampAsync(token, large, None)).Stamp!;
        Assert.Equal(await Kit.ExpectedStampAsync(large), stamp);

        // A change at the very end of the text changes the stamp: nothing was cut off.
        var last = await Kit.Dataset.ScalarAsAdminAsync<long>("SELECT MAX(ImageId) FROM dbo.Images WHERE ProjectId = @ProjectId;", DatasetTestKit.Int("@ProjectId", large));
        Assert.Equal("defect", await Kit.Dataset.ScalarAsAdminAsync<string>("SELECT Label FROM dbo.Images WHERE ImageId = @ImageId;", DatasetTestKit.BigInt("@ImageId", last)));
        Assert.Equal(DatasetDbStatus.Done, (await Dataset.SetImageLabelAsync(token, last, ImageLabel.Ok, None)).Status);
        var changed = (await Repo.GetDatasetStampAsync(token, large, None)).Stamp!;
        Assert.NotEqual(stamp, changed);
        Assert.Equal(await Kit.ExpectedStampAsync(large), changed);

        // And the evaluation of a large project saves, with the database's own counts.
        var saved = await Repo.SaveEvaluationAsync(token, EvaluationTestKit.Row(large, changed, EvaluationDbVerdict.Yellow), None);
        Assert.Equal(DatasetDbStatus.Done, saved.Status);
        var row = (await Repo.GetEvaluationAsync(token, saved.EvaluationId!.Value, None)).Evaluation!;
        Assert.Equal(images, row.ImageCount);
        Assert.Equal(images, row.OkCount + row.DefectCount);
        Assert.Equal(images / 5, row.TestCount);
        Assert.True(row.IsCurrent);
    }

    // ----- The race between saving and changing -----

    /// <summary>
    /// Several admins evaluate while another one keeps adding images. Every stored evaluation
    /// must describe a state that existed when it was committed: its stamp is the stamp of the
    /// dataset with exactly the images it counted (rebuilt afterwards by removing the images one
    /// by one, newest first), and, images only being added, the counts never go down from one
    /// evaluation to the next. No call may fail (deadlock or otherwise).
    /// </summary>
    [SqlFact]
    public async Task Concurrent_saves_and_dataset_changes_never_store_an_evaluation_of_another_state()
    {
        const int rounds = 8;
        const int savers = 4;
        const int savesPerSaver = 10;
        const int adds = 12;
        var token = await Kit.Dataset.AdminTokenAsync();
        var failures = new ConcurrentBag<string>();
        int stored = 0, conflicts = 0;

        for (var round = 0; round < rounds; round++)
        {
            var projectId = await Kit.Dataset.CreateProjectAsync(token);
            var statuses = new ConcurrentBag<byte>();
            using var start = new SemaphoreSlim(0);
            var roundNumber = round;

            Task Run(string name, Func<Task> body) => Task.Run(async () =>
            {
                await start.WaitAsync();
                try
                {
                    await body();
                }
                catch (SqlException ex)
                {
                    failures.Add(string.Create(CultureInfo.InvariantCulture, $"round {roundNumber}, {name}: SQL error {ex.Number}"));
                }
            });

            var tasks = new List<Task>
            {
                Run("changer", async () =>
                {
                    for (var k = 0; k < adds; k++)
                    {
                        var status = await Kit.Dataset.StatusAsync("app.usp_Images_Add", new AddImageArgs(token, projectId).ToParameters());
                        if (status != 0)
                        {
                            failures.Add($"round {roundNumber}: add returned {status}");
                        }
                    }
                }),
            };
            for (var s = 0; s < savers; s++)
            {
                tasks.Add(Run($"saver {s}", async () =>
                {
                    for (var m = 0; m < savesPerSaver; m++)
                    {
                        var stampRow = await Db.CallAsAppAsync("app.usp_DatasetEvaluations_GetStamp", DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", projectId));
                        var stamp = (byte[])stampRow!["DatasetStamp"]!;
                        statuses.Add(await Kit.Dataset.StatusAsync("app.usp_DatasetEvaluations_Save", new SaveArgs(token, projectId, stamp).ToParameters()));
                    }
                }));
            }

            start.Release(tasks.Count);
            await Task.WhenAll(tasks);

            if (statuses.Any(s => s is not (0 or 5)))
            {
                failures.Add($"round {round}: statuses {string.Join(",", statuses)}");
            }

            stored += statuses.Count(s => s == 0);
            conflicts += statuses.Count(s => s == 5);

            var evaluations = await Kit.Dataset.RowsAsAdminAsync(
                "SELECT EvaluationId, ImageCount, DatasetStamp FROM dbo.DatasetEvaluations WHERE ProjectId = @ProjectId ORDER BY EvaluationId;",
                DatasetTestKit.Int("@ProjectId", projectId));
            if (evaluations.Count != statuses.Count(s => s == 0))
            {
                failures.Add($"round {round}: {evaluations.Count} stored, {statuses.Count(s => s == 0)} reported");
            }

            for (var e = 1; e < evaluations.Count; e++)
            {
                if ((int)evaluations[e][1]! < (int)evaluations[e - 1][1]!)
                {
                    failures.Add($"round {round}: evaluation {evaluations[e][0]} counted {evaluations[e][1]} images after one that counted {evaluations[e - 1][1]}");
                }
            }

            // The stamp of every state the dataset went through, newest first.
            var stampByCount = new Dictionary<int, string>();
            for (var count = adds; count >= 0; count--)
            {
                stampByCount[count] = Convert.ToHexString((await Kit.StampAsAdminAsync(projectId))!);
                await Kit.Dataset.ExecuteAsAdminAsync(
                    "DELETE FROM dbo.Images WHERE ImageId = (SELECT MAX(ImageId) FROM dbo.Images WHERE ProjectId = @ProjectId);",
                    DatasetTestKit.Int("@ProjectId", projectId));
            }

            foreach (var evaluation in evaluations)
            {
                var count = (int)evaluation[1]!;
                if (!stampByCount.TryGetValue(count, out var expected) || expected != Convert.ToHexString((byte[])evaluation[2]!))
                {
                    failures.Add($"round {round}: evaluation {evaluation[0]} has a stamp that is not the stamp of the state with {count} images");
                }
            }
        }

        output.WriteLine($"stored {stored}, conflicts {conflicts}, failures {failures.Count}");
        foreach (var failure in failures.Take(100))
        {
            output.WriteLine(failure);
        }

        Assert.Empty(failures);

        // The race was real: some saves met a change, others did not.
        Assert.True(stored > 0, "No evaluation was stored.");
        Assert.True(conflicts > 0, "No save met a concurrent change: the test did not exercise the race.");
    }

    // ----- Constraints hold for any writer -----

    [SqlFact]
    public async Task Constraints_hold_even_for_a_writer_that_bypasses_the_procedures()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var projectId = await Kit.Dataset.CreateProjectAsync(token);

        var valid = new DirectEvaluation(projectId);
        await InsertAsAdminAsync(valid);

        var cases = new (string Constraint, DirectEvaluation Row)[]
        {
            ("CK_DatasetEvaluations_VerdictCounts", valid with { Verdict = "green", ErrorCount = 1 }),
            ("CK_DatasetEvaluations_VerdictCounts", valid with { Verdict = "green", ErrorCount = 0, WarningCount = 1 }),
            ("CK_DatasetEvaluations_VerdictCounts", valid with { Verdict = "yellow", ErrorCount = 0, WarningCount = 0 }),
            ("CK_DatasetEvaluations_VerdictCounts", valid with { Verdict = "yellow", ErrorCount = 2, WarningCount = 1 }),
            ("CK_DatasetEvaluations_VerdictCounts", valid with { Verdict = "red", ErrorCount = 0 }),
            ("CK_DatasetEvaluations_ScoreCap", valid with { Score = 50 }),
            ("CK_DatasetEvaluations_ScoreCap", valid with { Verdict = "yellow", ErrorCount = 0, WarningCount = 1, Score = 90 }),
            ("CK_DatasetEvaluations_Score", valid with { Verdict = "green", ErrorCount = 0, Score = 101 }),
            ("CK_DatasetEvaluations_Verdict", valid with { Verdict = "Red" }),
            ("CK_DatasetEvaluations_Verdict", valid with { Verdict = "red " }),
            ("CK_DatasetEvaluations_Verdict", valid with { Verdict = "blue" }),
            ("CK_DatasetEvaluations_Report", valid with { Report = "not json" }),
            ("CK_DatasetEvaluations_Report", valid with { Report = "" }),
            ("CK_DatasetEvaluations_Report", valid with { Report = EvaluationTestKit.JsonOfLength(262_145) }),
            ("CK_DatasetEvaluations_EngineVersion", valid with { EngineVersion = "" }),
            ("CK_DatasetEvaluations_EngineVersion", valid with { EngineVersion = "0.5 0" }),
            ("CK_DatasetEvaluations_Counts", valid with { ImageCount = 3, OkCount = 1, DefectCount = 1 }),
            ("CK_DatasetEvaluations_Counts", valid with { ImageCount = 2, OkCount = 1, DefectCount = 1, TestCount = 3 }),
            ("CK_DatasetEvaluations_ErrorCount", valid with { Verdict = "green", ErrorCount = -1, Score = 10 }),
            ("CK_DatasetEvaluations_DurationMs", valid with { DurationMs = -1 }),
        };

        var failures = new List<string>();
        foreach (var (constraint, row) in cases)
        {
            try
            {
                await InsertAsAdminAsync(row);
                failures.Add($"accepted: {row}");
            }
            catch (SqlException ex) when (ex.Number == 547 && ex.Message.Contains(constraint, StringComparison.Ordinal))
            {
                // Refused by the expected constraint.
            }
            catch (SqlException ex)
            {
                failures.Add($"{row}: error {ex.Number} {ex.Message}");
            }
        }

        // The thresholds, likewise.
        foreach (var (constraint, sql) in new[]
        {
            ("CK_Projects_MinOkImages", "UPDATE dbo.Projects SET MinOkImages = 9 WHERE ProjectId = @ProjectId;"),
            ("CK_Projects_MinOkImages", "UPDATE dbo.Projects SET MinOkImages = 100001 WHERE ProjectId = @ProjectId;"),
            ("CK_Projects_MinImagesPerDefectType", "UPDATE dbo.Projects SET MinImagesPerDefectType = 4 WHERE ProjectId = @ProjectId;"),
            ("CK_Projects_TargetAccuracyPermille", "UPDATE dbo.Projects SET TargetAccuracyPermille = 1000 WHERE ProjectId = @ProjectId;"),
            ("CK_Projects_TargetAccuracyPermille", "UPDATE dbo.Projects SET TargetAccuracyPermille = 899 WHERE ProjectId = @ProjectId;"),
        })
        {
            try
            {
                await Kit.Dataset.ExecuteAsAdminAsync(sql, DatasetTestKit.Int("@ProjectId", projectId));
                failures.Add($"accepted: {sql}");
            }
            catch (SqlException ex) when (ex.Number == 547 && ex.Message.Contains(constraint, StringComparison.Ordinal))
            {
            }
            catch (SqlException ex)
            {
                failures.Add($"{sql}: error {ex.Number} {ex.Message}");
            }
        }

        Assert.Empty(failures);
        Assert.Equal(1, await Kit.CountEvaluationsAsync(projectId));
    }

    // ----- Secrets never reach plans -----

    [SqlFact]
    public async Task Session_tokens_used_by_the_evaluation_procedures_never_reach_query_store_or_cached_plans()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10);
        await database.EnableQueryStoreAsync();
        using (var setup = database.CreateApp())
        {
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateFirstAdminAsync("Evq.Admin", "evaluation qs admin pass 1"));
            Assert.Equal(LoginStatus.Success, (await setup.Auth.LoginAsync("Evq.Admin", "evaluation qs admin pass 1")).Status);
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateUserAsync("Evq.Operator", "evaluation qs operator pass", Role.Operator));
        }

        var kit = new EvaluationTestKit(database);
        var repo = kit.Repository;
        var admin = await kit.Dataset.TokenAsync("Evq.Admin", "evaluation qs admin pass 1");
        var op = await kit.Dataset.TokenAsync("Evq.Operator", "evaluation qs operator pass");

        // Every procedure, with the success path and the refused paths.
        var projectId = (await kit.TrainableProjectAsync(admin)).ProjectId;
        Assert.Equal(DatasetDbStatus.Done, await repo.SetProjectThresholdsAsync(admin, projectId, new QualityThresholds(10, 6, 950), None));
        var stamp = (await repo.GetDatasetStampAsync(admin, projectId, None)).Stamp!;
        var saved = await repo.SaveEvaluationAsync(admin, EvaluationTestKit.Row(projectId, stamp, EvaluationDbVerdict.Green), None);
        Assert.Equal(DatasetDbStatus.Done, saved.Status);
        Assert.Equal(DatasetDbStatus.Conflict, (await repo.SaveEvaluationAsync(admin, EvaluationTestKit.Row(projectId, RandomNumberGenerator.GetBytes(32), EvaluationDbVerdict.Red), None)).Status);
        Assert.Equal(DatasetDbStatus.InvalidInput, (await repo.SaveEvaluationAsync(admin, EvaluationTestKit.Row(projectId, stamp, EvaluationDbVerdict.Red) with { Report = "x" }, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await repo.ListEvaluationsAsync(admin, projectId, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await repo.GetEvaluationAsync(admin, saved.EvaluationId!.Value, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await kit.Dataset.Repository.ListProjectsAsync(admin, true, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, await kit.Dataset.Repository.SetProjectArchivedAsync(admin, projectId, true, None));
        Assert.Equal(DatasetDbStatus.Archived, await repo.SetProjectThresholdsAsync(admin, projectId, QualityThresholds.Default, None));
        Assert.Equal(DatasetDbStatus.Archived, (await repo.SaveEvaluationAsync(admin, EvaluationTestKit.Row(projectId, stamp, EvaluationDbVerdict.Red), None)).Status);
        async Task CallEveryProcedureAsync()
        {
            foreach (var procedure in EvaluationTestKit.Procedures)
            {
                await database.CallAsAppAllAsync(procedure, EvaluationTestKit.WellFormedParameters(procedure, op, projectId, saved.EvaluationId!.Value, stamp));
            }
        }

        await CallEveryProcedureAsync();
        await database.FlushQueryStoreAsync();

        // Sanity: each source is populated and searchable, so a zero below is meaningful.
        var table = await database.SearchPlansPopulatedAsync("DatasetEvaluations", s => s.QueryStorePlans > 0 && s.QueryStoreTexts > 0 && s.CachedPlans > 0, CallEveryProcedureAsync);
        var procedureText = await database.SearchPlansPopulatedAsync("usp_DatasetEvaluations_Save", s => s.CachedSqlTexts > 0, CallEveryProcedureAsync);
        output.WriteLine($"sanity: {table} / {procedureText}");
        Assert.True(table.QueryStorePlans > 0, "Query Store has no plan mentioning DatasetEvaluations.");
        Assert.True(table.QueryStoreTexts > 0, "Query Store has no query text mentioning DatasetEvaluations.");
        Assert.True(table.CachedPlans > 0, "The plan cache has no plan mentioning DatasetEvaluations.");
        Assert.True(procedureText.CachedSqlTexts > 0, "The plan cache has no SQL text for usp_DatasetEvaluations_Save.");

        var leaks = new List<string>();
        foreach (var (kind, token) in new[] { ("admin token", admin), ("operator token", op) })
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

    private async Task<(string Name, int Id)> CreateAdminAsync()
    {
        var name = "evadm." + Guid.NewGuid().ToString("N")[..12];
        using (var app = Db.CreateApp())
        {
            Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword)).Status);
            Assert.Equal(CreateUserStatus.Created, await app.Auth.CreateUserAsync(name, AdminPassword, Role.Admin));
        }

        return (name, await Db.GetUserIdAsync(name));
    }

    private Task InsertAsAdminAsync(DirectEvaluation row) =>
        Kit.Dataset.ExecuteAsAdminAsync(
            """
            INSERT INTO dbo.DatasetEvaluations (ProjectId, DatasetStamp, Score, Verdict, ErrorCount, WarningCount, ImageCount, OkCount,
                                                DefectCount, TestCount, DurationMs, EngineVersion, Report, CreatedByUserId, CreatedAt)
            VALUES (@ProjectId, CAST(CRYPT_GEN_RANDOM(32) AS binary(32)), @Score, @Verdict, @ErrorCount, @WarningCount, @ImageCount, @OkCount,
                    @DefectCount, @TestCount, @DurationMs, @EngineVersion, @Report, (SELECT MIN(UserId) FROM dbo.Users), SYSUTCDATETIME());
            """,
            DatasetTestKit.Int("@ProjectId", row.ProjectId),
            new SqlParameter("@Score", SqlDbType.Int) { Value = row.Score },
            DatasetTestKit.VarChar("@Verdict", row.Verdict),
            DatasetTestKit.Int("@ErrorCount", row.ErrorCount),
            DatasetTestKit.Int("@WarningCount", row.WarningCount),
            DatasetTestKit.Int("@ImageCount", row.ImageCount),
            DatasetTestKit.Int("@OkCount", row.OkCount),
            DatasetTestKit.Int("@DefectCount", row.DefectCount),
            DatasetTestKit.Int("@TestCount", row.TestCount),
            DatasetTestKit.Int("@DurationMs", row.DurationMs),
            DatasetTestKit.VarChar("@EngineVersion", row.EngineVersion),
            new SqlParameter("@Report", SqlDbType.NVarChar, -1) { Value = row.Report });

    /// <summary>A row for a direct INSERT; the defaults are valid.</summary>
    private sealed record DirectEvaluation(int ProjectId)
    {
        public int Score { get; init; } = 10;

        public string Verdict { get; init; } = "red";

        public int ErrorCount { get; init; } = 1;

        public int WarningCount { get; init; }

        public int ImageCount { get; init; } = 2;

        public int OkCount { get; init; } = 1;

        public int DefectCount { get; init; } = 1;

        public int TestCount { get; init; } = 1;

        public int DurationMs { get; init; } = 10;

        public string EngineVersion { get; init; } = "0.5.0";

        public string Report { get; init; } = "{}";

        public override string ToString() =>
            $"{Verdict} score {Score} errors {ErrorCount} warnings {WarningCount} images {ImageCount}/{OkCount}/{DefectCount}/{TestCount} duration {DurationMs} engine '{EngineVersion}' report length {Report.Length}";
    }
}
