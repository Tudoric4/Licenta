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
/// Attacks on migration 003 and the invariants that protect the fixed test set. Races call the
/// procedures directly, as the low-privilege login: the repository retries a deadlock once,
/// which would hide exactly what these tests look for.
/// </summary>
[Collection(SqlServerTests.Name)]
public sealed class DatasetHardeningIntegrationTests(SharedDatabaseFixture fixture, ITestOutputHelper output)
{
    private DatasetTestKit Kit { get; } = new(fixture.Database);

    private IDatasetRepository Repo => Kit.Repository;

    private SqlTestDatabase Db => fixture.Database;

    private static CancellationToken None => CancellationToken.None;

    // ----- Privileges -----

    [SqlFact]
    public async Task Application_login_cannot_read_or_write_the_dataset_tables_directly()
    {
        var statements = new List<string>();
        foreach (var table in DatasetTestKit.Tables)
        {
            statements.Add($"SELECT TOP (1) * FROM {table};");
            statements.Add($"DELETE FROM {table};");
        }

        statements.AddRange(
        [
            "INSERT INTO dbo.Projects (Name, StorageKey, TestPercent, CreatedByUserId, CreatedAt, UpdatedAt) VALUES (N'x', NEWID(), 20, 1, SYSUTCDATETIME(), SYSUTCDATETIME());",
            "UPDATE dbo.Projects SET IsArchived = 0;",
            "INSERT INTO dbo.DefectTypes (ProjectId, ClassIndex, Name, IsActive, CreatedAt) VALUES (1, 200, N'x', 1, SYSUTCDATETIME());",
            "UPDATE dbo.DefectTypes SET ClassIndex = 1;",
            "INSERT INTO dbo.Images (ProjectId, FileKey, Format, OriginalName, Label, Source, Split, Sha256, PerceptualHash, GroupKey, Width, Height, FileSize, CreatedByUserId, CreatedAt) VALUES (1, NEWID(), 'png', N'x', 'ok', 'file', 'train', 0x01, 0, NEWID(), 100, 100, 1, 1, SYSUTCDATETIME());",
            "UPDATE dbo.Images SET Split = 'train';",
            "INSERT INTO dbo.Annotations (ImageId, MaskKey, MaskSha256, DefectPixels, UpdatedByUserId, UpdatedAt) VALUES (1, NEWID(), 0x01, 1, 1, SYSUTCDATETIME());",
            "UPDATE dbo.Annotations SET DefectPixels = 1;",
            "SELECT TOP (1) * FROM dbo.ImageGroupSplits;",
            "SELECT internal.ufn_IsValidText(N'x', 10, 1);",
        ]);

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

    // ----- Split never changes -----

    /// <summary>
    /// No module of the database writes Images.Split except the INSERT of usp_Images_Add, which
    /// sets it once for a new row. Checked from SQL Server's own dependency information, so a
    /// procedure added later is covered without changing this test.
    /// </summary>
    [SqlFact]
    public async Task No_procedure_can_change_the_split_of_an_existing_image()
    {
        var writers = await Kit.RowsAsAdminAsync(
            """
            SELECT CONCAT(OBJECT_SCHEMA_NAME(m.object_id), N'.', OBJECT_NAME(m.object_id)) AS ModuleName
            FROM sys.sql_modules AS m
            CROSS APPLY sys.dm_sql_referenced_entities(CONCAT(QUOTENAME(OBJECT_SCHEMA_NAME(m.object_id)), N'.', QUOTENAME(OBJECT_NAME(m.object_id))), N'OBJECT') AS r
            WHERE r.referenced_schema_name = N'dbo' AND r.referenced_entity_name = N'Images'
              AND r.referenced_minor_name = N'Split' AND r.is_updated = 1;
            """);
        var names = writers.Select(r => (string)r[0]!).ToList();
        output.WriteLine("modules that write Images.Split: " + string.Join(", ", names));

        // Sanity: the dependency information does see the legitimate writers (usp_Feedback_Add of
        // migration 009 inserts feedback pictures, always in train).
        Assert.Equal(["app.usp_Feedback_Add", "app.usp_Images_Add"], names.Order(StringComparer.Ordinal));

        // And both only insert: neither contains an UPDATE of dbo.Images.
        foreach (var writer in names)
        {
            var definition = await Kit.ScalarAsAdminAsync<string>("SELECT OBJECT_DEFINITION(OBJECT_ID(@Name));", DatasetTestKit.NVarChar("@Name", writer));
            Assert.DoesNotMatch(@"(?is)UPDATE\s+dbo\.Images\b", definition);
        }

        // Behaviour: every procedure that touches an image leaves its Split as it was.
        var token = await Kit.AdminTokenAsync();
        var (projectId, imageId, _) = await Kit.CreateProjectWithDataAsync(token);
        var testImage = DatasetTestKit.NewImage(projectId, DatasetSplit.Test) with { Label = ImageLabel.Defect };
        var testId = (await Repo.AddImageAsync(token, testImage, None)).ImageId!.Value;
        Assert.Equal(DatasetDbStatus.Done, (await Repo.SetImageLabelAsync(token, testId, ImageLabel.Ok, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.SetImageLabelAsync(token, testId, ImageLabel.Defect, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.SaveAnnotationAsync(token, testId, Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), 4, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.DeleteAnnotationAsync(token, testId, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, await Repo.UpdateProjectAsync(token, projectId, DatasetTestKit.UniqueName("Split"), null, None));
        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectArchivedAsync(token, projectId, true, None));
        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectArchivedAsync(token, projectId, false, None));

        // Re-adding the same content or group with the other split changes nothing either.
        Assert.Equal(DatasetDbStatus.Duplicate, (await Repo.AddImageAsync(token, DatasetTestKit.NewImage(projectId, DatasetSplit.Train) with { Sha256 = testImage.Sha256 }, None)).Status);
        Assert.Equal(DatasetDbStatus.Conflict, (await Repo.AddImageAsync(token, DatasetTestKit.NewImage(projectId, DatasetSplit.Train) with { GroupKey = testImage.GroupKey }, None)).Status);

        var images = (await Repo.ListImagesAsync(token, projectId, 0, 10, None)).Images;
        Assert.Equal(DatasetSplit.Train, Assert.Single(images, i => i.ImageId == imageId).Split);
        Assert.Equal(DatasetSplit.Test, Assert.Single(images, i => i.ImageId == testId).Split);
    }

    [SqlFact]
    public async Task Feedback_images_are_refused_by_the_procedure_and_can_never_be_in_test()
    {
        var token = await Kit.AdminTokenAsync();
        var projectId = await Kit.CreateProjectAsync(token);

        foreach (var split in new[] { "train", "test" })
        {
            Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_Images_Add", (new AddImageArgs(token, projectId) with { Source = "feedback", Split = split }).ToParameters()));
        }

        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.AddImageAsync(token, DatasetTestKit.NewImage(projectId, DatasetSplit.Train) with { Source = ImageSource.Feedback }, None)).Status);
        Assert.Equal(0, await Kit.CountProjectImagesAsync(projectId));

        // Even a writer that bypasses the procedures (here the server administrator) cannot put
        // a feedback image into test: CK_Images_FeedbackIsTrain.
        var ex = await Assert.ThrowsAsync<SqlException>(() => Kit.InsertImageAsAdminAsync(projectId, "feedback", "test", Guid.NewGuid()));
        Assert.Equal(547, ex.Number);
        Assert.Contains("CK_Images_FeedbackIsTrain", ex.Message, StringComparison.Ordinal);
        await Kit.InsertImageAsAdminAsync(projectId, "feedback", "train", Guid.NewGuid());
    }

    [SqlFact]
    public async Task A_group_can_never_have_two_splits_even_for_a_writer_that_bypasses_the_procedures()
    {
        var token = await Kit.AdminTokenAsync();
        var projectId = await Kit.CreateProjectAsync(token);
        var group = Guid.NewGuid();
        await Kit.InsertImageAsAdminAsync(projectId, "file", "test", group);

        var ex = await Assert.ThrowsAsync<SqlException>(() => Kit.InsertImageAsAdminAsync(projectId, "file", "train", group));
        Assert.Equal(2601, ex.Number);
        Assert.Contains("UQ_ImageGroupSplits_Group", ex.Message, StringComparison.Ordinal);

        // Same split: fine; the same group key in another project: another group.
        await Kit.InsertImageAsAdminAsync(projectId, "camera", "test", group);
        await Kit.InsertImageAsAdminAsync(await Kit.CreateProjectAsync(token), "file", "train", group);
    }

    // ----- Races -----

    /// <summary>
    /// Two (or four) admins add near-duplicates of a new group at the same moment, half of them
    /// to train and half to test. Exactly one side may win, the others get 5, and nothing fails.
    /// </summary>
    [SqlTheory]
    [InlineData(2, 40)]
    [InlineData(4, 25)]
    public async Task Concurrent_adds_to_one_group_never_give_it_two_splits(int callers, int iterations)
    {
        var token = await Kit.AdminTokenAsync();
        var projectId = await Kit.CreateProjectAsync(token);
        var failures = new ConcurrentBag<string>();

        for (var i = 0; i < iterations; i++)
        {
            var group = Guid.NewGuid();
            var args = Enumerable.Range(0, callers)
                .Select(c => new AddImageArgs(token, projectId) with { GroupKey = group, Split = c % 2 == 0 ? "train" : "test" })
                .ToList();

            var results = await RaceAsync(args.Select(a => (Func<Task<byte>>)(() => Kit.StatusAsync("app.usp_Images_Add", a.ToParameters()))).ToList(), failures, i);

            var done = args.Where((_, c) => results[c] == 0).Select(a => a.Split).Distinct(StringComparer.Ordinal).ToList();
            if (done.Count != 1 || results.Any(r => r is not (0 or 5)))
            {
                failures.Add($"iteration {i}: statuses {string.Join(",", results)}");
            }
        }

        var mixed = await Kit.ScalarAsAdminAsync<int>(
            "SELECT COUNT(*) FROM (SELECT GroupKey FROM dbo.Images WHERE ProjectId = @ProjectId GROUP BY GroupKey HAVING COUNT(DISTINCT Split) > 1) AS g;",
            DatasetTestKit.Int("@ProjectId", projectId));
        Assert.Equal(0, mixed);
        Assert.Empty(failures);
        Assert.Equal(iterations, await Kit.ScalarAsAdminAsync<int>("SELECT COUNT(DISTINCT GroupKey) FROM dbo.Images WHERE ProjectId = @ProjectId;", DatasetTestKit.Int("@ProjectId", projectId)));
    }

    [SqlFact]
    public async Task Concurrent_adds_of_the_same_content_give_one_image_and_duplicates_without_errors()
    {
        const int callers = 8;
        const int iterations = 15;
        var token = await Kit.AdminTokenAsync();
        var projectId = await Kit.CreateProjectAsync(token);
        var failures = new ConcurrentBag<string>();

        for (var i = 0; i < iterations; i++)
        {
            var sha = RandomNumberGenerator.GetBytes(32);
            var args = Enumerable.Range(0, callers).Select(_ => new AddImageArgs(token, projectId) with { Sha256 = sha }).ToList();
            var results = await RaceAsync(args.Select(a => (Func<Task<byte>>)(() => Kit.StatusAsync("app.usp_Images_Add", a.ToParameters()))).ToList(), failures, i);

            if (results.Count(r => r == 0) != 1 || results.Count(r => r == 3) != callers - 1)
            {
                failures.Add($"iteration {i}: statuses {string.Join(",", results)}");
            }
        }

        Assert.Empty(failures);
        Assert.Equal(iterations, await Kit.CountProjectImagesAsync(projectId));
    }

    [SqlFact]
    public async Task Concurrent_adds_with_one_file_key_in_two_projects_give_one_image()
    {
        const int iterations = 20;
        var token = await Kit.AdminTokenAsync();
        var first = await Kit.CreateProjectAsync(token);
        var second = await Kit.CreateProjectAsync(token);
        var failures = new ConcurrentBag<string>();

        for (var i = 0; i < iterations; i++)
        {
            var key = Guid.NewGuid();
            var args = new[] { new AddImageArgs(token, first) with { FileKey = key }, new AddImageArgs(token, second) with { FileKey = key } };
            var results = await RaceAsync(args.Select(a => (Func<Task<byte>>)(() => Kit.StatusAsync("app.usp_Images_Add", a.ToParameters()))).ToList(), failures, i);
            if (results.Count(r => r == 0) != 1 || results.Count(r => r == 2) != 1)
            {
                failures.Add($"iteration {i}: statuses {string.Join(",", results)}");
            }
        }

        Assert.Empty(failures);
        Assert.Equal(iterations, await Kit.CountProjectImagesAsync(first) + await Kit.CountProjectImagesAsync(second));
    }

    [SqlFact]
    public async Task Concurrent_defect_type_adds_get_consecutive_indexes_and_stop_at_32()
    {
        const int callers = 40;
        var token = await Kit.AdminTokenAsync();
        var failures = new ConcurrentBag<string>();

        for (var round = 0; round < 3; round++)
        {
            var projectId = await Kit.CreateProjectAsync(token);
            var calls = Enumerable.Range(0, callers)
                .Select(c => (Func<Task<IReadOnlyDictionary<string, object?>?>>)(() => Db.CallAsAppAsync(
                    "app.usp_DefectTypes_Add",
                    DatasetTestKit.Token(token),
                    DatasetTestKit.Int("@ProjectId", projectId),
                    DatasetTestKit.NVarChar("@Name", string.Create(CultureInfo.InvariantCulture, $"Type {c}")))))
                .ToList();
            var rows = await RaceAsync(calls, failures, round);

            var indexes = rows.Where(r => r is not null && (byte)r["Status"]! == 0).Select(r => (byte)r!["ClassIndex"]!).Order().ToList();
            var refused = rows.Count(r => r is not null && (byte)r["Status"]! == 5);
            if (!indexes.SequenceEqual(Enumerable.Range(1, 32).Select(n => (byte)n)) || refused != callers - 32)
            {
                failures.Add($"round {round}: indexes {string.Join(",", indexes)}, refused {refused}");
            }

            var stored = (await Repo.ListDefectTypesAsync(token, projectId, None)).Types;
            if (stored.Count != 32 || stored.Select(t => (int)t.ClassIndex).Distinct().Count() != 32)
            {
                failures.Add($"round {round}: {stored.Count} types stored");
            }
        }

        Assert.Empty(failures);
    }

    [SqlFact]
    public async Task Concurrent_creates_with_one_name_in_any_case_give_exactly_one_project()
    {
        const int callers = 10;
        const int iterations = 10;
        var token = await Kit.AdminTokenAsync();
        var failures = new ConcurrentBag<string>();

        for (var i = 0; i < iterations; i++)
        {
            var name = DatasetTestKit.UniqueName("Race");
            var calls = Enumerable.Range(0, callers)
                .Select(c => (Func<Task<byte>>)(() => Kit.StatusAsync(
                    "app.usp_Projects_Create",
                    DatasetTestKit.Token(token),
                    DatasetTestKit.NVarChar("@Name", c % 2 == 0 ? name.ToUpperInvariant() : name.ToLowerInvariant()),
                    DatasetTestKit.NVarChar("@Description", null),
                    DatasetTestKit.TinyInt("@TestPercent", 20))))
                .ToList();
            var results = await RaceAsync(calls, failures, i);
            if (results.Count(r => r == 0) != 1 || results.Count(r => r == 3) != callers - 1)
            {
                failures.Add($"iteration {i}: statuses {string.Join(",", results)}");
            }

            var stored = await Kit.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Projects WHERE Name = @Name;", DatasetTestKit.NVarChar("@Name", name));
            if (stored != 1)
            {
                failures.Add($"iteration {i}: {stored} projects stored");
            }
        }

        Assert.Empty(failures);
    }

    // ----- Secrets never reach plans -----

    [SqlFact]
    public async Task Session_tokens_used_by_the_dataset_procedures_never_reach_query_store_or_cached_plans()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10);
        await database.EnableQueryStoreAsync();
        using (var setup = database.CreateApp())
        {
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateFirstAdminAsync("Dsq.Admin", "dataset qs admin pass 1"));
            Assert.Equal(LoginStatus.Success, (await setup.Auth.LoginAsync("Dsq.Admin", "dataset qs admin pass 1")).Status);
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateUserAsync("Dsq.Operator", "dataset qs operator pass", Role.Operator));
        }

        var kit = new DatasetTestKit(database);
        var repo = kit.Repository;
        var admin = await kit.TokenAsync("Dsq.Admin", "dataset qs admin pass 1");
        var op = await kit.TokenAsync("Dsq.Operator", "dataset qs operator pass");

        // Every procedure, with the success path and the refused paths.
        var created = await repo.CreateProjectAsync(admin, "Qs project", "d", 20, None);
        var projectId = created.ProjectId!.Value;
        Assert.Equal(DatasetDbStatus.Done, await repo.UpdateProjectAsync(admin, projectId, "Qs project 2", null, None));
        Assert.Equal(DatasetDbStatus.Done, await repo.SetProjectRoiAsync(admin, projectId, new RegionOfInterest(0, 0, 5000, 5000), None));
        var type = await repo.AddDefectTypeAsync(admin, projectId, "Scratch", None);
        Assert.Equal(DatasetDbStatus.Done, await repo.UpdateDefectTypeAsync(admin, type.DefectTypeId!.Value, "Scratch 2", true, None));
        Assert.Equal(DatasetDbStatus.Done, (await repo.ListDefectTypesAsync(admin, projectId, None)).Status);
        var image = (await repo.AddImageAsync(admin, DatasetTestKit.NewImage(projectId) with { Label = ImageLabel.Defect }, None)).ImageId!.Value;
        Assert.Equal(DatasetDbStatus.Done, (await repo.SaveAnnotationAsync(admin, image, Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), 5, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await repo.ListImagesAsync(admin, projectId, 0, 10, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await repo.DeleteAnnotationAsync(admin, image, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await repo.SetImageLabelAsync(admin, image, ImageLabel.Ok, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await repo.DeleteImageAsync(admin, image, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, await repo.SetProjectArchivedAsync(admin, projectId, true, None));
        Assert.Equal(DatasetDbStatus.Done, (await repo.ListProjectsAsync(admin, true, None)).Status);
        Assert.Equal(DatasetDbStatus.Archived, (await repo.AddDefectTypeAsync(admin, projectId, "Late", None)).Status);
        async Task CallEveryProcedureAsync()
        {
            foreach (var procedure in DatasetTestKit.Procedures)
            {
                await database.CallAsAppAllAsync(procedure, DatasetTestKit.WellFormedParameters(procedure, op, projectId, image, type.DefectTypeId!.Value));
            }
        }

        await CallEveryProcedureAsync();
        await database.FlushQueryStoreAsync();

        // Sanity: each source is populated and searchable, so a zero below is meaningful.
        var table = await database.SearchPlansPopulatedAsync("Annotations", s => s.QueryStorePlans > 0 && s.QueryStoreTexts > 0 && s.CachedPlans > 0, CallEveryProcedureAsync);
        var procedureText = await database.SearchPlansPopulatedAsync("usp_Images_Add", s => s.CachedSqlTexts > 0, CallEveryProcedureAsync);
        output.WriteLine($"sanity: {table} / {procedureText}");
        Assert.True(table.QueryStorePlans > 0, "Query Store has no plan mentioning Annotations.");
        Assert.True(table.QueryStoreTexts > 0, "Query Store has no query text mentioning Annotations.");
        Assert.True(table.CachedPlans > 0, "The plan cache has no plan mentioning Annotations.");
        Assert.True(procedureText.CachedSqlTexts > 0, "The plan cache has no SQL text for usp_Images_Add.");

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

    /// <summary>
    /// Starts every call at the same moment and returns the results in order. A SQL error (a
    /// unique-key violation, a deadlock) is recorded as a failure and gives the default result.
    /// </summary>
    private static async Task<T[]> RaceAsync<T>(IReadOnlyList<Func<Task<T>>> calls, ConcurrentBag<string> failures, int iteration)
    {
        using var start = new SemaphoreSlim(0);
        var tasks = calls.Select((call, index) => Task.Run(async () =>
        {
            await start.WaitAsync();
            try
            {
                return await call();
            }
            catch (SqlException ex)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"iteration {iteration}, call {index}: SQL error {ex.Number}"));
                return default!;
            }
        })).ToList();
        start.Release(calls.Count);
        return await Task.WhenAll(tasks);
    }
}

/// <summary>Inspection helpers for the hardening tests, as the server administrator.</summary>
internal static class DatasetTestKitAdminExtensions
{
    public static Task<int> CountProjectImagesAsync(this DatasetTestKit kit, int projectId) =>
        kit.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Images WHERE ProjectId = @ProjectId;", DatasetTestKit.Int("@ProjectId", projectId));

    /// <summary>Inserts an image row directly, bypassing every procedure (only the constraints apply).</summary>
    public static Task InsertImageAsAdminAsync(this DatasetTestKit kit, int projectId, string source, string split, Guid groupKey) =>
        kit.ExecuteAsAdminAsync(
            """
            INSERT INTO dbo.Images (ProjectId, FileKey, Format, OriginalName, Label, Source, Split, Sha256, PerceptualHash,
                                    GroupKey, Width, Height, FileSize, CreatedByUserId, CreatedAt)
            VALUES (@ProjectId, NEWID(), 'png', N'direct.png', 'ok', @Source, @Split, CAST(CRYPT_GEN_RANDOM(32) AS binary(32)), 0,
                    @GroupKey, 100, 100, 10, (SELECT MIN(UserId) FROM dbo.Users), SYSUTCDATETIME());
            """,
            DatasetTestKit.Int("@ProjectId", projectId),
            DatasetTestKit.VarChar("@Source", source),
            DatasetTestKit.VarChar("@Split", split),
            DatasetTestKit.UniqueIdentifier("@GroupKey", groupKey));
}
