namespace Licenta.Core.Auth;

/// <summary>The signed-in user, as stored in the database (not as typed at login).</summary>
public sealed record AuthenticatedUser(int UserId, string Username, Role Role);
