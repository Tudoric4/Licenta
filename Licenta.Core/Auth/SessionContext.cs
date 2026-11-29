using System.Security.Cryptography;
using Licenta.Core.Data;

namespace Licenta.Core.Auth;

/// <summary>
/// The current user and the session token, in memory only. The token is never exposed
/// publicly; Core code gets a copy, which it must zero after use. Thread-safe.
/// </summary>
internal sealed class SessionContext : ISessionContext
{
    private readonly Lock _gate = new();
    private AuthenticatedUser? _user;
    private byte[]? _token;

    public event EventHandler? Changed;

    public AuthenticatedUser? CurrentUser
    {
        get
        {
            lock (_gate)
            {
                return _user;
            }
        }
    }

    public bool IsAuthenticated => CurrentUser is not null;

    public bool IsInRole(Role role) => CurrentUser?.Role == role;

    /// <summary>
    /// Makes <paramref name="user"/> current. Takes ownership of <paramref name="token"/>
    /// (it is zeroed at sign-out). Returns the previous token, if any; the caller owns it and
    /// must zero it.
    /// </summary>
    public byte[]? SignIn(AuthenticatedUser user, byte[] token)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(token);
        if (token.Length != SqlAuthRepository.SessionTokenLength)
        {
            throw new ArgumentException("The session token must be 32 bytes.", nameof(token));
        }

        byte[]? previous;
        lock (_gate)
        {
            previous = _token;
            _token = token;
            _user = user;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return previous;
    }

    /// <summary>
    /// Clears the current user. Returns the token, if any; the caller owns it and must zero it.
    /// </summary>
    public byte[]? SignOut()
    {
        byte[]? token;
        bool wasSignedIn;
        lock (_gate)
        {
            token = _token;
            wasSignedIn = _user is not null;
            _token = null;
            _user = null;
        }

        if (wasSignedIn)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return token;
    }

    /// <summary>
    /// Clears the current user only if the current token equals <paramref name="expectedToken"/>.
    /// Returns the removed token (the caller owns it and must zero it), or null when the session
    /// was already replaced or ended.
    /// </summary>
    public byte[]? SignOutIfCurrent(ReadOnlySpan<byte> expectedToken)
    {
        byte[]? token;
        lock (_gate)
        {
            if (_token is null || !CryptographicOperations.FixedTimeEquals(_token, expectedToken))
            {
                return null;
            }

            token = _token;
            _token = null;
            _user = null;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return token;
    }

    /// <summary>A copy of the token, or null when signed out. The caller must zero the copy.</summary>
    public byte[]? CopyToken()
    {
        lock (_gate)
        {
            return _token is null ? null : (byte[])_token.Clone();
        }
    }

    /// <summary>A copy of the token together with the user it belongs to, read atomically.</summary>
    public (AuthenticatedUser User, byte[] Token)? CopySession()
    {
        lock (_gate)
        {
            return _user is null || _token is null ? null : (_user, (byte[])_token.Clone());
        }
    }

    public static void Zero(byte[]? buffer)
    {
        if (buffer is not null)
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }
}
