namespace Licenta.Core.Auth;

/// <summary>
/// Who is signed in. Read-only for consumers; only the authentication service changes it.
/// The session token itself is never exposed here.
/// </summary>
public interface ISessionContext
{
    AuthenticatedUser? CurrentUser { get; }

    bool IsAuthenticated { get; }

    bool IsInRole(Role role);

    /// <summary>Raised after sign-in and sign-out. May be raised on a background thread.</summary>
    event EventHandler? Changed;
}
