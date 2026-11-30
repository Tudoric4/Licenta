using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Logging;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Dataset;

/// <summary>What the project and dataset services share: the administrator session and the status mapping.</summary>
internal static class DatasetCalls
{
    /// <summary>
    /// A copy of the session when an administrator is signed in; the caller must zero the token.
    /// This is only the fast local answer: every stored procedure reads the role from the session again.
    /// </summary>
    public static (AuthenticatedUser User, byte[] Token)? CopyAdminSession(SessionContext session, ILogger logger, string operation)
    {
        var copy = session.CopySession();
        if (copy is { } current && current.User.Role == Role.Admin)
        {
            return current;
        }

        SessionContext.Zero(copy?.Token);
        logger.DatasetNotAuthorized(operation, copy?.User.UserId);
        return null;
    }

    public static DatasetStatus ToStatus(DatasetDbStatus status) => status switch
    {
        DatasetDbStatus.Done => DatasetStatus.Done,
        DatasetDbStatus.Unauthorized => DatasetStatus.NotAuthorized,
        DatasetDbStatus.InvalidInput => DatasetStatus.InvalidInput,
        DatasetDbStatus.Duplicate => DatasetStatus.Duplicate,
        DatasetDbStatus.NotFound => DatasetStatus.NotFound,
        DatasetDbStatus.Conflict => DatasetStatus.Conflict,
        DatasetDbStatus.Archived => DatasetStatus.Archived,
        _ => throw new DataAccessException(
            "A database call returned a result that does not match the contract.",
            new InvalidDataException("Unexpected status.")),
    };
}

internal sealed class ProjectService : IProjectService
{
    private readonly IDatasetRepository _repository;
    private readonly SessionContext _session;
    private readonly ILogger<ProjectService> _logger;

    public ProjectService(IDatasetRepository repository, SessionContext session, ILogger<ProjectService> logger)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<ProjectListResult> ListAsync(bool includeArchived, CancellationToken cancellationToken = default)
    {
        if (DatasetCalls.CopyAdminSession(_session, _logger, nameof(ListAsync)) is not { } current)
        {
            return new ProjectListResult(DatasetStatus.NotAuthorized, []);
        }

        try
        {
            var record = await _repository.ListProjectsAsync(current.Token, includeArchived, cancellationToken).ConfigureAwait(false);
            var status = Map(record.Status, nameof(ListAsync), current.User.UserId);
            return new ProjectListResult(status, status == DatasetStatus.Done ? record.Projects : []);
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public async Task<CreateProjectResult> CreateAsync(string name, string? description, int testPercent, CancellationToken cancellationToken = default)
    {
        var cleanName = DatasetRules.NormalizeName(name, DatasetRules.ProjectNameMaxLength);
        var cleanDescription = DatasetRules.NormalizeDescription(description, out var descriptionValid);
        if (cleanName is null || !descriptionValid || !DatasetRules.IsValidTestPercent(testPercent))
        {
            return new CreateProjectResult(DatasetStatus.InvalidInput, null);
        }

        if (DatasetCalls.CopyAdminSession(_session, _logger, nameof(CreateAsync)) is not { } current)
        {
            return new CreateProjectResult(DatasetStatus.NotAuthorized, null);
        }

        try
        {
            var record = await _repository.CreateProjectAsync(current.Token, cleanName, cleanDescription, testPercent, cancellationToken).ConfigureAwait(false);
            var status = Map(record.Status, nameof(CreateAsync), current.User.UserId);
            if (status != DatasetStatus.Done)
            {
                return new CreateProjectResult(status, null);
            }

            if (record.ProjectId is not { } projectId)
            {
                throw new DataAccessException(
                    "Database call app.usp_Projects_Create returned a result that does not match the contract.",
                    new InvalidDataException("The project id is missing."));
            }

            _logger.ProjectCreated(projectId, current.User.UserId);
            return new CreateProjectResult(DatasetStatus.Done, projectId);
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public Task<DatasetStatus> UpdateAsync(int projectId, string name, string? description, CancellationToken cancellationToken = default)
    {
        var cleanName = DatasetRules.NormalizeName(name, DatasetRules.ProjectNameMaxLength);
        var cleanDescription = DatasetRules.NormalizeDescription(description, out var descriptionValid);
        if (cleanName is null || !descriptionValid)
        {
            return Task.FromResult(DatasetStatus.InvalidInput);
        }

        return ChangeAsync(
            nameof(UpdateAsync),
            projectId,
            "details",
            (token, ct) => _repository.UpdateProjectAsync(token, projectId, cleanName, cleanDescription, ct),
            cancellationToken);
    }

    public Task<DatasetStatus> SetArchivedAsync(int projectId, bool isArchived, CancellationToken cancellationToken = default) =>
        ChangeAsync(
            nameof(SetArchivedAsync),
            projectId,
            isArchived ? "archived" : "restored",
            (token, ct) => _repository.SetProjectArchivedAsync(token, projectId, isArchived, ct),
            cancellationToken);

    public Task<DatasetStatus> SetRoiAsync(int projectId, RegionOfInterest? roi, CancellationToken cancellationToken = default)
    {
        if (roi is { } region && !DatasetRules.IsValid(region))
        {
            return Task.FromResult(DatasetStatus.InvalidInput);
        }

        return ChangeAsync(
            nameof(SetRoiAsync),
            projectId,
            roi is null ? "region of interest removed" : "region of interest set",
            (token, ct) => _repository.SetProjectRoiAsync(token, projectId, roi, ct),
            cancellationToken);
    }

    public async Task<DefectTypeListResult> ListDefectTypesAsync(int projectId, CancellationToken cancellationToken = default)
    {
        if (DatasetCalls.CopyAdminSession(_session, _logger, nameof(ListDefectTypesAsync)) is not { } current)
        {
            return new DefectTypeListResult(DatasetStatus.NotAuthorized, []);
        }

        try
        {
            var record = await _repository.ListDefectTypesAsync(current.Token, projectId, cancellationToken).ConfigureAwait(false);
            var status = Map(record.Status, nameof(ListDefectTypesAsync), current.User.UserId);
            return new DefectTypeListResult(status, status == DatasetStatus.Done ? record.Types : []);
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public Task<DatasetStatus> AddDefectTypeAsync(int projectId, string name, CancellationToken cancellationToken = default)
    {
        var cleanName = DatasetRules.NormalizeName(name, DatasetRules.DefectTypeNameMaxLength);
        if (cleanName is null)
        {
            return Task.FromResult(DatasetStatus.InvalidInput);
        }

        return ChangeAsync(
            nameof(AddDefectTypeAsync),
            projectId,
            "defect type added",
            async (token, ct) => (await _repository.AddDefectTypeAsync(token, projectId, cleanName, ct).ConfigureAwait(false)).Status,
            cancellationToken);
    }

    public async Task<DatasetStatus> UpdateDefectTypeAsync(int defectTypeId, string name, bool isActive, CancellationToken cancellationToken = default)
    {
        var cleanName = DatasetRules.NormalizeName(name, DatasetRules.DefectTypeNameMaxLength);
        if (cleanName is null)
        {
            return DatasetStatus.InvalidInput;
        }

        if (DatasetCalls.CopyAdminSession(_session, _logger, nameof(UpdateDefectTypeAsync)) is not { } current)
        {
            return DatasetStatus.NotAuthorized;
        }

        try
        {
            var status = await _repository.UpdateDefectTypeAsync(current.Token, defectTypeId, cleanName, isActive, cancellationToken).ConfigureAwait(false);
            return Map(status, nameof(UpdateDefectTypeAsync), current.User.UserId);
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    private async Task<DatasetStatus> ChangeAsync(
        string operation,
        int projectId,
        string change,
        Func<byte[], CancellationToken, Task<DatasetDbStatus>> call,
        CancellationToken cancellationToken)
    {
        if (DatasetCalls.CopyAdminSession(_session, _logger, operation) is not { } current)
        {
            return DatasetStatus.NotAuthorized;
        }

        try
        {
            var status = Map(await call(current.Token, cancellationToken).ConfigureAwait(false), operation, current.User.UserId);
            if (status == DatasetStatus.Done)
            {
                _logger.ProjectChanged(projectId, change, current.User.UserId);
            }

            return status;
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    private DatasetStatus Map(DatasetDbStatus dbStatus, string operation, int actorUserId)
    {
        var status = DatasetCalls.ToStatus(dbStatus);
        if (status == DatasetStatus.NotAuthorized)
        {
            _logger.DatasetNotAuthorized(operation, actorUserId);
        }
        else if (status == DatasetStatus.InvalidInput)
        {
            // The input was validated here with the same rules; the database disagreeing is worth a look.
            _logger.DatasetRejectedValidatedInput(operation, dbStatus.ToString());
        }

        return status;
    }
}
