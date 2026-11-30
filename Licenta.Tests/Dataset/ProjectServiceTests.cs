using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.Dataset;

public sealed class ProjectServiceTests : IDisposable
{
    private static readonly AuthenticatedUser Admin = new(1, "Admin.User", Role.Admin);

    private readonly FakeDatasetRepository _repository = new();
    private readonly SessionContext _session = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly ProjectService _service;

    public ProjectServiceTests()
    {
        _service = new ProjectService(_repository, _session, _logs.CreateLogger<ProjectService>());
    }

    public void Dispose() => _logs.Dispose();

    private byte[] SignIn(AuthenticatedUser? user = null)
    {
        var token = FakeAuthRepository.NewToken();
        _session.SignIn(user ?? Admin, token);
        return token;
    }

    private void AssertTokensZeroed()
    {
        Assert.NotEmpty(_repository.ReceivedTokens);
        Assert.All(_repository.ReceivedTokens, token => Assert.All(token, b => Assert.Equal(0, b)));
    }

    private static ProjectInfo Project(int id = 1) =>
        new(id, "P" + id, null, false, Guid.NewGuid(), 20, null, DateTime.UtcNow, new ProjectCounts(0, 0, 0, 0, 0));

    // ----- authorization is decided locally first -----

    [Fact]
    public async Task Every_operation_without_an_admin_session_is_not_authorized_and_skips_the_repository()
    {
        foreach (var user in new AuthenticatedUser?[] { null, new AuthenticatedUser(2, "op", Role.Operator) })
        {
            if (user is not null)
            {
                SignIn(user);
            }

            Assert.Equal(DatasetStatus.NotAuthorized, (await _service.ListAsync(true)).Status);
            Assert.Equal(DatasetStatus.NotAuthorized, (await _service.CreateAsync("Name", null, 20)).Status);
            Assert.Equal(DatasetStatus.NotAuthorized, await _service.UpdateAsync(1, "Name", null));
            Assert.Equal(DatasetStatus.NotAuthorized, await _service.SetArchivedAsync(1, true));
            Assert.Equal(DatasetStatus.NotAuthorized, await _service.SetRoiAsync(1, null));
            Assert.Equal(DatasetStatus.NotAuthorized, (await _service.ListDefectTypesAsync(1)).Status);
            Assert.Equal(DatasetStatus.NotAuthorized, await _service.AddDefectTypeAsync(1, "Scratch"));
            Assert.Equal(DatasetStatus.NotAuthorized, await _service.UpdateDefectTypeAsync(1, "Scratch", true));
        }

        Assert.Empty(_repository.Calls);
        Assert.True(_logs.Contains(5010));
    }

    [Fact]
    public async Task The_results_without_a_session_carry_no_data()
    {
        var list = await _service.ListAsync(false);
        var created = await _service.CreateAsync("Name", null, 20);
        var types = await _service.ListDefectTypesAsync(1);

        Assert.Empty(list.Projects);
        Assert.Null(created.ProjectId);
        Assert.Empty(types.Types);
    }

    // ----- validation happens before the repository -----

    [Theory]
    [InlineData("", null, 20)]
    [InlineData("   ", null, 20)]
    [InlineData("a\nb", null, 20)]
    [InlineData("Name", "bad\u0001description", 20)]
    [InlineData("Name", null, 4)]
    [InlineData("Name", null, 51)]
    [InlineData("Name", null, int.MinValue)]
    public async Task CreateAsync_with_input_the_rules_refuse_never_calls_the_repository(string name, string? description, int percent)
    {
        SignIn();

        var result = await _service.CreateAsync(name, description, percent);

        Assert.Equal(DatasetStatus.InvalidInput, result.Status);
        Assert.Null(result.ProjectId);
        Assert.Empty(_repository.Calls);
    }

    [Fact]
    public async Task Invalid_input_is_reported_even_without_a_session_and_still_without_a_call()
    {
        Assert.Equal(DatasetStatus.InvalidInput, (await _service.CreateAsync("", null, 20)).Status);
        Assert.Equal(DatasetStatus.InvalidInput, await _service.UpdateAsync(1, "", null));
        Assert.Equal(DatasetStatus.InvalidInput, await _service.AddDefectTypeAsync(1, ""));
        Assert.Equal(DatasetStatus.InvalidInput, await _service.UpdateDefectTypeAsync(1, "", true));
        Assert.Equal(DatasetStatus.InvalidInput, await _service.SetRoiAsync(1, new RegionOfInterest(0, 0, 100, 100)));
        Assert.Empty(_repository.Calls);
    }

    [Fact]
    public async Task The_length_limits_are_applied_after_trimming()
    {
        SignIn();

        var longName = new string('n', DatasetRules.ProjectNameMaxLength);
        var longDescription = new string('d', DatasetRules.ProjectDescriptionMaxLength);
        var created = await _service.CreateAsync("  " + longName + "  ", " " + longDescription + " ", 20);

        Assert.Equal(DatasetStatus.Done, created.Status);
        Assert.Equal((longName, longDescription, 20), _repository.LastCreate);
        Assert.Equal(DatasetStatus.InvalidInput, (await _service.CreateAsync(longName + "x", null, 20)).Status);
        Assert.Equal(DatasetStatus.InvalidInput, (await _service.CreateAsync("a", longDescription + "x", 20)).Status);
        Assert.Equal(DatasetStatus.InvalidInput, await _service.AddDefectTypeAsync(1, new string('t', DatasetRules.DefectTypeNameMaxLength + 1)));
        Assert.Equal(DatasetStatus.Done, await _service.AddDefectTypeAsync(1, new string('t', DatasetRules.DefectTypeNameMaxLength)));
    }

    [Fact]
    public async Task The_repository_gets_the_trimmed_name_and_a_null_for_a_blank_description()
    {
        SignIn();

        await _service.CreateAsync("  Line 4  ", "   ", 35);
        await _service.UpdateAsync(9, " Renamed ", "  text ");
        await _service.AddDefectTypeAsync(9, "  Scratch ");
        await _service.UpdateDefectTypeAsync(5, " Dent ", false);

        Assert.Equal(("Line 4", null, 35), _repository.LastCreate);
        Assert.Equal((9, "Renamed", "text"), _repository.LastUpdate);
        Assert.Equal((9, "Scratch"), _repository.LastAddType);
        Assert.Equal((5, "Dent", false), _repository.LastUpdateType);
    }

    [Theory]
    [InlineData(-1, 0, 5000, 5000)]
    [InlineData(0, 0, 499, 5000)]
    [InlineData(5001, 0, 5000, 5000)]
    [InlineData(int.MaxValue, 0, 500, 500)]
    [InlineData(0, 0, int.MaxValue, int.MaxValue)]
    public async Task SetRoiAsync_with_an_invalid_region_never_calls_the_repository(int x, int y, int width, int height)
    {
        SignIn();

        Assert.Equal(DatasetStatus.InvalidInput, await _service.SetRoiAsync(1, new RegionOfInterest(x, y, width, height)));
        Assert.Empty(_repository.Calls);
    }

    [Fact]
    public async Task SetRoiAsync_passes_a_valid_region_and_a_null_one_through()
    {
        SignIn();

        Assert.Equal(DatasetStatus.Done, await _service.SetRoiAsync(3, new RegionOfInterest(100, 200, 5000, 6000)));
        Assert.Equal((3, new RegionOfInterest(100, 200, 5000, 6000)), _repository.LastRoi);
        Assert.Equal(DatasetStatus.Done, await _service.SetRoiAsync(3, null));
        Assert.Equal((3, (RegionOfInterest?)null), _repository.LastRoi);
    }

    // ----- status mapping -----

    [Theory]
    [InlineData(0, DatasetStatus.Done)]
    [InlineData(1, DatasetStatus.NotAuthorized)]
    [InlineData(2, DatasetStatus.InvalidInput)]
    [InlineData(3, DatasetStatus.Duplicate)]
    [InlineData(4, DatasetStatus.NotFound)]
    [InlineData(5, DatasetStatus.Conflict)]
    [InlineData(6, DatasetStatus.Archived)]
    public async Task Every_database_status_maps_to_the_matching_interface_status(int number, DatasetStatus expected)
    {
        var db = (DatasetDbStatus)number;
        SignIn();
        _repository.UpdateStatus = db;
        _repository.ArchivedStatus = db;
        _repository.RoiStatus = db;
        _repository.UpdateTypeStatus = db;
        _repository.AddTypeResult = new AddDefectTypeRecord(db, null, null);
        _repository.CreateResult = new CreateProjectRecord(db, db == DatasetDbStatus.Done ? 5 : null, null);
        _repository.ProjectsResult = new ProjectListRecord(db, [Project()]);
        _repository.DefectTypesResult = new DefectTypeListRecord(db, [new DefectType(1, 1, 1, "x", true)]);

        Assert.Equal(expected, await _service.UpdateAsync(1, "n", null));
        Assert.Equal(expected, await _service.SetArchivedAsync(1, true));
        Assert.Equal(expected, await _service.SetRoiAsync(1, null));
        Assert.Equal(expected, await _service.UpdateDefectTypeAsync(1, "n", true));
        Assert.Equal(expected, await _service.AddDefectTypeAsync(1, "n"));
        Assert.Equal(expected, (await _service.CreateAsync("n", null, 20)).Status);

        var list = await _service.ListAsync(false);
        var types = await _service.ListDefectTypesAsync(1);
        Assert.Equal(expected, list.Status);
        Assert.Equal(expected, types.Status);

        // Rows are returned only with Done.
        Assert.Equal(expected == DatasetStatus.Done ? 1 : 0, list.Projects.Count);
        Assert.Equal(expected == DatasetStatus.Done ? 1 : 0, types.Types.Count);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_status_outside_the_contract_is_a_data_access_error()
    {
        SignIn();
        _repository.UpdateStatus = (DatasetDbStatus)99;

        await Assert.ThrowsAsync<DataAccessException>(() => _service.UpdateAsync(1, "n", null));

        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_successful_create_without_a_project_id_is_a_data_access_error()
    {
        SignIn();
        _repository.CreateResult = new CreateProjectRecord(DatasetDbStatus.Done, null, null);

        await Assert.ThrowsAsync<DataAccessException>(() => _service.CreateAsync("n", null, 20));

        AssertTokensZeroed();
    }

    [Fact]
    public async Task A_successful_create_returns_the_new_project_id()
    {
        SignIn();
        _repository.CreateResult = new CreateProjectRecord(DatasetDbStatus.Done, 42, Guid.NewGuid());

        var result = await _service.CreateAsync("n", null, 20);

        Assert.Equal(DatasetStatus.Done, result.Status);
        Assert.Equal(42, result.ProjectId);
    }

    [Fact]
    public async Task The_list_passes_the_archived_flag_and_returns_the_projects()
    {
        SignIn();
        _repository.ProjectsResult = new ProjectListRecord(DatasetDbStatus.Done, [Project(1), Project(2)]);

        var list = await _service.ListAsync(true);

        Assert.True(_repository.LastIncludeArchived);
        Assert.Equal([1, 2], list.Projects.Select(p => p.ProjectId));
        await _service.ListAsync(false);
        Assert.False(_repository.LastIncludeArchived);
    }

    // ----- token hygiene -----

    [Fact]
    public async Task The_token_copy_is_zeroed_after_every_operation_and_the_session_token_is_untouched()
    {
        var token = SignIn();
        var original = (byte[])token.Clone();

        await _service.ListAsync(true);
        await _service.CreateAsync("n", null, 20);
        await _service.UpdateAsync(1, "n", null);
        await _service.SetArchivedAsync(1, true);
        await _service.SetRoiAsync(1, null);
        await _service.ListDefectTypesAsync(1);
        await _service.AddDefectTypeAsync(1, "n");
        await _service.UpdateDefectTypeAsync(1, "n", true);

        Assert.Equal(8, _repository.ReceivedTokens.Count);
        AssertTokensZeroed();
        Assert.All(_repository.ReceivedTokens, t => Assert.NotSame(token, t));
        Assert.Equal(original, token);
        Assert.Equal(original, _session.CopyToken());
    }

    [Fact]
    public async Task The_token_copy_is_zeroed_when_the_repository_throws()
    {
        SignIn();
        _repository.Exception = new DataAccessException("down", new InvalidOperationException());

        await Assert.ThrowsAsync<DataAccessException>(() => _service.ListAsync(true));
        await Assert.ThrowsAsync<DataAccessException>(() => _service.CreateAsync("n", null, 20));
        await Assert.ThrowsAsync<DataAccessException>(() => _service.UpdateAsync(1, "n", null));
        await Assert.ThrowsAsync<DataAccessException>(() => _service.SetArchivedAsync(1, true));
        await Assert.ThrowsAsync<DataAccessException>(() => _service.SetRoiAsync(1, null));
        await Assert.ThrowsAsync<DataAccessException>(() => _service.ListDefectTypesAsync(1));
        await Assert.ThrowsAsync<DataAccessException>(() => _service.AddDefectTypeAsync(1, "n"));
        await Assert.ThrowsAsync<DataAccessException>(() => _service.UpdateDefectTypeAsync(1, "n", true));

        Assert.Equal(8, _repository.ReceivedTokens.Count);
        AssertTokensZeroed();
    }

    [Fact]
    public async Task The_token_copy_is_zeroed_when_the_call_is_cancelled()
    {
        SignIn();
        _repository.Exception = new OperationCanceledException();

        await Assert.ThrowsAsync<OperationCanceledException>(() => _service.ListAsync(true));

        AssertTokensZeroed();
    }

    [Fact]
    public async Task Nothing_is_logged_that_could_identify_the_token_or_the_text_typed()
    {
        var token = SignIn();

        await _service.CreateAsync("Confidential line", "secret description", 20);
        await _service.AddDefectTypeAsync(1, "Confidential type");

        var text = _logs.AllText;
        Assert.DoesNotContain("Confidential", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret description", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(token), text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToBase64String(token), text, StringComparison.Ordinal);
    }

    // ----- logging -----

    [Fact]
    public async Task Successful_changes_are_logged_by_id_only()
    {
        SignIn();
        _repository.CreateResult = new CreateProjectRecord(DatasetDbStatus.Done, 12, Guid.NewGuid());

        await _service.CreateAsync("n", null, 20);
        await _service.SetArchivedAsync(12, true);

        Assert.True(_logs.Contains(5011));
        Assert.True(_logs.Contains(5012));
    }

    [Fact]
    public async Task A_refusal_by_the_database_of_input_the_client_validated_is_logged()
    {
        SignIn();
        _repository.UpdateStatus = DatasetDbStatus.InvalidInput;

        Assert.Equal(DatasetStatus.InvalidInput, await _service.UpdateAsync(1, "n", null));

        Assert.True(_logs.Contains(5017));
    }

    [Fact]
    public async Task The_database_saying_unauthorized_is_logged()
    {
        SignIn();
        _repository.ArchivedStatus = DatasetDbStatus.Unauthorized;

        Assert.Equal(DatasetStatus.NotAuthorized, await _service.SetArchivedAsync(1, true));

        Assert.True(_logs.Contains(5010));
    }

    // ----- construction -----

    [Fact]
    public void Null_dependencies_are_refused()
    {
        Assert.Throws<ArgumentNullException>(() => new ProjectService(null!, _session, _logs.CreateLogger<ProjectService>()));
        Assert.Throws<ArgumentNullException>(() => new ProjectService(_repository, null!, _logs.CreateLogger<ProjectService>()));
        Assert.Throws<ArgumentNullException>(() => new ProjectService(_repository, _session, null!));
    }
}
