using Licenta.Core.Data;
using Licenta.Core.Logging;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.App;

/// <summary>Start-up check of the database through <c>app.usp_App_GetState</c>.</summary>
internal sealed class AppStateService : IAppStateService
{
    /// <summary>SQL Server error "Could not find stored procedure": the schema is not installed.</summary>
    private const int ProcedureNotFound = 2812;

    private readonly IAuthRepository _repository;
    private readonly ILogger<AppStateService> _logger;

    public AppStateService(IAuthRepository repository, ILogger<AppStateService> logger)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<DatabaseState> GetDatabaseStateAsync(CancellationToken cancellationToken = default)
    {
        AppStateRecord state;
        try
        {
            state = await _repository.GetAppStateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DataAccessException ex) when (ex.InnerException is SqlException { Number: ProcedureNotFound })
        {
            _logger.SchemaMismatch(null, SchemaInfo.ExpectedVersion);
            return new DatabaseState(DatabaseStatus.SchemaMismatch, null);
        }
        catch (DataAccessException ex)
        {
            _logger.DatabaseUnreachable(ex);
            return new DatabaseState(DatabaseStatus.Unreachable, null);
        }

        if (state.SchemaVersion != SchemaInfo.ExpectedVersion)
        {
            _logger.SchemaMismatch(state.SchemaVersion, SchemaInfo.ExpectedVersion);
            return new DatabaseState(DatabaseStatus.SchemaMismatch, state.SchemaVersion);
        }

        return new DatabaseState(state.HasUsers ? DatabaseStatus.Ready : DatabaseStatus.FirstRun, state.SchemaVersion);
    }
}
