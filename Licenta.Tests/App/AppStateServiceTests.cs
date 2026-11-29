using Licenta.Core.App;
using Licenta.Core.Data;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.App;

public sealed class AppStateServiceTests : IDisposable
{
    private readonly FakeAuthRepository _repository = new();
    private readonly ListLoggerProvider _logs = new();

    [Fact]
    public async Task Ready_when_schema_matches_and_users_exist()
    {
        _repository.State = new AppStateRecord(SchemaInfo.ExpectedVersion, true, 12);

        Assert.Equal(new DatabaseState(DatabaseStatus.Ready, SchemaInfo.ExpectedVersion), await CreateService().GetDatabaseStateAsync());
    }

    [Fact]
    public async Task FirstRun_when_no_users()
    {
        _repository.State = new AppStateRecord(SchemaInfo.ExpectedVersion, false, 12);

        Assert.Equal(DatabaseStatus.FirstRun, (await CreateService().GetDatabaseStateAsync()).Status);
    }

    [Fact]
    public async Task SchemaMismatch_reports_found_version()
    {
        _repository.State = new AppStateRecord(SchemaInfo.ExpectedVersion + 1, true, 12);

        Assert.Equal(new DatabaseState(DatabaseStatus.SchemaMismatch, SchemaInfo.ExpectedVersion + 1), await CreateService().GetDatabaseStateAsync());
    }

    [Fact]
    public async Task Unreachable_instead_of_throwing()
    {
        _repository.GetStateException = new DataAccessException("Database call app.usp_App_GetState failed.", new TimeoutException());

        Assert.Equal(new DatabaseState(DatabaseStatus.Unreachable, null), await CreateService().GetDatabaseStateAsync());
        Assert.True(_logs.Contains(2001));
    }

    private AppStateService CreateService() => new(_repository, _logs.CreateLogger<AppStateService>());

    public void Dispose() => _logs.Dispose();
}
