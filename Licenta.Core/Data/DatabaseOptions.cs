namespace Licenta.Core.Data;

/// <summary>Bound from the "Database" section of appsettings.json.</summary>
public sealed class DatabaseOptions
{
    public const string SectionName = "Database";

    /// <summary>
    /// SQL Server connection string. Must use Encrypt=True. With Windows authentication it
    /// holds no secret; a connection string with a password must never be committed.
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;
}
