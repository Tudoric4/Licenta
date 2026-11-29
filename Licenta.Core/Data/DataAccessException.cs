namespace Licenta.Core.Data;

/// <summary>
/// The database could not be reached or returned an unexpected error. The message is safe to
/// log but must not be shown to the user; the UI shows a generic message instead.
/// </summary>
public sealed class DataAccessException : Exception
{
    public DataAccessException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
