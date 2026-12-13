namespace Licenta.Core.App;

public enum DatabaseStatus
{
    /// <summary>Schema matches and at least one user exists.</summary>
    Ready,

    /// <summary>Schema matches but no user exists yet: the first administrator must be created.</summary>
    FirstRun,

    /// <summary>The database schema version is not the one this build expects.</summary>
    SchemaMismatch,

    /// <summary>The database could not be reached or queried.</summary>
    Unreachable,
}

public sealed record DatabaseState(DatabaseStatus Status, int? SchemaVersion);

/// <summary>Start-up check of the database. Never throws for connectivity problems; it reports them.</summary>
public interface IAppStateService
{
    Task<DatabaseState> GetDatabaseStateAsync(CancellationToken cancellationToken = default);
}

public static class SchemaInfo
{
    /// <summary>Highest migration in db/migrations that this build was written against.</summary>
    public const int ExpectedVersion = 11;
}
