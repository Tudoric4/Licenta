namespace Licenta.Core.Data;

/// <summary>
/// The database could not be reached or returned an unexpected error. The message is safe to
/// log but must not be shown to the user; the UI shows a generic message instead.
/// </summary>
public sealed class DataAccessException : Exception
{
    public DataAccessException(string message, Exception innerException)
        : this(message, innerException, isTransient: false)
    {
    }

    public DataAccessException(string message, Exception innerException, bool isTransient)
        : base(message, innerException)
    {
        IsTransient = isTransient;
    }

    /// <summary>
    /// True when the failure is one of reaching the database (no connection, a connection that
    /// broke, a timeout, a server that is starting or stopping), so the same call may succeed a
    /// little later. False for everything that would fail the same way again: an error raised by
    /// the procedure itself, or a result that does not match the contract. Whether the call was
    /// applied before it failed is not known in either case.
    /// </summary>
    public bool IsTransient { get; }
}
