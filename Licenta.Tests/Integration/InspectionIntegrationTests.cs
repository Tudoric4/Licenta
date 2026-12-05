using System.Data;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Licenta.Tests.Integration;

/// <summary>
/// Migration 007 (docs/inspectie.md): the projects an inspection can run on, the Champion of a
/// project, recording an inspection (every status, the rules of the table, the retention) and
/// the history (filters, keyset paging), through <see cref="IInspectionRepository"/> and directly
/// as the low-privilege login.
/// </summary>
[Collection(SqlServerTests.Name)]
public sealed class InspectionIntegrationTests(SharedDatabaseFixture fixture)
{
    private InspectionTestKit Kit { get; } = new(fixture.Database);

    private IInspectionRepository Repo => Kit.Repository;

    private SqlTestDatabase Db => fixture.Database;

    private static CancellationToken None => CancellationToken.None;

    // ----- Add: what is recorded -----

    [SqlFact]
    public async Task An_operator_records_an_ok_inspection_with_the_champions_version_and_the_session_user()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.ProjectWithChampionAsync(admin);
        var (operatorName, operatorId, op) = await Kit.CreateUserAsync(Role.Operator);

        var sent = InspectionTestKit.Ok(project.ProjectId, project.ChampionKey);
        var added = await Repo.AddInspectionAsync(op, sent, None);

        Assert.Equal(InspectionDbStatus.Done, added.Status);
        Assert.True(added.InspectionId > 0);
        Assert.Equal(DateTimeKind.Utc, added.CreatedAtUtc!.Value.Kind);
        Assert.InRange(added.CreatedAtUtc.Value, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(1));
        Assert.Empty(added.Removed);

        var row = Assert.Single((await Repo.ListInspectionsAsync(op, InspectionTestKit.Page(project.ProjectId), None)).Rows);
        Assert.Equal(added.InspectionId, row.InspectionId);
        Assert.Equal((project.ProjectId, sent.ImageKey, false, InspectionDbSource.Folder, "part 001.png"), (row.ProjectId, row.ImageKey, row.HasMask, row.Source, row.OriginalName));
        Assert.Equal((project.ChampionKey, project.ChampionVersion), (row.ModelKey, row.ModelVersion));
        Assert.Equal((false, 0.12, 0.5, (int?)null), (row.IsDefect, row.DefectProbability, row.Threshold, row.DefectTypeId));
        Assert.Equal((1.5, 0.05, 0.02, 0, 140), (row.PatchcoreScore, row.SegformerScore, row.UnetppScore, row.DefectPixels, row.InferenceMs));
        Assert.Equal((operatorId, operatorName), (row.UserId, row.Username));
        Assert.Equal(added.CreatedAtUtc, row.CreatedAtUtc);
        Assert.Null(row.DefectTypeName);
        Assert.Null(row.DefectClassIndex);

        var info = await Kit.Dataset.ProjectAsync(admin, project.ProjectId);
        Assert.Equal((info.Name, info.StorageKey), (row.ProjectName, row.StorageKey));
        SessionContext.Zero(op);
    }

    [SqlFact]
    public async Task An_admin_records_a_defect_with_the_type_of_its_class_index()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.ProjectWithChampionAsync(admin);

        var sent = InspectionTestKit.Defect(project.ProjectId, project.ChampionKey);
        var added = await Repo.AddInspectionAsync(admin, sent, None);
        Assert.Equal(InspectionDbStatus.Done, added.Status);

        var row = Assert.Single((await Repo.ListInspectionsAsync(admin, InspectionTestKit.Page(project.ProjectId), None)).Rows);
        Assert.Equal((true, true, InspectionDbSource.Camera, (string?)null), (row.IsDefect, row.HasMask, row.Source, row.OriginalName));
        Assert.Equal((project.DefectTypeId, "Scratch", (byte)1), (row.DefectTypeId!.Value, row.DefectTypeName, row.DefectClassIndex!.Value));
        Assert.Equal((0.93, 7.25, 0.88, 0.81, 1234, 260), (row.DefectProbability, row.PatchcoreScore, row.SegformerScore, row.UnetppScore, row.DefectPixels, row.InferenceMs));
        Assert.Equal(SharedDatabaseFixture.AdminName, row.Username);
    }

    [SqlFact]
    public async Task The_limits_of_the_rules_are_accepted()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.ProjectWithChampionAsync(token);
        var ok = InspectionTestKit.Ok(project.ProjectId, project.ChampionKey);
        var defect = InspectionTestKit.Defect(project.ProjectId, project.ChampionKey);

        var accepted = new (string Name, NewInspection Value)[]
        {
            ("probability equal to the threshold is a defect", defect with { DefectProbability = 0.5, Threshold = 0.5 }),
            ("probability 0, threshold 0: a defect", defect with { DefectProbability = 0, Threshold = 0 }),
            ("probability 1, threshold 1: a defect", defect with { DefectProbability = 1, Threshold = 1 }),
            ("probability just below the threshold is OK", ok with { DefectProbability = 0.4999999, Threshold = 0.5 }),
            ("a defect without marked pixels has no type and no mask", defect with { HasMask = false, DefectPixels = 0, DefectClassIndex = null }),
            ("every pixel marked", defect with { DefectPixels = InspectionDbRules.MaxDefectPixels }),
            ("an OK verdict may still have marked pixels", ok with { HasMask = true, DefectPixels = 3 }),
            ("the longest file name", ok with { OriginalName = new string('n', 256) + ".png" }),
            ("a name that starts with a space", ok with { OriginalName = " part.png" }),
            ("a name with non-Latin letters", ok with { OriginalName = "piesă_ţ_日本.png" }),
            ("ten minutes of computation", ok with { InferenceMs = InspectionDbRules.MaxInferenceMs }),
            ("no computation time", ok with { InferenceMs = 0 }),
            ("a large PatchCore score", ok with { PatchcoreScore = 1e9 }),
            ("scores 0 and 1", ok with { PatchcoreScore = 0, SegformerScore = 1, UnetppScore = 0 }),
        };

        foreach (var (name, value) in accepted)
        {
            var added = await Repo.AddInspectionAsync(token, value with { ImageKey = Guid.NewGuid() }, None);
            Assert.True(added.Status == InspectionDbStatus.Done, name);
        }

        var rows = (await Repo.ListInspectionsAsync(token, InspectionTestKit.Page(project.ProjectId), None)).Rows;
        Assert.Equal(accepted.Length, rows.Count);
        Assert.Contains(rows, r => r.OriginalName == "piesă_ţ_日本.png");
        Assert.Contains(rows, r => r.OriginalName!.Length == InspectionDbRules.OriginalNameMaxLength);
    }

    // ----- Add: refusals -----

    [SqlFact]
    public async Task Every_value_that_breaks_a_rule_is_refused_with_2_and_writes_nothing()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.ProjectWithChampionAsync(token);
        var ok = InspectionTestKit.Ok(project.ProjectId, project.ChampionKey);
        var defect = InspectionTestKit.Defect(project.ProjectId, project.ChampionKey);

        var cases = new (string Name, NewInspection Value)[]
        {
            ("empty image key", ok with { ImageKey = Guid.Empty }),
            ("empty model key", ok with { ModelKey = Guid.Empty }),
            ("source 0", ok with { Source = 0 }),
            ("source 3", ok with { Source = (InspectionDbSource)3 }),
            ("folder image without a name", ok with { OriginalName = null }),
            ("empty name", ok with { OriginalName = "" }),
            ("name of 261 characters", ok with { OriginalName = new string('n', 257) + ".png" }),
            ("name with a backslash", ok with { OriginalName = "dir\\part.png" }),
            ("name with a slash", ok with { OriginalName = "dir/part.png" }),
            ("name with a tab", ok with { OriginalName = "part\t.png" }),
            ("name with a C1 control character", ok with { OriginalName = "part\u0085.png" }),
            ("camera frame with a name", defect with { OriginalName = "frame.png" }),
            ("probability below 0", ok with { DefectProbability = -0.01 }),
            ("probability above 1", defect with { DefectProbability = 1.01 }),
            ("threshold below 0", defect with { Threshold = -0.1 }),
            ("threshold above 1", ok with { Threshold = 1.1 }),
            ("OK verdict over the threshold", defect with { IsDefect = false, HasMask = false, DefectPixels = 0, DefectClassIndex = null }),
            ("OK verdict at the threshold", ok with { DefectProbability = 0.5, Threshold = 0.5 }),
            ("DEFECT verdict under the threshold", ok with { IsDefect = true }),
            ("negative PatchCore score", ok with { PatchcoreScore = -0.001 }),
            ("SegFormer score above 1", ok with { SegformerScore = 1.5 }),
            ("UNet++ score below 0", ok with { UnetppScore = -0.1 }),
            ("negative pixels", ok with { DefectPixels = -1, HasMask = false }),
            ("more pixels than the map", defect with { DefectPixels = InspectionDbRules.MaxDefectPixels + 1 }),
            ("a mask without pixels", ok with { HasMask = true }),
            ("pixels without a mask", defect with { HasMask = false }),
            ("negative computation time", ok with { InferenceMs = -1 }),
            ("computation over ten minutes", ok with { InferenceMs = InspectionDbRules.MaxInferenceMs + 1 }),
            ("a type for an OK verdict", ok with { DefectClassIndex = 1 }),
            ("a type for a defect without pixels", defect with { HasMask = false, DefectPixels = 0 }),
            ("class index 0", defect with { DefectClassIndex = 0 }),
            ("a defect with pixels and no type", defect with { DefectClassIndex = null }),
            ("a class index the project does not have", defect with { DefectClassIndex = 2 }),
            ("class index 255", defect with { DefectClassIndex = 255 }),
            ("a probability that is not a number", ok with { DefectProbability = double.NaN }),
            ("an infinite threshold", ok with { Threshold = double.PositiveInfinity }),
            ("an infinite PatchCore score", ok with { PatchcoreScore = double.PositiveInfinity }),
            ("a SegFormer score that is not a number", ok with { SegformerScore = double.NaN }),
            ("a negative infinite UNet++ score", ok with { UnetppScore = double.NegativeInfinity }),
        };

        var before = await Kit.SnapshotAsync();
        var failures = new List<string>();
        foreach (var (name, value) in cases)
        {
            var added = await Repo.AddInspectionAsync(token, value, None);
            if (added.Status != InspectionDbStatus.InvalidInput || added.InspectionId is not null || added.CreatedAtUtc is not null || added.Removed.Count != 0)
            {
                failures.Add($"{name}: {added.Status}");
            }
        }

        Assert.Empty(failures);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Sanity: the two base values are accepted.
        Assert.Equal(InspectionDbStatus.Done, (await Repo.AddInspectionAsync(token, ok, None)).Status);
        Assert.Equal(InspectionDbStatus.Done, (await Repo.AddInspectionAsync(token, defect, None)).Status);
    }

    [SqlFact]
    public async Task A_null_in_any_required_parameter_is_refused_with_2_and_writes_nothing()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.ProjectWithChampionAsync(token);
        string[] required =
        [
            "@ProjectId", "@ImageKey", "@HasMask", "@Source", "@OriginalName", "@ModelKey", "@IsDefect", "@DefectProbability",
            "@Threshold", "@PatchcoreScore", "@SegformerScore", "@UnetppScore", "@DefectPixels", "@InferenceMs",
        ];

        var before = await Kit.SnapshotAsync();
        var failures = new List<string>();
        foreach (var parameter in required)
        {
            var row = await Db.CallAsAppAsync(InspectionTestKit.Add, new InspectionAddArgs(token, project.ProjectId, project.ChampionKey) { NullParameter = parameter }.ToParameters());
            if ((byte)row!["Status"]! != 2 || row["InspectionId"] is not null || row["CreatedAt"] is not null)
            {
                failures.Add($"{parameter}: {row["Status"]}");
            }
        }

        // A defect with pixels and no class index.
        var noClass = await Kit.Dataset.StatusAsync(InspectionTestKit.Add, new InspectionAddArgs(token, project.ProjectId, project.ChampionKey)
        {
            IsDefect = true, DefectProbability = 0.9, HasMask = true, DefectPixels = 10, DefectClassIndex = null,
        }.ToParameters());
        Assert.Equal((byte)2, noClass);

        Assert.Empty(failures);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Sanity: the same arguments without a NULL are accepted.
        Assert.Equal((byte)0, await Kit.Dataset.StatusAsync(InspectionTestKit.Add, new InspectionAddArgs(token, project.ProjectId, project.ChampionKey).ToParameters()));
    }

    [SqlFact]
    public async Task A_name_longer_than_the_column_is_refused_and_never_cut()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.ProjectWithChampionAsync(token);

        // Sent with a large parameter: the procedure's nvarchar(261) receives 261 characters.
        var name = new string('n', 300);
        var status = await Kit.Dataset.StatusAsync(InspectionTestKit.Add, new InspectionAddArgs(token, project.ProjectId, project.ChampionKey) { OriginalName = name }.ToParameters());
        Assert.Equal((byte)2, status);

        // Through the repository: 261 characters arrive whole and are refused.
        var added = await Repo.AddInspectionAsync(token, InspectionTestKit.Ok(project.ProjectId, project.ChampionKey) with { OriginalName = new string('n', 261) }, None);
        Assert.Equal(InspectionDbStatus.InvalidInput, added.Status);
        Assert.Equal(0, await Kit.CountAsync(project.ProjectId));
    }

    [SqlFact]
    public async Task Invalid_values_are_refused_before_the_project_and_the_champion_are_looked_at()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.ProjectWithChampionAsync(token);

        // Invalid and on a project that does not exist, with a model that is not the Champion: 2.
        var invalid = InspectionTestKit.Ok(int.MaxValue, Guid.NewGuid()) with { InferenceMs = -1 };
        Assert.Equal(InspectionDbStatus.InvalidInput, (await Repo.AddInspectionAsync(token, invalid, None)).Status);

        // Valid: the project decides first (3), then the key (5), then the Champion (4), then the class (2).
        Assert.Equal(InspectionDbStatus.ProjectUnavailable, (await Repo.AddInspectionAsync(token, InspectionTestKit.Ok(int.MaxValue, Guid.NewGuid()), None)).Status);
        var recorded = InspectionTestKit.Ok(project.ProjectId, project.ChampionKey);
        Assert.Equal(InspectionDbStatus.Done, (await Repo.AddInspectionAsync(token, recorded, None)).Status);
        Assert.Equal(InspectionDbStatus.AlreadyRecorded, (await Repo.AddInspectionAsync(token, recorded with { ModelKey = Guid.NewGuid() }, None)).Status);
        Assert.Equal(InspectionDbStatus.NotChampion, (await Repo.AddInspectionAsync(token, InspectionTestKit.Defect(project.ProjectId, Guid.NewGuid()) with { DefectClassIndex = 9 }, None)).Status);
        Assert.Equal(InspectionDbStatus.InvalidInput, (await Repo.AddInspectionAsync(token, InspectionTestKit.Defect(project.ProjectId, project.ChampionKey) with { DefectClassIndex = 9 }, None)).Status);
        Assert.Equal(1, await Kit.CountAsync(project.ProjectId));
    }

    [SqlFact]
    public async Task Every_procedure_refuses_a_missing_expired_revoked_or_disabled_session_and_add_writes_nothing()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.ProjectWithChampionAsync(admin);

        var (_, idleId, idle) = await Kit.CreateUserAsync(Role.Operator);
        await Db.ExpireSessionsByIdleAsync(idleId);
        var (_, oldId, old) = await Kit.CreateUserAsync(Role.Admin);
        await Db.ExpireSessionsAbsoluteAsync(oldId);
        var (_, disabledId, disabled) = await Kit.CreateUserAsync(Role.Operator);
        await Db.DeactivateUserAsync(disabledId);
        var (_, _, revoked) = await Kit.CreateUserAsync(Role.Operator);
        await Kit.Sql.LogoutAsync([.. revoked], None);

        var callers = new (string Name, byte[]? Token)[]
        {
            ("no token", null),
            ("random token", System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
            ("idle session", idle),
            ("session past its absolute lifetime", old),
            ("disabled user", disabled),
            ("revoked session", revoked),
        };

        var before = await Kit.SnapshotAsync();
        var failures = new List<string>();
        foreach (var procedure in InspectionTestKit.Procedures)
        {
            foreach (var (name, token) in callers)
            {
                var sets = await Db.CallAsAppAllAsync(procedure, InspectionTestKit.WellFormedParameters(procedure, token, project.ProjectId, project.ChampionKey));
                if (sets.Count != 1 || sets[0].Count != 1 || (byte)sets[0][0]["Status"]! != 1
                    || sets[0][0].Where(c => c.Key != "Status").Any(c => c.Value is not null))
                {
                    failures.Add($"{procedure}, {name}");
                }
            }
        }

        Assert.Empty(failures);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Through the repository: a refusal is a status, never an exception.
        foreach (var token in new[] { idle, old, disabled, revoked })
        {
            Assert.Equal(InspectionDbStatus.Unauthorized, (await Repo.ListInspectionProjectsAsync(token, true, None)).Status);
            Assert.Equal(InspectionDbStatus.Unauthorized, (await Repo.GetChampionAsync(token, project.ProjectId, None)).Status);
            Assert.Equal(InspectionDbStatus.Unauthorized, (await Repo.AddInspectionAsync(token, InspectionTestKit.Ok(project.ProjectId, project.ChampionKey), None)).Status);
            Assert.Equal(InspectionDbStatus.Unauthorized, (await Repo.ListInspectionsAsync(token, InspectionTestKit.Page(project.ProjectId), None)).Status);
        }

        // An invalid session is refused before any value is checked.
        Assert.Equal(InspectionDbStatus.Unauthorized, (await Repo.AddInspectionAsync(idle, InspectionTestKit.Ok(project.ProjectId, project.ChampionKey) with { InferenceMs = -1 }, None)).Status);
        Assert.Equal(InspectionDbStatus.Unauthorized, (await Repo.ListInspectionsAsync(idle, InspectionTestKit.Page(project.ProjectId) with { Take = 0 }, None)).Status);
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Sanity: the same parameters with a valid session go through.
        foreach (var procedure in InspectionTestKit.Procedures)
        {
            Assert.Equal((byte)0, await Kit.Dataset.StatusAsync(procedure, InspectionTestKit.WellFormedParameters(procedure, admin, project.ProjectId, project.ChampionKey)));
        }
    }

    [SqlFact]
    public async Task An_archived_or_missing_project_is_refused_with_3_and_its_champion_is_unavailable()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.ProjectWithChampionAsync(token);
        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectArchivedAsync(token, project.ProjectId, true, None));

        var before = await Kit.SnapshotAsync();
        Assert.Equal(InspectionDbStatus.ProjectUnavailable, (await Repo.AddInspectionAsync(token, InspectionTestKit.Ok(project.ProjectId, project.ChampionKey), None)).Status);
        Assert.Equal(InspectionDbStatus.ProjectUnavailable, (await Repo.AddInspectionAsync(token, InspectionTestKit.Ok(int.MaxValue, project.ChampionKey), None)).Status);
        Assert.Equal(InspectionDbStatus.ProjectUnavailable, (await Repo.AddInspectionAsync(token, InspectionTestKit.Ok(-1, project.ChampionKey), None)).Status);
        Assert.Equal(before, await Kit.SnapshotAsync());

        var champion = await Repo.GetChampionAsync(token, project.ProjectId, None);
        Assert.Equal((InspectionDbStatus.ProjectUnavailable, (ChampionModelRecord?)null), (champion.Status, champion.Model));
        Assert.Empty(champion.DefectTypes);
        Assert.Equal(InspectionDbStatus.ProjectUnavailable, (await Repo.GetChampionAsync(token, int.MaxValue, None)).Status);
        Assert.Equal(InspectionDbStatus.ProjectUnavailable, (await Repo.GetChampionAsync(token, 0, None)).Status);
        Assert.Equal((byte)2, await Kit.Dataset.StatusAsync(InspectionTestKit.ChampionGet, DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", null)));

        // Restored, it can be inspected again.
        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectArchivedAsync(token, project.ProjectId, false, None));
        Assert.Equal(InspectionDbStatus.Done, (await Repo.AddInspectionAsync(token, InspectionTestKit.Ok(project.ProjectId, project.ChampionKey), None)).Status);
    }

    [SqlFact]
    public async Task A_project_without_a_champion_has_none_to_get_and_refuses_inspections_with_4()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var projectId = await Kit.Dataset.CreateProjectAsync(token);

        var champion = await Repo.GetChampionAsync(token, projectId, None);
        Assert.Equal(InspectionDbStatus.NoChampion, champion.Status);
        Assert.Null(champion.Model);
        Assert.Empty(champion.DefectTypes);

        Assert.Equal(InspectionDbStatus.NotChampion, (await Repo.AddInspectionAsync(token, InspectionTestKit.Ok(projectId, Guid.NewGuid()), None)).Status);
        Assert.Equal(0, await Kit.CountAsync(projectId));
    }

    [SqlFact]
    public async Task After_the_champion_changes_a_result_of_the_previous_model_is_refused_with_4()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.ProjectWithChampionAsync(token);
        var (_, challenger) = await Kit.Training.TrainAsync(token, project.ProjectId);
        var challengerKey = await Kit.Training.ModelKeyAsync(challenger.ModelId!.Value);

        // The challenger is not the Champion yet.
        Assert.Equal(InspectionDbStatus.NotChampion, (await Repo.AddInspectionAsync(token, InspectionTestKit.Ok(project.ProjectId, challengerKey), None)).Status);
        Assert.Equal(InspectionDbStatus.Done, (await Repo.AddInspectionAsync(token, InspectionTestKit.Ok(project.ProjectId, project.ChampionKey), None)).Status);

        Assert.Equal(DatasetDbStatus.Done, (await Kit.Training.Repository.SetChampionAsync(token, challenger.ModelId!.Value, None)).Status);

        var before = await Kit.SnapshotAsync();
        Assert.Equal(InspectionDbStatus.NotChampion, (await Repo.AddInspectionAsync(token, InspectionTestKit.Ok(project.ProjectId, project.ChampionKey), None)).Status);
        Assert.Equal(before, await Kit.SnapshotAsync());

        var champion = await Repo.GetChampionAsync(token, project.ProjectId, None);
        Assert.Equal((challengerKey, challenger.Version!.Value), (champion.Model!.ModelKey, champion.Model.Version));
        Assert.Equal(InspectionDbStatus.Done, (await Repo.AddInspectionAsync(token, InspectionTestKit.Defect(project.ProjectId, challengerKey), None)).Status);

        // Each row keeps the version that computed it.
        var rows = (await Repo.ListInspectionsAsync(token, InspectionTestKit.Page(project.ProjectId), None)).Rows;
        Assert.Equal([(challengerKey, challenger.Version!.Value), (project.ChampionKey, project.ChampionVersion)], rows.Select(r => (r.ModelKey, r.ModelVersion)));
    }

    [SqlFact]
    public async Task A_recorded_image_key_is_refused_with_5_in_any_project_and_stays_one_row()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var first = await Kit.ProjectWithChampionAsync(token);
        var second = await Kit.ProjectWithChampionAsync(token);
        var sent = InspectionTestKit.Ok(first.ProjectId, first.ChampionKey);
        Assert.Equal(InspectionDbStatus.Done, (await Repo.AddInspectionAsync(token, sent, None)).Status);

        var before = await Kit.SnapshotAsync();
        var again = await Repo.AddInspectionAsync(token, sent, None);
        Assert.Equal((InspectionDbStatus.AlreadyRecorded, (long?)null, (DateTime?)null), (again.Status, again.InspectionId, again.CreatedAtUtc));
        Assert.Equal(InspectionDbStatus.AlreadyRecorded, (await Repo.AddInspectionAsync(token, InspectionTestKit.Defect(second.ProjectId, second.ChampionKey) with { ImageKey = sent.ImageKey }, None)).Status);
        Assert.Equal(before, await Kit.SnapshotAsync());

        Assert.Equal(1, await Kit.Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Inspections WHERE ImageKey = @Key;", DatasetTestKit.UniqueIdentifier("@Key", sent.ImageKey)));
    }

    // ----- Retention -----

    [SqlFact]
    public async Task The_newest_10000_inspections_of_a_project_are_kept_and_the_deleted_keys_are_returned()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.ProjectWithChampionAsync(token);
        var other = await Kit.Dataset.CreateProjectAsync(token);
        var adminId = await Db.GetUserIdAsync(SharedDatabaseFixture.AdminName);
        await Kit.FillAsync(other, 5, project.ChampionKey, adminId);
        await Kit.FillAsync(project.ProjectId, InspectionDbRules.KeptPerProject - 1, project.ChampionKey, adminId);

        // The 10 000th: nothing to delete.
        var tenThousandth = await Repo.AddInspectionAsync(token, InspectionTestKit.Ok(project.ProjectId, project.ChampionKey), None);
        Assert.Equal(InspectionDbStatus.Done, tenThousandth.Status);
        Assert.Empty(tenThousandth.Removed);
        Assert.Equal(InspectionDbRules.KeptPerProject, await Kit.CountAsync(project.ProjectId));

        // One more: the oldest goes, and its key is returned.
        var oldest = await Kit.OldestAsync(project.ProjectId, 3);
        var next = await Repo.AddInspectionAsync(token, InspectionTestKit.Defect(project.ProjectId, project.ChampionKey), None);
        Assert.Equal(InspectionDbStatus.Done, next.Status);
        Assert.Equal([oldest[0]], next.Removed);
        Assert.Equal(InspectionDbRules.KeptPerProject, await Kit.CountAsync(project.ProjectId));

        // Rows written past the limit by someone else go with the next Add, all of them.
        await Kit.FillAsync(project.ProjectId, 2, project.ChampionKey, adminId);
        var oldestNow = await Kit.OldestAsync(project.ProjectId, 3);
        Assert.Equal(oldest[1..], oldestNow[..2]);
        var third = await Repo.AddInspectionAsync(token, InspectionTestKit.Ok(project.ProjectId, project.ChampionKey), None);
        Assert.Equal(InspectionDbStatus.Done, third.Status);
        Assert.True(oldestNow.ToHashSet().SetEquals(third.Removed), "The retention did not return the three oldest.");
        Assert.Contains(third.Removed, r => r.HasMask);
        Assert.Equal(InspectionDbRules.KeptPerProject, await Kit.CountAsync(project.ProjectId));

        // The newest are the ones kept; the other project is untouched.
        var newest = (await Repo.ListInspectionsAsync(token, InspectionTestKit.Page(project.ProjectId) with { Take = 1 }, None)).Rows;
        Assert.Equal(third.InspectionId, Assert.Single(newest).InspectionId);
        Assert.Equal(5, await Kit.CountAsync(other));
    }

    // ----- List -----

    [SqlFact]
    public async Task The_history_is_filtered_and_paged_newest_first()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.ProjectWithChampionAsync(token);
        var (_, _, op) = await Kit.CreateUserAsync(Role.Operator);
        var id = project.ProjectId;
        var key = project.ChampionKey;

        // r1 OK folder, r2 defect camera, r3 OK camera, r4 defect folder without pixels, r5 OK folder.
        var sent = new[]
        {
            InspectionTestKit.Ok(id, key),
            InspectionTestKit.Defect(id, key),
            InspectionTestKit.Ok(id, key) with { Source = InspectionDbSource.Camera, OriginalName = null },
            InspectionTestKit.Defect(id, key) with { Source = InspectionDbSource.Folder, OriginalName = "d.png", HasMask = false, DefectPixels = 0, DefectClassIndex = null },
            InspectionTestKit.Ok(id, key),
        };
        var ids = new List<long>();
        foreach (var value in sent)
        {
            var added = await Repo.AddInspectionAsync(op, value, None);
            Assert.Equal(InspectionDbStatus.Done, added.Status);
            ids.Add(added.InspectionId!.Value);
        }

        // Known times, an hour apart: r(i) at base + i hours.
        var @base = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < ids.Count; i++)
        {
            await Kit.Dataset.ExecuteAsAdminAsync(
                "UPDATE dbo.Inspections SET CreatedAt = @At WHERE InspectionId = @Id;",
                new SqlParameter("@At", SqlDbType.DateTime2) { Scale = 3, Value = @base.AddHours(i + 1) },
                DatasetTestKit.BigInt("@Id", ids[i]));
        }

        async Task<long[]> ListAsync(InspectionFilter filter)
        {
            var listed = await Repo.ListInspectionsAsync(op, filter, None);
            Assert.Equal(InspectionDbStatus.Done, listed.Status);
            return [.. listed.Rows.Select(r => r.InspectionId)];
        }

        long R(int n) => ids[n - 1];
        var page = InspectionTestKit.Page(id);

        Assert.Equal([R(5), R(4), R(3), R(2), R(1)], await ListAsync(page));
        Assert.Equal([R(4), R(2)], await ListAsync(page with { IsDefect = true }));
        Assert.Equal([R(5), R(3), R(1)], await ListAsync(page with { IsDefect = false }));
        Assert.Equal([R(3), R(2)], await ListAsync(page with { Source = InspectionDbSource.Camera }));
        Assert.Equal([R(5), R(1)], await ListAsync(page with { Source = InspectionDbSource.Folder, IsDefect = false }));

        // [From, To): r2 at +2h is in, r4 at +4h is not.
        Assert.Equal([R(3), R(2)], await ListAsync(page with { FromUtc = @base.AddHours(2), ToUtc = @base.AddHours(4) }));
        Assert.Equal([R(5), R(4)], await ListAsync(page with { FromUtc = @base.AddHours(4) }));
        Assert.Equal([R(1)], await ListAsync(page with { ToUtc = @base.AddHours(2) }));
        Assert.Empty(await ListAsync(page with { FromUtc = @base.AddHours(3), ToUtc = @base.AddHours(3) }));

        // A bound finer than a millisecond is cut to the millisecond, as the column holds it.
        Assert.Equal([R(3), R(2)], await ListAsync(page with { FromUtc = @base.AddHours(2).AddTicks(9_999), ToUtc = @base.AddHours(4).AddTicks(9_999) }));

        // Unspecified kind is taken as UTC; a local time is a programming error.
        Assert.Equal([R(5), R(4)], await ListAsync(page with { FromUtc = DateTime.SpecifyKind(@base.AddHours(4), DateTimeKind.Unspecified) }));
        await Assert.ThrowsAsync<ArgumentException>(() => Repo.ListInspectionsAsync(op, page with { FromUtc = DateTime.Now }, None));

        // Keyset paging.
        Assert.Equal([R(5), R(4)], await ListAsync(page with { Take = 2 }));
        Assert.Equal([R(3), R(2)], await ListAsync(page with { Take = 2, BeforeId = R(4) }));
        Assert.Equal([R(1)], await ListAsync(page with { Take = 2, BeforeId = R(2) }));
        Assert.Empty(await ListAsync(page with { Take = 2, BeforeId = R(1) }));
        Assert.Equal([R(4), R(2)], await ListAsync(page with { IsDefect = true, BeforeId = R(5) }));

        // Without a project: every project, newest first (the tests of this collection run one at a time).
        Assert.Equal([R(5), R(4), R(3)], await ListAsync(new InspectionFilter(null, null, null, null, null, null, 3)));
        Assert.Empty(await ListAsync(page with { ProjectId = int.MaxValue }));

        // An archived project's history is still listed.
        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectArchivedAsync(token, id, true, None));
        Assert.Equal(5, (await ListAsync(page)).Length);
        SessionContext.Zero(op);
    }

    [SqlFact]
    public async Task The_bounds_of_the_list_parameters_are_checked()
    {
        var token = await Kit.Dataset.AdminTokenAsync();
        var project = await Kit.ProjectWithChampionAsync(token);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(InspectionDbStatus.Done, (await Repo.AddInspectionAsync(token, InspectionTestKit.Ok(project.ProjectId, project.ChampionKey), None)).Status);
        }

        var page = InspectionTestKit.Page(project.ProjectId);
        var refused = new (string Name, InspectionFilter Filter)[]
        {
            ("take 0", page with { Take = 0 }),
            ("take -1", page with { Take = -1 }),
            ("take 501", page with { Take = InspectionDbRules.MaxTake + 1 }),
            ("take int.MaxValue", page with { Take = int.MaxValue }),
            ("project 0", page with { ProjectId = 0 }),
            ("project -5", page with { ProjectId = -5 }),
            ("source 0", page with { Source = 0 }),
            ("source 3", page with { Source = (InspectionDbSource)3 }),
            ("from after to", page with { FromUtc = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), ToUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) }),
            ("before id 0", page with { BeforeId = 0 }),
            ("before id -1", page with { BeforeId = -1 }),
        };

        var failures = new List<string>();
        foreach (var (name, filter) in refused)
        {
            var listed = await Repo.ListInspectionsAsync(token, filter, None);
            if (listed.Status != InspectionDbStatus.InvalidInput || listed.Rows.Count != 0)
            {
                failures.Add($"{name}: {listed.Status}");
            }
        }

        Assert.Empty(failures);
        Assert.Equal((byte)2, await Kit.Dataset.StatusAsync(InspectionTestKit.List, InspectionTestKit.ListArgs(token, project.ProjectId, take: null)));

        // The limits themselves are accepted.
        Assert.Single((await Repo.ListInspectionsAsync(token, page with { Take = 1 }, None)).Rows);
        Assert.Equal(3, (await Repo.ListInspectionsAsync(token, page with { Take = InspectionDbRules.MaxTake }, None)).Rows.Count);
        Assert.Equal(3, (await Repo.ListInspectionsAsync(token, page with { BeforeId = long.MaxValue }, None)).Rows.Count);
    }

    // ----- Region of interest and models -----

    [SqlFact]
    public async Task The_region_of_interest_is_refused_once_the_project_has_a_model_even_without_images()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var roi = new RegionOfInterest(1000, 2000, 5000, 4000);

        // No model and no images: allowed.
        var plain = await Kit.Dataset.CreateProjectAsync(admin);
        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectRoiAsync(admin, plain, roi, None));

        // A model, and then no images any more (they were deleted): the model learned this geometry.
        var project = await Kit.ProjectWithChampionAsync(admin);
        await Kit.Dataset.ExecuteAsAdminAsync(
            "DELETE FROM dbo.Annotations WHERE ImageId IN (SELECT ImageId FROM dbo.Images WHERE ProjectId = @Id); DELETE FROM dbo.Images WHERE ProjectId = @Id;",
            DatasetTestKit.Int("@Id", project.ProjectId));
        Assert.Equal(0, await Kit.Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Images WHERE ProjectId = @Id;", DatasetTestKit.Int("@Id", project.ProjectId)));

        Assert.Equal(DatasetDbStatus.Conflict, await Kit.Dataset.Repository.SetProjectRoiAsync(admin, project.ProjectId, roi, None));
        Assert.Null((await Kit.Dataset.ProjectAsync(admin, project.ProjectId)).Roi);

        // The region the project already has is not a change.
        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectRoiAsync(admin, project.ProjectId, null, None));

        // Without the model it is allowed again.
        await Kit.Dataset.ExecuteAsAdminAsync("DELETE FROM dbo.Models WHERE ProjectId = @Id;", DatasetTestKit.Int("@Id", project.ProjectId));
        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectRoiAsync(admin, project.ProjectId, roi, None));
        Assert.Equal(roi, (await Kit.Dataset.ProjectAsync(admin, project.ProjectId)).Roi);
    }

    // ----- Projects and Champion -----

    [SqlFact]
    public async Task The_projects_list_shows_the_champion_of_each_project_and_archived_ones_only_when_asked()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.CreateUserAsync(Role.Operator);
        var withChampion = await Kit.ProjectWithChampionAsync(admin);
        var without = await Kit.Dataset.CreateProjectAsync(admin);
        var archived = await Kit.Dataset.CreateProjectAsync(admin);
        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectArchivedAsync(admin, archived, true, None));
        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectRoiAsync(admin, without, new RegionOfInterest(10, 20, 600, 700), None));

        var active = await Repo.ListInspectionProjectsAsync(op, false, None);
        Assert.Equal(InspectionDbStatus.Done, active.Status);
        Assert.DoesNotContain(active.Projects, p => p.ProjectId == archived);
        Assert.All(active.Projects, p => Assert.False(p.IsArchived));

        var champion = Assert.Single(active.Projects, p => p.ProjectId == withChampion.ProjectId);
        var model = await Kit.Dataset.RowsAsAdminAsync("SELECT Version, CreatedAt FROM dbo.Models WHERE ModelId = @Id;", DatasetTestKit.BigInt("@Id", withChampion.ModelId));
        Assert.Equal((int)model[0][0]!, champion.ChampionVersion);
        Assert.Equal(DateTime.SpecifyKind((DateTime)model[0][1]!, DateTimeKind.Utc), champion.ChampionCreatedAtUtc);
        Assert.Equal(DateTimeKind.Utc, champion.ChampionCreatedAtUtc!.Value.Kind);

        var plain = Assert.Single(active.Projects, p => p.ProjectId == without);
        Assert.Null(plain.ChampionVersion);
        Assert.Null(plain.ChampionCreatedAtUtc);
        Assert.Equal(new RegionOfInterest(10, 20, 600, 700), plain.Roi);
        var info = await Kit.Dataset.ProjectAsync(admin, without);
        Assert.Equal((info.Name, info.StorageKey), (plain.Name, plain.StorageKey));

        var all = await Repo.ListInspectionProjectsAsync(op, true, None);
        Assert.True(Assert.Single(all.Projects, p => p.ProjectId == archived).IsArchived);
        Assert.Equal(active.Projects.Count + (await Kit.Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Projects WHERE IsArchived = 1;")), all.Projects.Count);

        Assert.Equal((byte)2, await Kit.Dataset.StatusAsync(InspectionTestKit.ProjectsList, DatasetTestKit.Token(op), DatasetTestKit.Bit("@IncludeArchived", null)));
        SessionContext.Zero(op);
    }

    [SqlFact]
    public async Task The_champion_comes_with_its_files_and_every_defect_type_of_the_project()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.CreateUserAsync(Role.Operator);
        var project = await Kit.ProjectWithChampionAsync(admin);

        // A type added after the training and one deactivated: both are listed, by ClassIndex.
        var added = await Kit.Dataset.Repository.AddDefectTypeAsync(admin, project.ProjectId, "Dent", None);
        Assert.Equal(DatasetDbStatus.Done, added.Status);
        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.UpdateDefectTypeAsync(admin, project.DefectTypeId, "Scratch", false, None));

        var champion = await Repo.GetChampionAsync(op, project.ProjectId, None);
        Assert.Equal(InspectionDbStatus.Done, champion.Status);
        var stored = (await Kit.Dataset.RowsAsAdminAsync(
            """
            SELECT ModelKey, Version, PatchcoreSha256, PatchcoreSize, SegformerSha256, SegformerSize,
                   UnetppSha256, UnetppSize, MetaSha256, MetaSize, EngineVersion, CreatedAt
            FROM dbo.Models WHERE ModelId = @Id;
            """,
            DatasetTestKit.BigInt("@Id", project.ModelId)))[0];
        var model = champion.Model!;
        Assert.Equal(((Guid)stored[0]!, (int)stored[1]!), (model.ModelKey, model.Version));
        Assert.Equal((Convert.ToHexString((byte[])stored[2]!), (long)stored[3]!), (Convert.ToHexString(model.Patchcore.Sha256), model.Patchcore.Size));
        Assert.Equal((Convert.ToHexString((byte[])stored[4]!), (long)stored[5]!), (Convert.ToHexString(model.Segformer.Sha256), model.Segformer.Size));
        Assert.Equal((Convert.ToHexString((byte[])stored[6]!), (long)stored[7]!), (Convert.ToHexString(model.Unetpp.Sha256), model.Unetpp.Size));
        Assert.Equal((Convert.ToHexString((byte[])stored[8]!), (long)stored[9]!), (Convert.ToHexString(model.Meta.Sha256), model.Meta.Size));
        Assert.Equal(((string)stored[10]!, DateTime.SpecifyKind((DateTime)stored[11]!, DateTimeKind.Utc)), (model.EngineVersion, model.CreatedAtUtc));

        Assert.Equal(
            [new InspectionDefectTypeRow(project.DefectTypeId, 1, "Scratch", false), new InspectionDefectTypeRow(added.DefectTypeId!.Value, 2, "Dent", true)],
            champion.DefectTypes);

        // The new type's class index is accepted by Add (the database knows it), the deactivated one too.
        Assert.Equal(InspectionDbStatus.Done, (await Repo.AddInspectionAsync(op, InspectionTestKit.Defect(project.ProjectId, model.ModelKey) with { DefectClassIndex = 2 }, None)).Status);
        Assert.Equal(InspectionDbStatus.Done, (await Repo.AddInspectionAsync(op, InspectionTestKit.Defect(project.ProjectId, model.ModelKey) with { DefectClassIndex = 1 }, None)).Status);
        SessionContext.Zero(op);
    }

    // ----- The automatic recording interval (migration 008) -----

    [SqlFact]
    public async Task The_recording_interval_is_stored_with_the_project_by_any_user_and_listed_with_it()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.CreateUserAsync(Role.Operator);
        var project = await Kit.Dataset.CreateProjectAsync(admin);
        var other = await Kit.Dataset.CreateProjectAsync(admin);
        Task<int> StoredAsync(int id) => Kit.Dataset.ScalarAsAdminAsync<int>("SELECT AutoRecordSeconds FROM dbo.Projects WHERE ProjectId = @Id;", DatasetTestKit.Int("@Id", id));
        Task<DateTime> UpdatedAtAsync() => Kit.Dataset.ScalarAsAdminAsync<DateTime>("SELECT UpdatedAt FROM dbo.Projects WHERE ProjectId = @Id;", DatasetTestKit.Int("@Id", project));
        async Task<int> ListedAsync(byte[] token, int id) => Assert.Single((await Repo.ListInspectionProjectsAsync(token, true, None)).Projects, p => p.ProjectId == id).AutoRecordSeconds;

        // A new project records nothing by itself.
        Assert.Equal(0, await ListedAsync(op, project));
        var updatedAt = await UpdatedAtAsync();
        var inspections = await Kit.SnapshotAsync();

        // An operator stores it; the administrator and the operator read the same value.
        Assert.Equal(InspectionDbStatus.Done, await Repo.SetAutoRecordAsync(op, project, 45, None));
        Assert.Equal(45, await StoredAsync(project));
        Assert.Equal(45, await ListedAsync(admin, project));
        Assert.Equal(45, await ListedAsync(op, project));
        Assert.Equal(0, await ListedAsync(op, other));

        // The limits are part of the range; the same value again is done, not an error.
        Assert.Equal(InspectionDbStatus.Done, await Repo.SetAutoRecordAsync(admin, project, InspectionDbRules.MaxAutoRecordSeconds, None));
        Assert.Equal(InspectionDbStatus.Done, await Repo.SetAutoRecordAsync(admin, project, InspectionDbRules.MaxAutoRecordSeconds, None));
        Assert.Equal(InspectionDbRules.MaxAutoRecordSeconds, await StoredAsync(project));
        Assert.Equal(InspectionDbStatus.Done, await Repo.SetAutoRecordAsync(op, project, 0, None));
        Assert.Equal(0, await StoredAsync(project));
        Assert.Equal(InspectionDbStatus.Done, await Repo.SetAutoRecordAsync(op, project, 7, None));

        // Nothing else of the project changes, and no inspection is written.
        Assert.Equal(updatedAt, await UpdatedAtAsync());
        Assert.Equal(inspections, await Kit.SnapshotAsync());
        Assert.Equal(0, await StoredAsync(other));
        SessionContext.Zero(op);
    }

    [SqlFact]
    public async Task A_recording_interval_is_refused_out_of_range_and_for_a_missing_or_archived_project()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var (_, _, op) = await Kit.CreateUserAsync(Role.Operator);
        var project = await Kit.Dataset.CreateProjectAsync(admin);
        var archived = await Kit.Dataset.CreateProjectAsync(admin);
        Assert.Equal(InspectionDbStatus.Done, await Repo.SetAutoRecordAsync(op, project, 7, None));
        Assert.Equal(InspectionDbStatus.Done, await Repo.SetAutoRecordAsync(op, archived, 9, None));
        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectArchivedAsync(admin, archived, true, None));
        const string snapshot = "SELECT CONCAT(COUNT(*), ':', CHECKSUM_AGG(BINARY_CHECKSUM(ProjectId, AutoRecordSeconds, UpdatedAt))) FROM dbo.Projects WHERE ProjectId IN (@A, @B);";
        Task<string> SnapshotAsync() => Kit.Dataset.ScalarAsAdminAsync<string>(snapshot, DatasetTestKit.Int("@A", project), DatasetTestKit.Int("@B", archived));
        Task<byte> StatusAsync(byte[]? token, int? id, int? seconds) => Kit.Dataset.StatusAsync(
            InspectionTestKit.AutoRecordSet, DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", id), DatasetTestKit.Int("@Seconds", seconds));
        var before = await SnapshotAsync();

        // 2: outside 0..3600, or a missing value.
        foreach (var seconds in new[] { -1, InspectionDbRules.MaxAutoRecordSeconds + 1, int.MinValue, int.MaxValue })
        {
            Assert.Equal(InspectionDbStatus.InvalidInput, await Repo.SetAutoRecordAsync(op, project, seconds, None));
        }

        Assert.Equal((byte)2, await StatusAsync(op, project, null));
        Assert.Equal((byte)2, await StatusAsync(op, null, 5));

        // 3: no such project, or an archived one (whoever asks).
        foreach (var id in new[] { int.MaxValue, 0, -1 })
        {
            Assert.Equal(InspectionDbStatus.ProjectUnavailable, await Repo.SetAutoRecordAsync(op, id, 5, None));
        }

        Assert.Equal(InspectionDbStatus.ProjectUnavailable, await Repo.SetAutoRecordAsync(op, archived, 5, None));
        Assert.Equal(InspectionDbStatus.ProjectUnavailable, await Repo.SetAutoRecordAsync(admin, archived, 5, None));

        // The order: the session, then the range, then the project.
        var stranger = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        Assert.Equal((byte)1, await StatusAsync(stranger, project, -1));
        Assert.Equal((byte)1, await StatusAsync(null, project, 5));
        Assert.Equal((byte)2, await StatusAsync(op, int.MaxValue, -1));
        Assert.Equal(before, await SnapshotAsync());

        // The table refuses what the procedure would: the rule does not live in the procedure alone.
        var ex = await Assert.ThrowsAsync<SqlException>(() => Kit.Dataset.ExecuteAsAdminAsync(
            "UPDATE dbo.Projects SET AutoRecordSeconds = 3601 WHERE ProjectId = @Id;", DatasetTestKit.Int("@Id", project)));
        Assert.Contains("CK_Projects_AutoRecordSeconds", ex.Message, StringComparison.Ordinal);

        // Restored, the project keeps the interval it had and takes a new one.
        Assert.Equal(DatasetDbStatus.Done, await Kit.Dataset.Repository.SetProjectArchivedAsync(admin, archived, false, None));
        Assert.Equal(9, Assert.Single((await Repo.ListInspectionProjectsAsync(op, false, None)).Projects, p => p.ProjectId == archived).AutoRecordSeconds);
        Assert.Equal(InspectionDbStatus.Done, await Repo.SetAutoRecordAsync(op, archived, 5, None));
        SessionContext.Zero(op);
    }

    /// <summary>
    /// The application's own service on the real database, with the session of a real login: what
    /// one user stores, the next user (another window, another computer) reads with the project.
    /// The disk and the ML server, which these two calls do not use, are stand-ins.
    /// </summary>
    [SqlFact]
    public async Task The_interval_an_operator_stores_through_the_service_is_what_the_next_user_reads()
    {
        var admin = await Kit.Dataset.AdminTokenAsync();
        var projectId = await Kit.Dataset.CreateProjectAsync(admin);
        var (operatorName, _, op) = await Kit.CreateUserAsync(Role.Operator);
        SessionContext.Zero(op);
        Core.Inspection.InspectionService ServiceOf(TestApp app) => new(
            Kit.Repository,
            new Fakes.FakeProjectStore(),
            new Fakes.FakeMlClient(),
            new Fakes.FakeMlServerHost(),
            new Core.Inspection.InspectionActivity(),
            app.SessionInternal,
            TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Core.Inspection.InspectionService>.Instance);

        using (var first = Db.CreateApp())
        {
            Assert.Equal(LoginStatus.Success, (await first.Auth.LoginAsync(operatorName, InspectionTestKit.UserPassword)).Status);
            var inspection = ServiceOf(first);
            var listed = await inspection.ListProjectsAsync();
            Assert.Equal(Core.Inspection.InspectionStatus.Done, listed.Status);
            var project = Assert.Single(listed.Projects, p => p.ProjectId == projectId);
            Assert.Equal(0, project.AutoRecordSeconds);

            Assert.Equal(Core.Inspection.InspectionStatus.Done, await inspection.SetAutoRecordAsync(project, 25));
            Assert.Equal(Core.Inspection.InspectionStatus.InvalidInput, await inspection.SetAutoRecordAsync(project, 3601));
            Assert.Equal(Core.Inspection.InspectionStatus.ProjectUnavailable, await inspection.SetAutoRecordAsync(project with { ProjectId = int.MaxValue }, 25));

            // Signed out, nothing is stored.
            await first.Auth.LogoutAsync();
            Assert.Equal(Core.Inspection.InspectionStatus.NotAuthorized, await inspection.SetAutoRecordAsync(project, 40));
        }

        using var second = Db.CreateApp();
        Assert.Equal(LoginStatus.Success, (await second.Auth.LoginAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword)).Status);
        var again = Assert.Single((await ServiceOf(second).ListProjectsAsync()).Projects, p => p.ProjectId == projectId);
        Assert.Equal(25, again.AutoRecordSeconds);
    }

    // ----- Migration -----

    /// <summary>
    /// A database at schema 6 with projects, a Champion and a challenger is brought to 7 by
    /// applying migration 007 alone, as db/setup.ps1 does; the new procedures work on the old data.
    /// The projects list is read directly: the application reads the column migration 008 adds.
    /// </summary>
    [SqlFact]
    public async Task Migration_007_upgrades_a_populated_version_6_database()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10, upToMigration: 6);
        using (var setup = database.CreateApp())
        {
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateFirstAdminAsync("Upg7.Admin", "upgrade seven admin pass"));
        }

        var kit = new InspectionTestKit(database);
        var token = await kit.Dataset.TokenAsync("Upg7.Admin", "upgrade seven admin pass");
        var project = await kit.ProjectWithChampionAsync(token);
        var (_, challenger) = await kit.Training.TrainAsync(token, project.ProjectId);
        var archived = await kit.Dataset.CreateProjectAsync(token);
        Assert.Equal(DatasetDbStatus.Done, await kit.Dataset.Repository.SetProjectArchivedAsync(token, archived, true, None));
        var modelsBefore = await kit.Training.SnapshotAsync();

        Assert.Equal(6, await kit.Dataset.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));

        // Migration 008 is refused before 007, and changes nothing.
        var early = await Assert.ThrowsAsync<SqlException>(() => database.ApplyMigrationAsync(8));
        Assert.Contains("requires migration 007", early.Message, StringComparison.Ordinal);
        Assert.Equal(6, await kit.Dataset.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));
        Assert.Equal(0, await kit.Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Projects') AND name = 'AutoRecordSeconds';"));

        await database.ApplyMigrationAsync(7);
        Assert.Equal(7, await kit.Dataset.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));
        using (var app = database.CreateApp())
        {
            Assert.Equal(new Core.App.DatabaseState(Core.App.DatabaseStatus.SchemaMismatch, 7), await app.AppState.GetDatabaseStateAsync());
        }

        // The old data is intact and the new procedures work on it.
        Assert.Equal(modelsBefore, await kit.Training.SnapshotAsync());
        Assert.Equal(1, await kit.Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM sys.key_constraints WHERE name = 'UQ_DefectTypes_Id_Project';"));
        var projects = await database.CallAsAppAllAsync(InspectionTestKit.ProjectsList, DatasetTestKit.Token(token), DatasetTestKit.Bit("@IncludeArchived", true));
        Assert.Equal((byte)0, projects[0][0]["Status"]);
        Assert.Equal(2, projects[1].Count);
        Assert.Equal(project.ChampionVersion, Assert.Single(projects[1], p => (int)p["ProjectId"]! == project.ProjectId)["ChampionVersion"]);
        Assert.Equal(project.ChampionKey, (await kit.Repository.GetChampionAsync(token, project.ProjectId, None)).Model!.ModelKey);
        Assert.Equal(InspectionDbStatus.Done, (await kit.Repository.AddInspectionAsync(token, InspectionTestKit.Defect(project.ProjectId, project.ChampionKey), None)).Status);
        Assert.Equal(InspectionDbStatus.ProjectUnavailable, (await kit.Repository.AddInspectionAsync(token, InspectionTestKit.Ok(archived, project.ChampionKey), None)).Status);
        Assert.Single((await kit.Repository.ListInspectionsAsync(token, InspectionTestKit.Page(null), None)).Rows);

        // The training procedures still work: the challenger becomes the Champion.
        Assert.Equal(DatasetDbStatus.Done, (await kit.Training.Repository.SetChampionAsync(token, challenger.ModelId!.Value, None)).Status);
        Assert.Equal(InspectionDbStatus.NotChampion, (await kit.Repository.AddInspectionAsync(token, InspectionTestKit.Ok(project.ProjectId, project.ChampionKey), None)).Status);

        // Applying it again is refused, and changes nothing.
        var ex = await Assert.ThrowsAsync<SqlException>(() => database.ApplyMigrationAsync(7));
        Assert.Contains("already been applied", ex.Message, StringComparison.Ordinal);
        Assert.Equal(7, await kit.Dataset.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));
    }

    /// <summary>
    /// A database at schema 7 with projects, a Champion and recorded inspections is brought to 8
    /// by applying migration 008 alone, as db/setup.ps1 does: every project gets the interval 0,
    /// nothing else changes, and the interval can then be stored.
    /// </summary>
    [SqlFact]
    public async Task Migration_008_upgrades_a_populated_version_7_database()
    {
        await using var database = await SqlTestDatabase.CreateAsync(workFactor: 10, upToMigration: 7);
        using (var setup = database.CreateApp())
        {
            Assert.Equal(CreateUserStatus.Created, await setup.Auth.CreateFirstAdminAsync("Upg8.Admin", "upgrade eight admin pass"));
        }

        var kit = new InspectionTestKit(database);
        var token = await kit.Dataset.TokenAsync("Upg8.Admin", "upgrade eight admin pass");
        var project = await kit.ProjectWithChampionAsync(token);
        var archived = await kit.Dataset.CreateProjectAsync(token);
        Assert.Equal(DatasetDbStatus.Done, await kit.Dataset.Repository.SetProjectArchivedAsync(token, archived, true, None));
        Assert.Equal(InspectionDbStatus.Done, (await kit.Repository.AddInspectionAsync(token, InspectionTestKit.Defect(project.ProjectId, project.ChampionKey), None)).Status);
        Assert.Equal(InspectionDbStatus.Done, (await kit.Repository.AddInspectionAsync(token, InspectionTestKit.Ok(project.ProjectId, project.ChampionKey), None)).Status);

        // The snapshot shows every column of dbo.Projects, the new one too: without it, it must stay what it was.
        async Task<string> SnapshotWithoutIntervalAsync() => System.Text.RegularExpressions.Regex.Replace(
            await kit.Training.SnapshotAsync(), ",\"AutoRecordSeconds\":[0-9]+", string.Empty);
        var modelsBefore = await kit.Training.SnapshotAsync();
        Assert.Equal(modelsBefore, await SnapshotWithoutIntervalAsync());
        var inspectionsBefore = await kit.SnapshotAsync();

        // Applied alone, on top of the data.
        Assert.Equal(7, await kit.Dataset.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));
        await database.ApplyMigrationAsync(8);
        Assert.Equal(8, await kit.Dataset.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));
        using (var app = database.CreateApp())
        {
            // This build expects a newer schema (009 and later).
            Assert.Equal(new Core.App.DatabaseState(Core.App.DatabaseStatus.SchemaMismatch, 8), await app.AppState.GetDatabaseStateAsync());
        }

        // The old data is intact; every project, the archived one too, has the interval 0.
        Assert.NotEqual(modelsBefore, await kit.Training.SnapshotAsync());
        Assert.Equal(modelsBefore, await SnapshotWithoutIntervalAsync());
        Assert.Equal(inspectionsBefore, await kit.SnapshotAsync());
        Assert.Equal(0, await kit.Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Projects WHERE AutoRecordSeconds <> 0;"));
        var listed = await kit.Repository.ListInspectionProjectsAsync(token, true, None);
        Assert.Equal(2, listed.Projects.Count);
        Assert.All(listed.Projects, p => Assert.Equal(0, p.AutoRecordSeconds));
        Assert.Equal(project.ChampionVersion, Assert.Single(listed.Projects, p => p.ProjectId == project.ProjectId).ChampionVersion);

        // The new procedure works on the old project, and the inspection procedures still do.
        Assert.Equal(InspectionDbStatus.Done, await kit.Repository.SetAutoRecordAsync(token, project.ProjectId, 20, None));
        Assert.Equal(20, Assert.Single((await kit.Repository.ListInspectionProjectsAsync(token, false, None)).Projects).AutoRecordSeconds);
        Assert.Equal(InspectionDbStatus.ProjectUnavailable, await kit.Repository.SetAutoRecordAsync(token, archived, 20, None));
        Assert.Equal(InspectionDbStatus.Done, (await kit.Repository.AddInspectionAsync(token, InspectionTestKit.Ok(project.ProjectId, project.ChampionKey), None)).Status);
        Assert.Equal(3, (await kit.Repository.ListInspectionsAsync(token, InspectionTestKit.Page(null), None)).Rows.Count);
        Assert.Equal(modelsBefore, await SnapshotWithoutIntervalAsync());

        // Applying it again is refused, and changes nothing.
        var ex = await Assert.ThrowsAsync<SqlException>(() => database.ApplyMigrationAsync(8));
        Assert.Contains("already been applied", ex.Message, StringComparison.Ordinal);
        Assert.Equal(8, await kit.Dataset.ScalarAsAdminAsync<int>("SELECT MAX(Version) FROM dbo.SchemaVersion;"));
        Assert.Equal(20, await kit.Dataset.ScalarAsAdminAsync<int>("SELECT AutoRecordSeconds FROM dbo.Projects WHERE ProjectId = @Id;", DatasetTestKit.Int("@Id", project.ProjectId)));
    }
}

/// <summary>A project with a Champion, as <see cref="InspectionTestKit.ProjectWithChampionAsync"/> built it.</summary>
internal sealed record InspectedProject(int ProjectId, int DefectTypeId, long ModelId, Guid ChampionKey, int ChampionVersion);

/// <summary>
/// Direct-call arguments of <c>app.usp_Inspections_Add</c>, an OK result of a folder image by
/// default; <see cref="NullParameter"/> sends that one parameter as NULL.
/// </summary>
internal sealed record InspectionAddArgs(byte[]? SessionToken, int? ProjectId, Guid? ModelKey)
{
    public Guid? ImageKey { get; init; } = Guid.NewGuid();

    public bool? HasMask { get; init; } = false;

    public byte? Source { get; init; } = 1;

    public string? OriginalName { get; init; } = "part.png";

    public bool? IsDefect { get; init; } = false;

    public double? DefectProbability { get; init; } = 0.1;

    public double? Threshold { get; init; } = 0.5;

    public byte? DefectClassIndex { get; init; }

    public double? PatchcoreScore { get; init; } = 1;

    public double? SegformerScore { get; init; } = 0.1;

    public double? UnetppScore { get; init; } = 0.1;

    public int? DefectPixels { get; init; } = 0;

    public int? InferenceMs { get; init; } = 100;

    public string? NullParameter { get; init; }

    public SqlParameter[] ToParameters()
    {
        SqlParameter[] parameters =
        [
            DatasetTestKit.Token(SessionToken),
            DatasetTestKit.Int("@ProjectId", ProjectId),
            DatasetTestKit.UniqueIdentifier("@ImageKey", ImageKey),
            DatasetTestKit.Bit("@HasMask", HasMask),
            DatasetTestKit.TinyInt("@Source", Source),
            DatasetTestKit.NVarChar("@OriginalName", OriginalName),
            DatasetTestKit.UniqueIdentifier("@ModelKey", ModelKey),
            DatasetTestKit.Bit("@IsDefect", IsDefect),
            InspectionTestKit.Float("@DefectProbability", DefectProbability),
            InspectionTestKit.Float("@Threshold", Threshold),
            DatasetTestKit.TinyInt("@DefectClassIndex", DefectClassIndex),
            InspectionTestKit.Float("@PatchcoreScore", PatchcoreScore),
            InspectionTestKit.Float("@SegformerScore", SegformerScore),
            InspectionTestKit.Float("@UnetppScore", UnetppScore),
            DatasetTestKit.Int("@DefectPixels", DefectPixels),
            DatasetTestKit.Int("@InferenceMs", InferenceMs),
        ];

        foreach (var p in parameters.Where(p => p.ParameterName == NullParameter))
        {
            p.Value = DBNull.Value;
        }

        return parameters;
    }
}

/// <summary>Shared by the inspection tests: the repository under test, helpers and inspection as the server administrator.</summary>
internal sealed class InspectionTestKit
{
    public const string ProjectsList = "app.usp_Inspection_Projects_List";
    public const string ChampionGet = "app.usp_Inspection_Champion_Get";
    public const string Add = "app.usp_Inspections_Add";
    public const string List = "app.usp_Inspections_List";
    public const string AutoRecordSet = "app.usp_Inspection_AutoRecord_Set";

    /// <summary>The four procedures of migration 007 and the one of 008; any active user may call them.</summary>
    public static readonly string[] Procedures = [ProjectsList, ChampionGet, Add, List, AutoRecordSet];

    public const string UserPassword = "inspection user pass 1";

    public InspectionTestKit(SqlTestDatabase db)
    {
        Db = db;
        Training = new TrainingTestKit(db);
        Sql = new SqlAuthRepository(new SqlConnectionFactory(Options.Create(new DatabaseOptions { ConnectionString = db.AppConnectionString })));
    }

    public SqlTestDatabase Db { get; }

    public TrainingTestKit Training { get; }

    public DatasetTestKit Dataset => Training.Dataset;

    internal SqlAuthRepository Sql { get; }

    internal IInspectionRepository Repository => Sql;

    /// <summary>A trainable project with one defect type ("Scratch", ClassIndex 1) and a trained Champion.</summary>
    public async Task<InspectedProject> ProjectWithChampionAsync(byte[] token)
    {
        var project = await Training.OpenProjectAsync(token);
        var (_, model) = await Training.TrainAsync(token, project.ProjectId);
        Assert.Equal(ModelDbState.Champion, model.State);
        var modelId = model.ModelId!.Value;
        return new InspectedProject(project.ProjectId, project.DefectTypeId, modelId, await Training.ModelKeyAsync(modelId), model.Version!.Value);
    }

    /// <summary>A new active user of the role, its id and a valid session.</summary>
    public async Task<(string Name, int Id, byte[] Token)> CreateUserAsync(Role role)
    {
        var name = "insp." + Guid.NewGuid().ToString("N")[..12];
        using (var admin = Db.CreateApp())
        {
            Assert.Equal(LoginStatus.Success, (await admin.Auth.LoginAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword)).Status);
            Assert.Equal(CreateUserStatus.Created, await admin.Auth.CreateUserAsync(name, UserPassword, role));
        }

        return (name, await Db.GetUserIdAsync(name), await Dataset.TokenAsync(name, UserPassword));
    }

    /// <summary>An OK result of a folder image, valid for the project's Champion.</summary>
    internal static NewInspection Ok(int projectId, Guid modelKey) =>
        new(projectId, Guid.NewGuid(), false, InspectionDbSource.Folder, "part 001.png", modelKey, false, 0.12, 0.5, null, 1.5, 0.05, 0.02, 0, 140);

    /// <summary>A DEFECT result of a camera frame with marked pixels of ClassIndex 1.</summary>
    internal static NewInspection Defect(int projectId, Guid modelKey) =>
        new(projectId, Guid.NewGuid(), true, InspectionDbSource.Camera, null, modelKey, true, 0.93, 0.5, 1, 7.25, 0.88, 0.81, 1234, 260);

    /// <summary>The first page (500) of a project's history, or of all of it.</summary>
    internal static InspectionFilter Page(int? projectId) => new(projectId, null, null, null, null, null, InspectionDbRules.MaxTake);

    public static SqlParameter Float(string name, double? value) => new(name, SqlDbType.Float) { Value = (object?)value ?? DBNull.Value };

    public static SqlParameter[] ListArgs(byte[]? token, int? projectId, int? take = 10) =>
    [
        DatasetTestKit.Token(token),
        DatasetTestKit.Int("@ProjectId", projectId),
        DatasetTestKit.Bit("@IsDefect", null),
        DatasetTestKit.TinyInt("@Source", null),
        new SqlParameter("@FromUtc", SqlDbType.DateTime2) { Scale = 3, Value = DBNull.Value },
        new SqlParameter("@ToUtc", SqlDbType.DateTime2) { Scale = 3, Value = DBNull.Value },
        DatasetTestKit.BigInt("@BeforeId", null),
        DatasetTestKit.Int("@Take", take),
    ];

    /// <summary>
    /// Parameters of the right types and shapes for each procedure, with the given token: by
    /// default a project that does not exist (Add then answers 3 to a valid session).
    /// </summary>
    public static SqlParameter[] WellFormedParameters(string procedure, byte[]? token, int projectId = int.MaxValue, Guid? modelKey = null) => procedure switch
    {
        ProjectsList => [DatasetTestKit.Token(token), DatasetTestKit.Bit("@IncludeArchived", true)],
        ChampionGet => [DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", projectId)],
        Add => new InspectionAddArgs(token, projectId, modelKey ?? Guid.NewGuid()).ToParameters(),
        List => ListArgs(token, projectId),
        AutoRecordSet => [DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", projectId), DatasetTestKit.Int("@Seconds", 0)],
        _ => throw new ArgumentOutOfRangeException(nameof(procedure), procedure, "Unknown procedure."),
    };

    // ----- Inspection as the server administrator -----

    /// <summary>The count, the highest id and a checksum of every row of dbo.Inspections: equal snapshots mean nothing was written.</summary>
    public Task<string> SnapshotAsync() => Dataset.ScalarAsAdminAsync<string>(
        "SELECT CONCAT(COUNT_BIG(*), ':', MAX(InspectionId), ':', CHECKSUM_AGG(BINARY_CHECKSUM(*))) FROM dbo.Inspections;");

    public Task<int> CountAsync(int projectId) =>
        Dataset.ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Inspections WHERE ProjectId = @ProjectId;", DatasetTestKit.Int("@ProjectId", projectId));

    /// <summary>
    /// Writes <paramref name="count"/> inspections of camera frames, older than any written by a
    /// test, directly as the administrator; every other one has a mask (and an OK verdict).
    /// </summary>
    public Task FillAsync(int projectId, int count, Guid modelKey, int userId) => Dataset.ExecuteAsAdminAsync(
        """
        WITH n AS (SELECT TOP (@Count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b)
        INSERT INTO dbo.Inspections (ProjectId, ImageKey, HasMask, Source, OriginalName, ModelKey, ModelVersion, IsDefect, DefectProbability,
                                     Threshold, DefectTypeId, PatchcoreScore, SegformerScore, UnetppScore, DefectPixels, InferenceMs, UserId, CreatedAt)
        SELECT @ProjectId, NEWID(), CAST(i % 2 AS bit), 2, NULL, @ModelKey, 1, 0, 0.1, 0.5, NULL, 0.1, 0.1, 0.1, CAST(i % 2 AS int) * 10, 10, @UserId,
               DATEADD(day, -1, SYSUTCDATETIME())
        FROM n
        ORDER BY i;
        """,
        DatasetTestKit.Int("@Count", count),
        DatasetTestKit.Int("@ProjectId", projectId),
        DatasetTestKit.UniqueIdentifier("@ModelKey", modelKey),
        DatasetTestKit.Int("@UserId", userId));

    /// <summary>The oldest inspections of a project, oldest first.</summary>
    public async Task<RemovedInspection[]> OldestAsync(int projectId, int count)
    {
        var rows = await Dataset.RowsAsAdminAsync(
            "SELECT TOP (@Count) ImageKey, HasMask FROM dbo.Inspections WHERE ProjectId = @ProjectId ORDER BY InspectionId;",
            DatasetTestKit.Int("@Count", count),
            DatasetTestKit.Int("@ProjectId", projectId));
        return [.. rows.Select(static r => new RemovedInspection((Guid)r[0]!, (bool)r[1]!))];
    }
}
