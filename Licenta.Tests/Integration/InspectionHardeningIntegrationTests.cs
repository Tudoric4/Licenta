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
/// Attacks on migration 007: privileges, the constraints that hold whoever writes, races between
/// Adds, Champion changes and lists, a list that must not wait for an Add, and secrets in plans.
/// Races call the procedures directly, as the low-privilege login: the repository retries a
/// deadlock once, which would hide exactly what these tests look for.
/// </summary>
[Collection(SqlServerTests.Name)]
public sealed class InspectionHardeningIntegrationTests(SharedDatabaseFixture fixture, ITestOutputHelper output)
{
    private const string SetChampion = "app.usp_Models_SetChampion";

    private InspectionTestKit Kit { get; } = new(fixture.Database);

    private IInspectionRepository Repo => Kit.Repository;

    private SqlTestDatabase Db => fixture.Database;

    private static CancellationToken None => CancellationToken.None;

    // ----- Privileges -----

    [SqlFact]
    public async Task Application_login_cannot_reach_the_inspection_table_or_the_session_helper_directly()
    {
        string[] statements =
        [
            "SELECT TOP (1) * FROM dbo.Inspections;",
            "SELECT COUNT(*) FROM dbo.Inspections;",
            "DELETE FROM dbo.Inspections;",
            "UPDATE dbo.Inspections SET IsDefect = 0;",
            "INSERT INTO dbo.Inspections (ProjectId, ImageKey, HasMask, Source, OriginalName, ModelKey, ModelVersion, IsDefect, DefectProbability, Threshold, DefectTypeId, PatchcoreScore, SegformerScore, UnetppScore, DefectPixels, InferenceMs, UserId, CreatedAt) VALUES (1, NEWID(), 0, 2, NULL, NEWID(), 1, 0, 0.1, 0.5, NULL, 0, 0, 0, 0, 0, 1, SYSUTCDATETIME());",
            "DECLARE @Id int; EXEC internal.usp_Session_RequireUser 0x00, '2026-01-01', @Id OUTPUT;",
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

    // ----- Constraints hold for any writer -----

    [SqlFact]
    public async Task Constraints_hold_even_for_a_writer_that_bypasses_the_procedures()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.ProjectWithChampionAsync(token);
        var other = await Kit.ProjectWithChampionAsync(token);
        var ok = await Repo.AddInspectionAsync(token, InspectionTestKit.Ok(project.ProjectId, project.ChampionKey), None);
        var defect = await Repo.AddInspectionAsync(token, InspectionTestKit.Defect(project.ProjectId, project.ChampionKey), None);
        Assert.Equal((InspectionDbStatus.Done, InspectionDbStatus.Done), (ok.Status, defect.Status));
        var okId = ok.InspectionId!.Value;
        var defectId = defect.InspectionId!.Value;

        // Each statement must be refused by the named constraint (an OK folder row and a DEFECT camera row with a type).
        var cases = new (string Name, string Sql, long Id)[]
        {
            ("CK_Inspections_ImageKey", "UPDATE dbo.Inspections SET ImageKey = '00000000-0000-0000-0000-000000000000' WHERE InspectionId = @Id;", okId),
            ("UQ_Inspections_ImageKey", "UPDATE dbo.Inspections SET ImageKey = (SELECT ImageKey FROM dbo.Inspections WHERE InspectionId = @Other) WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_Source", "UPDATE dbo.Inspections SET Source = 3 WHERE InspectionId = @Id;", defectId),
            ("CK_Inspections_Source", "UPDATE dbo.Inspections SET Source = 0 WHERE InspectionId = @Id;", defectId),
            ("CK_Inspections_ModelKey", "UPDATE dbo.Inspections SET ModelKey = '00000000-0000-0000-0000-000000000000' WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_ModelVersion", "UPDATE dbo.Inspections SET ModelVersion = 0 WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_DefectProbability", "UPDATE dbo.Inspections SET DefectProbability = -0.1 WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_DefectProbability", "UPDATE dbo.Inspections SET DefectProbability = 1.01 WHERE InspectionId = @Id;", defectId),
            ("CK_Inspections_Threshold", "UPDATE dbo.Inspections SET Threshold = 1.5 WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_Threshold", "UPDATE dbo.Inspections SET Threshold = -0.5 WHERE InspectionId = @Id;", defectId),
            ("CK_Inspections_PatchcoreScore", "UPDATE dbo.Inspections SET PatchcoreScore = -1 WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_SegformerScore", "UPDATE dbo.Inspections SET SegformerScore = 1.01 WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_SegformerScore", "UPDATE dbo.Inspections SET SegformerScore = -0.01 WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_UnetppScore", "UPDATE dbo.Inspections SET UnetppScore = -0.01 WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_UnetppScore", "UPDATE dbo.Inspections SET UnetppScore = 1.01 WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_DefectPixels", "UPDATE dbo.Inspections SET DefectPixels = 262145 WHERE InspectionId = @Id;", defectId),
            ("CK_Inspections_InferenceMs", "UPDATE dbo.Inspections SET InferenceMs = 600001 WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_InferenceMs", "UPDATE dbo.Inspections SET InferenceMs = -1 WHERE InspectionId = @Id;", okId),

            // The verdict is exactly probability >= threshold.
            ("CK_Inspections_Verdict", "UPDATE dbo.Inspections SET IsDefect = 1 WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_Verdict", "UPDATE dbo.Inspections SET Threshold = DefectProbability WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_Verdict", "UPDATE dbo.Inspections SET Threshold = 0.95 WHERE InspectionId = @Id;", defectId),

            // A mask exactly when pixels are marked; a type exactly for a DEFECT verdict with pixels.
            ("CK_Inspections_Mask", "UPDATE dbo.Inspections SET HasMask = 1 WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_Mask", "UPDATE dbo.Inspections SET HasMask = 0 WHERE InspectionId = @Id;", defectId),
            ("CK_Inspections_Mask|CK_Inspections_DefectType", "UPDATE dbo.Inspections SET DefectPixels = 0 WHERE InspectionId = @Id;", defectId),
            ("CK_Inspections_DefectType", "UPDATE dbo.Inspections SET DefectTypeId = NULL WHERE InspectionId = @Id;", defectId),
            ("CK_Inspections_DefectType", "UPDATE dbo.Inspections SET DefectTypeId = @Type WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_DefectType", "UPDATE dbo.Inspections SET DefectTypeId = @Type, HasMask = 1, DefectPixels = 5 WHERE InspectionId = @Id;", okId),

            // A type of the same project only.
            ("FK_Inspections_DefectTypes", "UPDATE dbo.Inspections SET DefectTypeId = @OtherType WHERE InspectionId = @Id;", defectId),
            ("FK_Inspections_DefectTypes", "UPDATE dbo.Inspections SET ProjectId = @OtherProject WHERE InspectionId = @Id;", defectId),
            ("FK_Inspections_DefectTypes", "UPDATE dbo.Inspections SET DefectTypeId = 2147483647 WHERE InspectionId = @Id;", defectId),
            ("FK_Inspections_Projects", "UPDATE dbo.Inspections SET ProjectId = 2147483647 WHERE InspectionId = @Id;", okId),
            ("FK_Inspections_Users", "UPDATE dbo.Inspections SET UserId = 2147483647 WHERE InspectionId = @Id;", okId),

            // A file name (no folder) for a folder image, nothing for a camera frame.
            ("CK_Inspections_OriginalName", "UPDATE dbo.Inspections SET OriginalName = NULL WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_OriginalName", "UPDATE dbo.Inspections SET OriginalName = N'' WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_OriginalName", "UPDATE dbo.Inspections SET OriginalName = N'dir\\part.png' WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_OriginalName", "UPDATE dbo.Inspections SET OriginalName = N'dir/part.png' WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_OriginalName", "UPDATE dbo.Inspections SET OriginalName = N'part' + NCHAR(9) + N'.png' WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_OriginalName", "UPDATE dbo.Inspections SET Source = 2 WHERE InspectionId = @Id;", okId),
            ("CK_Inspections_OriginalName", "UPDATE dbo.Inspections SET OriginalName = N'frame.png' WHERE InspectionId = @Id;", defectId),
            ("CK_Inspections_OriginalName", "UPDATE dbo.Inspections SET Source = 1 WHERE InspectionId = @Id;", defectId),
        };

        var before = await Kit.SnapshotAsync();
        var failures = new List<string>();
        foreach (var (name, sql, id) in cases)
        {
            try
            {
                await Kit.Dataset.ExecuteAsAdminAsync(
                    sql,
                    DatasetTestKit.BigInt("@Id", id),
                    DatasetTestKit.BigInt("@Other", id == okId ? defectId : okId),
                    DatasetTestKit.Int("@Type", project.DefectTypeId),
                    DatasetTestKit.Int("@OtherType", other.DefectTypeId),
                    DatasetTestKit.Int("@OtherProject", other.ProjectId));
                failures.Add($"accepted: {sql}");
            }
            catch (SqlException ex) when (ex.Number is 547 or 2601 or 2627 && name.Split('|').Any(n => ex.Message.Contains(n, StringComparison.Ordinal)))
            {
                // Refused by the expected constraint.
            }
            catch (SqlException ex)
            {
                failures.Add($"{name}: error {ex.Number} {ex.Message}");
            }
        }

        Assert.Empty(failures);
        Assert.Equal(before, await Kit.SnapshotAsync());
    }

    // ----- A list never waits for an Add -----

    /// <summary>
    /// An Add is held open in the middle of its transaction (the project's row locked, a row
    /// inserted and the project's oldest one deleted, nothing committed). Lists of that project and
    /// of every project, the projects list and the Champion must answer at once, without the
    /// uncommitted rows; an Add of another project goes through.
    /// </summary>
    [SqlFact]
    public async Task Lists_and_reads_do_not_wait_for_an_add_in_progress()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var held = await Kit.ProjectWithChampionAsync(token);
        var free = await Kit.ProjectWithChampionAsync(token);
        var oldest = await Repo.AddInspectionAsync(token, InspectionTestKit.Ok(held.ProjectId, held.ChampionKey), None);
        var kept = await Repo.AddInspectionAsync(token, InspectionTestKit.Ok(held.ProjectId, held.ChampionKey), None);
        var adminId = await Db.GetUserIdAsync(SharedDatabaseFixture.AdminName);

        var connection = new SqlConnection(Kit.Dataset.AdminConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await using (transaction.ConfigureAwait(false))
            {
                // What usp_Inspections_Add holds while it records an inspection and applies the retention.
                using (var command = new SqlCommand(
                    """
                    SELECT ProjectId FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK) WHERE ProjectId = @ProjectId;
                    INSERT INTO dbo.Inspections (ProjectId, ImageKey, HasMask, Source, OriginalName, ModelKey, ModelVersion, IsDefect, DefectProbability,
                                                 Threshold, DefectTypeId, PatchcoreScore, SegformerScore, UnetppScore, DefectPixels, InferenceMs, UserId, CreatedAt)
                    VALUES (@ProjectId, NEWID(), 0, 2, NULL, @ModelKey, 1, 0, 0.1, 0.5, NULL, 0, 0, 0, 0, 0, @UserId, SYSUTCDATETIME());
                    DELETE FROM dbo.Inspections WHERE InspectionId = @Oldest;
                    """,
                    connection,
                    transaction))
                {
                    command.Parameters.AddRange(
                    [
                        DatasetTestKit.Int("@ProjectId", held.ProjectId),
                        DatasetTestKit.UniqueIdentifier("@ModelKey", held.ChampionKey),
                        DatasetTestKit.Int("@UserId", adminId),
                        DatasetTestKit.BigInt("@Oldest", oldest.InspectionId),
                    ]);
                    await command.ExecuteNonQueryAsync();
                }

                // Each read must finish well within the timeout; a wait for the held locks would not.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var ct = timeout.Token;

                var project = await Repo.ListInspectionsAsync(token, InspectionTestKit.Page(held.ProjectId), ct);
                Assert.Equal(InspectionDbStatus.Done, project.Status);
                Assert.Equal([kept.InspectionId!.Value], project.Rows.Select(r => r.InspectionId));

                var everything = await Repo.ListInspectionsAsync(token, InspectionTestKit.Page(null), ct);
                Assert.Equal(InspectionDbStatus.Done, everything.Status);
                Assert.Equal(kept.InspectionId, everything.Rows[0].InspectionId);

                Assert.Equal(InspectionDbStatus.Done, (await Repo.ListInspectionProjectsAsync(token, true, ct)).Status);
                Assert.Equal(InspectionDbStatus.Done, (await Repo.GetChampionAsync(token, held.ProjectId, ct)).Status);
                Assert.Equal(InspectionDbStatus.Done, (await Repo.AddInspectionAsync(token, InspectionTestKit.Ok(free.ProjectId, free.ChampionKey), ct)).Status);

                await transaction.RollbackAsync();
            }
        }

        Assert.Equal(2, await Kit.CountAsync(held.ProjectId));
    }

    // ----- Races -----

    /// <summary>
    /// Two Adds with one image key, in the same project or in two projects, at the same moment:
    /// one is recorded, the other is told the key is recorded (5), never an error, one row.
    /// </summary>
    [SqlFact]
    public async Task Concurrent_adds_with_one_image_key_record_one_row()
    {
        const int rounds = 15;
        var token = await Kit.Dataset.AdminTokenAsync();
        var first = await Kit.ProjectWithChampionAsync(token);
        var second = await Kit.ProjectWithChampionAsync(token);
        var failures = new ConcurrentBag<string>();

        for (var round = 0; round < rounds; round++)
        {
            var key = Guid.NewGuid();
            InspectedProject[] targets = round % 2 == 0 ? [first, second] : [first, first];
            var statuses = new ConcurrentBag<byte>();
            await RaceAsync(failures, round, Enumerable.Range(0, 2).Select<int, (string, Func<Task>)>(i => ($"add {i}", async () =>
                statuses.Add(await Kit.Dataset.StatusAsync(
                    InspectionTestKit.Add,
                    new InspectionAddArgs(token, targets[i].ProjectId, targets[i].ChampionKey) { ImageKey = key }.ToParameters())))).ToArray());

            if (statuses.Order().ToArray() is not [0, 5])
            {
                failures.Add($"round {round}: statuses {string.Join(",", statuses)}");
            }

            var stored = await Kit.Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Inspections WHERE ImageKey = @Key;", DatasetTestKit.UniqueIdentifier("@Key", key));
            if (stored != 1)
            {
                failures.Add($"round {round}: {stored} rows with the key");
            }
        }

        Report(failures);
        Assert.Empty(failures);
    }

    /// <summary>
    /// Adds in two projects, lists and a Champion change of the first project, all at once. No
    /// call may fail (a deadlock included). Every Add with the old Champion's key is either
    /// recorded with that model's version or refused with 4, and the Champion change goes through.
    /// </summary>
    [SqlFact]
    public async Task Adds_lists_and_champion_changes_do_not_deadlock()
    {
        const int rounds = 12;
        var token = await Kit.Dataset.AdminTokenAsync();
        var switching = await Kit.ProjectWithChampionAsync(token);
        var steady = await Kit.ProjectWithChampionAsync(token);
        var failures = new ConcurrentBag<string>();
        var champion = (Key: switching.ChampionKey, Version: switching.ChampionVersion);
        var refusedAfterChange = 0;

        for (var round = 0; round < rounds; round++)
        {
            var (_, challenger) = await Kit.Training.TrainAsync(token, switching.ProjectId);
            var challengerKey = await Kit.Training.ModelKeyAsync(challenger.ModelId!.Value);
            var statuses = new ConcurrentBag<(string Call, byte Status, Guid Key)>();
            var racers = new List<(string, Func<Task>)>
            {
                ("champion", async () => statuses.Add(("champion", await Kit.Dataset.StatusAsync(
                    SetChampion, DatasetTestKit.Token(token), DatasetTestKit.BigInt("@ModelId", challenger.ModelId!.Value)), Guid.Empty))),
                ("list project", async () => statuses.Add(("list", await Kit.Dataset.StatusAsync(InspectionTestKit.List, InspectionTestKit.ListArgs(token, switching.ProjectId, 50)), Guid.Empty))),
                ("list all", async () => statuses.Add(("list", await Kit.Dataset.StatusAsync(InspectionTestKit.List, InspectionTestKit.ListArgs(token, null, 50)), Guid.Empty))),
                ("projects", async () => statuses.Add(("list", await Kit.Dataset.StatusAsync(InspectionTestKit.ProjectsList, DatasetTestKit.Token(token), DatasetTestKit.Bit("@IncludeArchived", true)), Guid.Empty))),
                ("interval", async () => statuses.Add(("list", await Kit.Dataset.StatusAsync(
                    InspectionTestKit.AutoRecordSet, DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", switching.ProjectId), DatasetTestKit.Int("@Seconds", round + 1)), Guid.Empty))),
                ("get champion", async () => statuses.Add(("list", await Kit.Dataset.StatusAsync(InspectionTestKit.ChampionGet, DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", switching.ProjectId)), Guid.Empty))),
            };
            racers.AddRange(Enumerable.Range(0, 4).Select<int, (string, Func<Task>)>(i => ($"add switching {i}", async () =>
            {
                var args = new InspectionAddArgs(token, switching.ProjectId, champion.Key);
                statuses.Add(("add switching", await Kit.Dataset.StatusAsync(InspectionTestKit.Add, args.ToParameters()), args.ImageKey!.Value));
            })));
            racers.AddRange(Enumerable.Range(0, 2).Select<int, (string, Func<Task>)>(i => ($"add steady {i}", async () =>
                statuses.Add(("add steady", await Kit.Dataset.StatusAsync(InspectionTestKit.Add, new InspectionAddArgs(token, steady.ProjectId, steady.ChampionKey).ToParameters()), Guid.Empty)))));
            await RaceAsync(failures, round, racers.ToArray());

            if (statuses.Count != racers.Count
                || statuses.Any(s => s.Call is "champion" or "list" or "add steady" && s.Status != 0)
                || statuses.Any(s => s.Call == "add switching" && s.Status is not (0 or 4)))
            {
                failures.Add($"round {round}: {string.Join(", ", statuses.Select(s => $"{s.Call} {s.Status}"))}");
            }

            // A recorded row names the model that was the Champion when it was committed.
            foreach (var (_, status, key) in statuses.Where(s => s.Call == "add switching"))
            {
                var stored = await Kit.Dataset.RowsAsAdminAsync(
                    "SELECT ModelKey, ModelVersion FROM dbo.Inspections WHERE ImageKey = @Key;", DatasetTestKit.UniqueIdentifier("@Key", key));
                if (status == 0 && (stored.Count != 1 || (Guid)stored[0][0]! != champion.Key || (int)stored[0][1]! != champion.Version))
                {
                    failures.Add($"round {round}: a recorded row does not name the Champion that computed it");
                }

                if (status == 4 && stored.Count != 0)
                {
                    failures.Add($"round {round}: a refused Add wrote a row");
                }

                refusedAfterChange += status == 4 ? 1 : 0;
            }

            champion = (challengerKey, challenger.Version!.Value);
        }

        output.WriteLine($"Adds refused after the Champion changed: {refusedAfterChange}");
        Report(failures);
        Assert.Empty(failures);
    }

    /// <summary>
    /// Two projects that keep the full 10 000 inspections are inspected at once, so every Add
    /// also deletes its project's oldest row. No call may fail; each project keeps 10 000.
    /// </summary>
    [SqlFact]
    public async Task Adds_of_two_full_projects_with_retention_do_not_deadlock()
    {
        const int rounds = 10;
        var token = await Kit.Dataset.AdminTokenAsync();
        var projects = new[] { await Kit.ProjectWithChampionAsync(token), await Kit.ProjectWithChampionAsync(token) };
        var adminId = await Db.GetUserIdAsync(SharedDatabaseFixture.AdminName);
        foreach (var project in projects)
        {
            await Kit.FillAsync(project.ProjectId, InspectionDbRules.KeptPerProject, project.ChampionKey, adminId);
        }

        var failures = new ConcurrentBag<string>();
        for (var round = 0; round < rounds; round++)
        {
            var statuses = new ConcurrentBag<byte>();
            await RaceAsync(failures, round, Enumerable.Range(0, 6).Select<int, (string, Func<Task>)>(i => ($"add {i % 2}", async () =>
            {
                var target = projects[i % 2];
                var sets = await Db.CallAsAppAllAsync(InspectionTestKit.Add, new InspectionAddArgs(token, target.ProjectId, target.ChampionKey).ToParameters());
                statuses.Add((byte)sets[0][0]["Status"]!);
                if (sets.Count != 2 || sets[1].Count != 1)
                {
                    failures.Add($"round {round}: an Add on a full project did not delete exactly one row");
                }
            })).ToArray());

            if (statuses.Any(s => s != 0))
            {
                failures.Add($"round {round}: statuses {string.Join(",", statuses)}");
            }
        }

        foreach (var project in projects)
        {
            var stored = await Kit.CountAsync(project.ProjectId);
            if (stored != InspectionDbRules.KeptPerProject)
            {
                failures.Add($"project {project.ProjectId}: {stored} kept");
            }
        }

        Report(failures);
        Assert.Empty(failures);
    }

    // ----- Secrets never reach plans -----

    [SqlFact]
    public async Task Session_tokens_used_by_the_inspection_procedures_never_reach_query_store_or_cached_plans()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10);
        await database.EnableQueryStoreAsync();
        using (var setup = database.CreateApp())
        {
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateFirstAdminAsync("Inq.Admin", "inspection qs admin pass 1"));
            Assert.Equal(LoginStatus.Success, (await setup.Auth.LoginAsync("Inq.Admin", "inspection qs admin pass 1")).Status);
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateUserAsync("Inq.Operator", "inspection qs operator pass", Role.Operator));
        }

        var kit = new InspectionTestKit(database);
        var repo = kit.Repository;
        var admin = await kit.Dataset.TokenAsync("Inq.Admin", "inspection qs admin pass 1");
        var op = await kit.Dataset.TokenAsync("Inq.Operator", "inspection qs operator pass");
        var stranger = RandomNumberGenerator.GetBytes(32);

        // Every procedure, with the success path and each refusal.
        var project = await kit.ProjectWithChampionAsync(admin);
        var bare = await kit.Dataset.CreateProjectAsync(admin);
        Assert.Equal(InspectionDbStatus.Done, (await repo.ListInspectionProjectsAsync(op, true, None)).Status);
        Assert.Equal(InspectionDbStatus.Done, (await repo.GetChampionAsync(op, project.ProjectId, None)).Status);
        Assert.Equal(InspectionDbStatus.NoChampion, (await repo.GetChampionAsync(op, bare, None)).Status);
        Assert.Equal(InspectionDbStatus.ProjectUnavailable, (await repo.GetChampionAsync(op, int.MaxValue, None)).Status);
        var recorded = InspectionTestKit.Defect(project.ProjectId, project.ChampionKey);
        Assert.Equal(InspectionDbStatus.Done, (await repo.AddInspectionAsync(op, recorded, None)).Status);
        Assert.Equal(InspectionDbStatus.AlreadyRecorded, (await repo.AddInspectionAsync(op, recorded, None)).Status);
        Assert.Equal(InspectionDbStatus.NotChampion, (await repo.AddInspectionAsync(admin, InspectionTestKit.Ok(project.ProjectId, Guid.NewGuid()), None)).Status);
        Assert.Equal(InspectionDbStatus.ProjectUnavailable, (await repo.AddInspectionAsync(admin, InspectionTestKit.Ok(int.MaxValue, Guid.NewGuid()), None)).Status);
        Assert.Equal(InspectionDbStatus.InvalidInput, (await repo.AddInspectionAsync(admin, InspectionTestKit.Ok(project.ProjectId, project.ChampionKey) with { InferenceMs = -1 }, None)).Status);
        Assert.Equal(InspectionDbStatus.InvalidInput, (await repo.AddInspectionAsync(op, InspectionTestKit.Defect(project.ProjectId, project.ChampionKey) with { DefectClassIndex = 7 }, None)).Status);
        Assert.Equal(InspectionDbStatus.Done, (await repo.AddInspectionAsync(admin, InspectionTestKit.Ok(project.ProjectId, project.ChampionKey), None)).Status);
        Assert.Equal(InspectionDbStatus.Done, (await repo.ListInspectionsAsync(op, InspectionTestKit.Page(project.ProjectId), None)).Status);
        Assert.Equal(InspectionDbStatus.Done, (await repo.ListInspectionsAsync(admin, InspectionTestKit.Page(null) with { IsDefect = true, Source = InspectionDbSource.Camera, FromUtc = DateTime.UtcNow.AddDays(-1), ToUtc = DateTime.UtcNow.AddDays(1), BeforeId = long.MaxValue }, None)).Status);
        Assert.Equal(InspectionDbStatus.InvalidInput, (await repo.ListInspectionsAsync(op, InspectionTestKit.Page(project.ProjectId) with { Take = 0 }, None)).Status);
        async Task CallEveryProcedureAsync()
        {
            foreach (var procedure in InspectionTestKit.Procedures)
            {
                Assert.Equal((byte)1, await kit.Dataset.StatusAsync(procedure, InspectionTestKit.WellFormedParameters(procedure, stranger, project.ProjectId, project.ChampionKey)));
            }
        }

        await CallEveryProcedureAsync();
        await database.FlushQueryStoreAsync();

        // Sanity: each source is populated and searchable, so a zero below is meaningful.
        var table = await database.SearchPlansPopulatedAsync("Inspections", s => s.QueryStorePlans > 0 && s.QueryStoreTexts > 0 && s.CachedPlans > 0, CallEveryProcedureAsync);
        var procedureText = await database.SearchPlansPopulatedAsync("usp_Inspections_Add", s => s.CachedSqlTexts > 0, CallEveryProcedureAsync);
        output.WriteLine($"sanity: {table} / {procedureText}");
        Assert.True(table.QueryStorePlans > 0, "Query Store has no plan mentioning Inspections.");
        Assert.True(table.QueryStoreTexts > 0, "Query Store has no query text mentioning Inspections.");
        Assert.True(table.CachedPlans > 0, "The plan cache has no plan mentioning Inspections.");
        Assert.True(procedureText.CachedSqlTexts > 0, "The plan cache has no SQL text for usp_Inspections_Add.");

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
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"round {round}, {racer.Name}: SQL error {ex.Number}"));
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
