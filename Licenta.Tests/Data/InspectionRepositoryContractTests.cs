using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.Data;

/// <summary>
/// The checks <see cref="SqlAuthRepository"/> makes on what the inspection procedures return
/// (docs/inspectie.md): a row that breaks a rule of the table is a contract violation, never
/// data. Also the status tables, the time bounds of the list and <see cref="FakeInspectionRepository"/>.
/// </summary>
public sealed class InspectionRepositoryContractTests
{
    private static readonly DateTime At = new(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc);

    private static InspectionRow OkRow(long id = 10) => new(
        id, 3, Guid.NewGuid(), false, InspectionDbSource.Folder, "part.png", Guid.NewGuid(), 2, false, 0.2, 0.5, null,
        1.5, 0.1, 0.1, 0, 120, 7, At, "Line A", Guid.NewGuid(), "operator.one", null, null);

    private static InspectionRow DefectRow(long id = 11) => OkRow(id) with
    {
        Source = InspectionDbSource.Camera, OriginalName = null, IsDefect = true, DefectProbability = 0.9, HasMask = true,
        DefectPixels = 500, DefectTypeId = 4, DefectTypeName = "Scratch", DefectClassIndex = 1,
    };

    // ----- One inspection -----

    [Fact]
    public void Valid_rows_pass()
    {
        Assert.NotNull(SqlAuthRepository.CheckInspection(OkRow()));
        Assert.NotNull(SqlAuthRepository.CheckInspection(DefectRow()));
        Assert.NotNull(SqlAuthRepository.CheckInspection(OkRow() with { DefectProbability = 0.5, Threshold = 0.5, IsDefect = true }));
        Assert.NotNull(SqlAuthRepository.CheckInspection(DefectRow() with { HasMask = false, DefectPixels = 0, DefectTypeId = null, DefectTypeName = null, DefectClassIndex = null }));
        Assert.NotNull(SqlAuthRepository.CheckInspection(OkRow() with { HasMask = true, DefectPixels = InspectionDbRules.MaxDefectPixels }));
        Assert.NotNull(SqlAuthRepository.CheckInspection(OkRow() with { OriginalName = new string('a', InspectionDbRules.OriginalNameMaxLength), InferenceMs = InspectionDbRules.MaxInferenceMs }));
    }

    private static readonly Dictionary<string, InspectionRow> BrokenRowCases = new(StringComparer.Ordinal)
    {
        { "id 0", OkRow(0) },
        { "project 0", OkRow() with { ProjectId = 0 } },
        { "empty image key", OkRow() with { ImageKey = Guid.Empty } },
        { "empty model key", OkRow() with { ModelKey = Guid.Empty } },
        { "version 0", OkRow() with { ModelVersion = 0 } },
        { "user 0", OkRow() with { UserId = 0 } },
        { "empty storage key", OkRow() with { StorageKey = Guid.Empty } },
        { "probability above 1", DefectRow() with { DefectProbability = 1.0001 } },
        { "negative threshold", OkRow() with { Threshold = -0.1 } },
        { "NaN probability", OkRow() with { DefectProbability = double.NaN } },
        { "negative PatchCore", OkRow() with { PatchcoreScore = -1 } },
        { "infinite PatchCore", OkRow() with { PatchcoreScore = double.PositiveInfinity } },
        { "SegFormer above 1", OkRow() with { SegformerScore = 1.1 } },
        { "UNet++ below 0", OkRow() with { UnetppScore = -0.1 } },
        { "pixels above the map", DefectRow() with { DefectPixels = InspectionDbRules.MaxDefectPixels + 1 } },
        { "negative pixels", OkRow() with { DefectPixels = -1 } },
        { "negative time", OkRow() with { InferenceMs = -1 } },
        { "time above 10 minutes", OkRow() with { InferenceMs = InspectionDbRules.MaxInferenceMs + 1 } },
        { "OK at the threshold", OkRow() with { DefectProbability = 0.5, Threshold = 0.5 } },
        { "DEFECT below the threshold", OkRow() with { IsDefect = true } },
        { "mask without pixels", OkRow() with { HasMask = true } },
        { "pixels without mask", DefectRow() with { HasMask = false } },
        { "defect with pixels and no type", DefectRow() with { DefectTypeId = null, DefectTypeName = null, DefectClassIndex = null } },
        { "type on an OK row", OkRow() with { DefectTypeId = 4, DefectTypeName = "Scratch", DefectClassIndex = 1 } },
        { "type id without a name", DefectRow() with { DefectTypeName = null } },
        { "type id without a class index", DefectRow() with { DefectClassIndex = null } },
        { "class index 0", DefectRow() with { DefectClassIndex = 0 } },
        { "type id 0", DefectRow() with { DefectTypeId = 0 } },
        { "empty type name", DefectRow() with { DefectTypeName = "" } },
        { "type name too long", DefectRow() with { DefectTypeName = new string('t', DatasetRules.DefectTypeNameMaxLength + 1) } },
        { "unknown source", OkRow() with { Source = (InspectionDbSource)3 } },
        { "folder image without a name", OkRow() with { OriginalName = null } },
        { "empty name", OkRow() with { OriginalName = "" } },
        { "name too long", OkRow() with { OriginalName = new string('a', InspectionDbRules.OriginalNameMaxLength + 1) } },
        { "name with a folder", OkRow() with { OriginalName = "dir\\part.png" } },
        { "name with a slash", OkRow() with { OriginalName = "dir/part.png" } },
        { "name with a control character", OkRow() with { OriginalName = "part\u0007.png" } },
        { "camera frame with a name", DefectRow() with { OriginalName = "frame.png" } },
        { "empty project name", OkRow() with { ProjectName = "" } },
        { "project name too long", OkRow() with { ProjectName = new string('p', DatasetRules.ProjectNameMaxLength + 1) } },
        { "project name with a newline", OkRow() with { ProjectName = "Line\nA" } },
        { "empty username", OkRow() with { Username = "" } },
        { "username too long", OkRow() with { Username = new string('u', 51) } },
    };

    public static TheoryData<string> BrokenRows => [.. BrokenRowCases.Keys];

    [Theory]
    [MemberData(nameof(BrokenRows))]
    public void A_row_that_breaks_a_rule_is_a_contract_violation(string name)
    {
        var row = BrokenRowCases[name];
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckInspection(row));
    }

    // ----- A page of the history -----

    private static InspectionFilter Filter(int take = 10) => new(null, null, null, null, null, null, take);

    [Fact]
    public void A_page_in_the_contracts_order_and_filters_passes()
    {
        var rows = new[] { DefectRow(30), OkRow(20) with { CreatedAtUtc = At.AddMinutes(-1) }, OkRow(10) };
        SqlAuthRepository.CheckInspectionPage(rows, Filter());
        SqlAuthRepository.CheckInspectionPage(rows, Filter(3) with { ProjectId = 3, BeforeId = 31, FromUtc = At.AddMinutes(-1), ToUtc = At.AddTicks(TimeSpan.TicksPerMillisecond) });
        SqlAuthRepository.CheckInspectionPage([], Filter(1));
    }

    private static readonly Dictionary<string, (InspectionRow[] Rows, InspectionFilter Filter)> BrokenPageCases = new(StringComparer.Ordinal)
    {
        { "longer than Take", ([OkRow(3), OkRow(2), OkRow(1)], Filter(2)) },
        { "oldest first", ([OkRow(1), OkRow(2)], Filter()) },
        { "one row twice", ([OkRow(2), OkRow(2)], Filter()) },
        { "a row at BeforeId", ([OkRow(5)], Filter() with { BeforeId = 5 }) },
        { "another project", ([OkRow()], Filter() with { ProjectId = 4 }) },
        { "another verdict", ([OkRow()], Filter() with { IsDefect = true }) },
        { "another source", ([OkRow()], Filter() with { Source = InspectionDbSource.Camera }) },
        { "before From", ([OkRow()], Filter() with { FromUtc = At.AddMilliseconds(1) }) },
        { "at To", ([OkRow()], Filter() with { ToUtc = At }) },
        { "a broken row", ([OkRow(2), OkRow(1) with { UserId = -1 }], Filter()) },
    };

    public static TheoryData<string> BrokenPages => [.. BrokenPageCases.Keys];

    [Theory]
    [MemberData(nameof(BrokenPages))]
    public void A_page_outside_its_order_size_or_filters_is_a_contract_violation(string name)
    {
        var (rows, filter) = BrokenPageCases[name];
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckInspectionPage(rows, filter));
    }

    // ----- Projects, defect types, removed inspections -----

    private static InspectionProjectRow Project(int id, bool archived = false) =>
        new(id, Guid.NewGuid(), "Project " + id, archived, null, 2, At);

    [Fact]
    public void The_projects_list_is_checked()
    {
        SqlAuthRepository.CheckInspectionProjects([Project(1), Project(2) with { ChampionVersion = null, ChampionCreatedAtUtc = null }], includeArchived: false);
        SqlAuthRepository.CheckInspectionProjects([Project(1, archived: true)], includeArchived: true);

        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckInspectionProjects([Project(1, archived: true)], includeArchived: false));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckInspectionProjects([Project(1), Project(1)], includeArchived: true));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckInspectionProjects([Project(0)], includeArchived: true));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckInspectionProjects([Project(1) with { StorageKey = Guid.Empty }], includeArchived: true));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckInspectionProjects([Project(1) with { Name = "" }], includeArchived: true));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckInspectionProjects([Project(1) with { ChampionCreatedAtUtc = null }], includeArchived: true));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckInspectionProjects([Project(1) with { ChampionVersion = null }], includeArchived: true));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckInspectionProjects([Project(1) with { ChampionVersion = 0 }], includeArchived: true));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckInspectionProjects([Project(1) with { Roi = new RegionOfInterest(0, 0, 10, 10) }], includeArchived: true));

        // The automatic recording interval: 0..3600 seconds.
        SqlAuthRepository.CheckInspectionProjects([Project(1) with { AutoRecordSeconds = 0 }, Project(2) with { AutoRecordSeconds = InspectionDbRules.MaxAutoRecordSeconds }], includeArchived: true);
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckInspectionProjects([Project(1) with { AutoRecordSeconds = -1 }], includeArchived: true));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckInspectionProjects([Project(1) with { AutoRecordSeconds = InspectionDbRules.MaxAutoRecordSeconds + 1 }], includeArchived: true));
    }

    [Fact]
    public void The_defect_types_are_checked()
    {
        SqlAuthRepository.CheckDefectTypes([new(4, 1, "Scratch", true), new(9, 2, "Dent", false), new(5, 7, "Hole", true)]);
        SqlAuthRepository.CheckDefectTypes([]);

        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckDefectTypes([new(4, 2, "Scratch", true), new(9, 1, "Dent", true)]));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckDefectTypes([new(4, 1, "Scratch", true), new(9, 1, "Dent", true)]));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckDefectTypes([new(4, 1, "Scratch", true), new(4, 2, "Dent", true)]));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckDefectTypes([new(4, 0, "Scratch", true)]));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckDefectTypes([new(0, 1, "Scratch", true)]));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckDefectTypes([new(4, 1, "", true)]));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckDefectTypes(
            [.. Enumerable.Range(1, DatasetRules.MaxDefectTypesPerProject + 1).Select(i => new InspectionDefectTypeRow(i, (byte)i, "T" + i, true))]));
    }

    [Fact]
    public void The_removed_inspections_are_checked()
    {
        var recorded = Guid.NewGuid();
        SqlAuthRepository.CheckRemoved([new(Guid.NewGuid(), true), new(Guid.NewGuid(), false)], recorded);
        SqlAuthRepository.CheckRemoved([], recorded);

        var twice = Guid.NewGuid();
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckRemoved([new(twice, true), new(twice, false)], recorded));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckRemoved([new(Guid.Empty, false)], recorded));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.CheckRemoved([new(recorded, false)], recorded));
    }

    // ----- Statuses, values sent -----

    [Fact]
    public void Each_procedure_maps_only_its_own_status_numbers()
    {
        Assert.Equal(InspectionDbStatus.ProjectUnavailable, SqlAuthRepository.MapInspectionStatus(2, SqlAuthRepository.ChampionGetStatuses));
        Assert.Equal(InspectionDbStatus.NoChampion, SqlAuthRepository.MapInspectionStatus(3, SqlAuthRepository.ChampionGetStatuses));
        Assert.Equal(InspectionDbStatus.InvalidInput, SqlAuthRepository.MapInspectionStatus(2, SqlAuthRepository.AddStatuses));
        Assert.Equal(InspectionDbStatus.ProjectUnavailable, SqlAuthRepository.MapInspectionStatus(3, SqlAuthRepository.AddStatuses));
        Assert.Equal(InspectionDbStatus.NotChampion, SqlAuthRepository.MapInspectionStatus(4, SqlAuthRepository.AddStatuses));
        Assert.Equal(InspectionDbStatus.AlreadyRecorded, SqlAuthRepository.MapInspectionStatus(5, SqlAuthRepository.AddStatuses));
        Assert.Equal(InspectionDbStatus.InvalidInput, SqlAuthRepository.MapInspectionStatus(2, SqlAuthRepository.ListStatuses));
        Assert.Equal(InspectionDbStatus.Unauthorized, SqlAuthRepository.MapInspectionStatus(1, SqlAuthRepository.AutoRecordSetStatuses));
        Assert.Equal(InspectionDbStatus.InvalidInput, SqlAuthRepository.MapInspectionStatus(2, SqlAuthRepository.AutoRecordSetStatuses));
        Assert.Equal(InspectionDbStatus.ProjectUnavailable, SqlAuthRepository.MapInspectionStatus(3, SqlAuthRepository.AutoRecordSetStatuses));

        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.MapInspectionStatus(3, SqlAuthRepository.ProjectsListStatuses));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.MapInspectionStatus(4, SqlAuthRepository.ChampionGetStatuses));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.MapInspectionStatus(6, SqlAuthRepository.AddStatuses));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.MapInspectionStatus(3, SqlAuthRepository.ListStatuses));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.MapInspectionStatus(4, SqlAuthRepository.AutoRecordSetStatuses));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.MapInspectionStatus(255, SqlAuthRepository.AddStatuses));
    }

    [Fact]
    public void Filter_times_are_cut_to_the_millisecond_and_a_local_time_is_refused()
    {
        Assert.Null(SqlAuthRepository.ToDatabaseTime(null, "filter"));
        var cut = SqlAuthRepository.ToDatabaseTime(At.AddTicks(9_999), "filter");
        Assert.Equal((At, DateTimeKind.Utc), (cut!.Value, cut.Value.Kind));
        Assert.Equal(DateTimeKind.Utc, SqlAuthRepository.ToDatabaseTime(DateTime.SpecifyKind(At, DateTimeKind.Unspecified), "filter")!.Value.Kind);
        Assert.Throws<ArgumentException>(() => SqlAuthRepository.ToDatabaseTime(DateTime.Now, "filter"));
    }

    [Fact]
    public async Task A_value_that_is_not_a_finite_number_is_refused_without_calling_the_database()
    {
        var ok = new NewInspection(1, Guid.NewGuid(), false, InspectionDbSource.Folder, "a.png", Guid.NewGuid(), false, 0.1, 0.5, null, 1, 0.1, 0.1, 0, 1);
        Assert.True(SqlAuthRepository.HasFiniteValues(ok));
        Assert.False(SqlAuthRepository.HasFiniteValues(ok with { DefectProbability = double.NaN }));
        Assert.False(SqlAuthRepository.HasFiniteValues(ok with { Threshold = double.NegativeInfinity }));
        Assert.False(SqlAuthRepository.HasFiniteValues(ok with { PatchcoreScore = double.PositiveInfinity }));
        Assert.False(SqlAuthRepository.HasFiniteValues(ok with { SegformerScore = double.NaN }));
        Assert.False(SqlAuthRepository.HasFiniteValues(ok with { UnetppScore = double.NaN }));

        // The connection string points nowhere: an answer proves the database was not called.
        var repository = new SqlAuthRepository(new SqlConnectionFactory(Microsoft.Extensions.Options.Options.Create(
            new DatabaseOptions { ConnectionString = "Server=127.0.0.1,1;Database=None;Integrated Security=True;Encrypt=True;Connect Timeout=1" })));
        var added = await repository.AddInspectionAsync(new byte[32], ok with { PatchcoreScore = double.NaN }, CancellationToken.None);
        Assert.Equal((InspectionDbStatus.InvalidInput, (long?)null), (added.Status, added.InspectionId));
        Assert.Empty(added.Removed);
    }

    // ----- The fake answers like the database -----

    [Fact]
    public async Task The_fake_answers_like_migration_007()
    {
        var none = CancellationToken.None;
        var fake = new FakeInspectionRepository { KeptPerProject = 2 };
        var token = new byte[32];
        token[0] = 1;
        fake.AddSession(token, 7, "op");
        var key = Guid.NewGuid();
        fake.AddProject(1, "Line A", FakeInspectionRepository.Champion(key), new InspectionDefectTypeRow(4, 1, "Scratch", true));
        fake.AddProject(2, "Line B").IsArchived = true;
        var ok = new NewInspection(1, Guid.NewGuid(), false, InspectionDbSource.Folder, "a.png", key, false, 0.1, 0.5, null, 1, 0.1, 0.1, 0, 1);

        Assert.Equal(InspectionDbStatus.Unauthorized, (await fake.AddInspectionAsync(new byte[32], ok, none)).Status);
        Assert.Equal(InspectionDbStatus.InvalidInput, (await fake.AddInspectionAsync(token, ok with { IsDefect = true }, none)).Status);
        Assert.Equal(InspectionDbStatus.ProjectUnavailable, (await fake.AddInspectionAsync(token, ok with { ProjectId = 2 }, none)).Status);
        Assert.Equal(InspectionDbStatus.NotChampion, (await fake.AddInspectionAsync(token, ok with { ModelKey = Guid.NewGuid() }, none)).Status);
        Assert.Equal(InspectionDbStatus.Done, (await fake.AddInspectionAsync(token, ok, none)).Status);
        Assert.Equal(InspectionDbStatus.AlreadyRecorded, (await fake.AddInspectionAsync(token, ok, none)).Status);
        Assert.Equal(InspectionDbStatus.Done, (await fake.AddInspectionAsync(token, ok with { ImageKey = Guid.NewGuid() }, none)).Status);
        var third = await fake.AddInspectionAsync(token, ok with { ImageKey = Guid.NewGuid() }, none);
        Assert.Equal([new RemovedInspection(ok.ImageKey, false)], third.Removed);

        var page = await fake.ListInspectionsAsync(token, new InspectionFilter(1, null, null, null, null, null, 10), none);
        Assert.Equal(2, page.Rows.Count);
        SqlAuthRepository.CheckInspectionPage(page.Rows, new InspectionFilter(1, null, null, null, null, null, 10));
        Assert.Equal(InspectionDbStatus.InvalidInput, (await fake.ListInspectionsAsync(token, new InspectionFilter(1, null, null, null, null, null, 0), none)).Status);
        Assert.Equal(InspectionDbStatus.ProjectUnavailable, (await fake.GetChampionAsync(token, 2, none)).Status);
        Assert.Equal(InspectionDbStatus.Done, (await fake.GetChampionAsync(token, 1, none)).Status);
        Assert.Single((await fake.ListInspectionProjectsAsync(token, false, none)).Projects);

        fake.Exception = new DataAccessException("down", new TimeoutException());
        fake.ThrowOnCall = nameof(IInspectionRepository.GetChampionAsync);
        await Assert.ThrowsAsync<DataAccessException>(() => fake.GetChampionAsync(token, 1, none));
        Assert.Equal(14, fake.Calls.Count);
    }
}
