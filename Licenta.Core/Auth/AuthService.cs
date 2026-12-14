using Licenta.Core.Data;
using Licenta.Core.Logging;
using Licenta.Core.Security;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Auth;

/// <summary>
/// The authentication flows of docs/auth.md. The database decides every security outcome;
/// the local checks only give a fast answer for input the database would reject anyway.
/// </summary>
internal sealed class AuthService : IAuthService
{
    private const int MachineNameMaxLength = 64;

    /// <summary>The name of this computer, as sent with a login; null when it cannot be read.</summary>
    internal static readonly string? MachineName = GetMachineName();

    private readonly IAuthRepository _repository;
    private readonly IPasswordHasher _hasher;
    private readonly SessionContext _session;
    private readonly ILogger<AuthService> _logger;

    public AuthService(IAuthRepository repository, IPasswordHasher hasher, SessionContext session, ILogger<AuthService> logger)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// <para>
    /// A username that fails <see cref="UsernameRules"/> cannot exist, so the result is
    /// <see cref="LoginStatus.InvalidCredentials"/> without contacting the database and without
    /// saying which rule failed. This reveals nothing about existing accounts (the decision
    /// depends only on the typed text) and the database would answer the same way without
    /// counting the attempt.
    /// </para>
    /// <para>
    /// Every attempt that reaches verification costs exactly one BCrypt computation, whether or
    /// not the account exists: for an unknown name the database returns a stable fake salt.
    /// </para>
    /// </summary>
    public async Task<LoginResult> LoginAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(username);
        ArgumentNullException.ThrowIfNull(password);

        var name = UsernameRules.Normalize(username);
        if (!UsernameRules.IsValid(name))
        {
            _logger.LoginRejectedLocally();
            return new LoginResult(LoginStatus.InvalidCredentials, null, null);
        }

        var begin = await _repository.BeginLoginAsync(name, cancellationToken).ConfigureAwait(false);
        switch (begin.Status)
        {
            case BeginLoginStatus.Throttled:
                _logger.LoginThrottled(begin.RetryAfterSeconds);
                return new LoginResult(LoginStatus.Throttled, null, ToRetryAfter(begin.RetryAfterSeconds));

            case BeginLoginStatus.InvalidInput:
                _logger.ServerRejectedValidatedInput(nameof(LoginAsync));
                return new LoginResult(LoginStatus.InvalidCredentials, null, null);

            case BeginLoginStatus.Continue when begin.AttemptId is { } attemptId && begin.Salt is { } salt:
                return await CompleteLoginAsync(password, attemptId, salt, cancellationToken).ConfigureAwait(false);

            default:
                throw new DataAccessException("Database call app.usp_Auth_Begin returned a result that does not match the contract.", new InvalidDataException("Missing attempt or salt."));
        }
    }

    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        var user = _session.CurrentUser;
        var token = _session.SignOut();
        if (token is null)
        {
            return;
        }

        try
        {
            await _repository.LogoutAsync(token, cancellationToken).ConfigureAwait(false);
            if (user is not null)
            {
                _logger.LoggedOut(user.UserId);
            }
        }
        catch (DataAccessException ex)
        {
            // The local session is already gone and its token is zeroed below, so nobody can use
            // the server-side session; it expires after SessionIdleMinutes.
            _logger.LogoutServerCallFailed(ex);
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }

    public async Task<SessionCheck> CheckSessionAsync(CancellationToken cancellationToken = default)
    {
        if (_session.CopySession() is not { } current)
        {
            return SessionCheck.NotSignedIn;
        }

        try
        {
            var server = await _repository.GetSessionAsync(current.Token, cancellationToken).ConfigureAwait(false);
            if (server is not null && server.User == current.User)
            {
                return SessionCheck.Valid;
            }

            // Only the session that was checked is dropped: a new login may have replaced it meanwhile.
            var dropped = _session.SignOutIfCurrent(current.Token);
            if (dropped is null)
            {
                return _session.IsAuthenticated ? SessionCheck.Valid : SessionCheck.NotSignedIn;
            }

            SessionContext.Zero(dropped);
            _logger.SessionEnded(current.User.UserId);

            if (server is not null)
            {
                // Still valid on the server but for different account data (for example the role
                // changed): end it there too, so the token cannot be used any more.
                await RevokeAsync((byte[])current.Token.Clone(), cancellationToken).ConfigureAwait(false);
            }

            return SessionCheck.Ended;
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public async Task<CreateUserStatus> CreateFirstAdminAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(username);
        ArgumentNullException.ThrowIfNull(password);

        var name = UsernameRules.Normalize(username);
        var inputStatus = ValidateNewAccount(name, password);
        if (inputStatus is { } invalid)
        {
            return invalid;
        }

        var state = await _repository.GetAppStateAsync(cancellationToken).ConfigureAwait(false);
        if (state.HasUsers)
        {
            _logger.FirstAdminAlreadyInitialized();
            return CreateUserStatus.AlreadyInitialized;
        }

        var salt = _hasher.GenerateSalt(state.BcryptWorkFactor);
        var proof = await _hasher.ComputeProofAsync(password, salt, cancellationToken).ConfigureAwait(false);
        var status = await _repository.CreateFirstAdminAsync(name, salt, proof, MachineName, cancellationToken).ConfigureAwait(false);

        switch (status)
        {
            case CreateFirstAdminDbStatus.Created:
                _logger.FirstAdminCreated(name);
                return CreateUserStatus.Created;
            case CreateFirstAdminDbStatus.UsersExist:
                _logger.FirstAdminAlreadyInitialized();
                return CreateUserStatus.AlreadyInitialized;
            default:
                _logger.ServerRejectedValidatedInput(nameof(CreateFirstAdminAsync));
                return CreateUserStatus.InvalidUsername;
        }
    }

    public async Task<CreateUserStatus> CreateUserAsync(string username, string password, Role role, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(username);
        ArgumentNullException.ThrowIfNull(password);
        if (!Enum.IsDefined(role))
        {
            throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown role.");
        }

        // Fast local answer; the stored procedure checks the role again from the session.
        var session = _session.CopySession();
        if (session is not { } current || current.User.Role != Role.Admin)
        {
            SessionContext.Zero(session?.Token);
            _logger.CreateUserNotAuthorized(session?.User.UserId);
            return CreateUserStatus.NotAuthorized;
        }

        try
        {
            var name = UsernameRules.Normalize(username);
            var inputStatus = ValidateNewAccount(name, password);
            if (inputStatus is { } invalid)
            {
                return invalid;
            }

            var state = await _repository.GetAppStateAsync(cancellationToken).ConfigureAwait(false);
            var salt = _hasher.GenerateSalt(state.BcryptWorkFactor);
            var proof = await _hasher.ComputeProofAsync(password, salt, cancellationToken).ConfigureAwait(false);
            var status = await _repository.CreateUserAsync(current.Token, name, role, salt, proof, cancellationToken).ConfigureAwait(false);

            switch (status)
            {
                case CreateUserDbStatus.Created:
                    _logger.UserCreated(name, role, current.User.UserId);
                    return CreateUserStatus.Created;
                case CreateUserDbStatus.Unauthorized:
                    _logger.CreateUserNotAuthorized(current.User.UserId);
                    return CreateUserStatus.NotAuthorized;
                case CreateUserDbStatus.UsernameExists:
                    return CreateUserStatus.UsernameTaken;
                default:
                    _logger.ServerRejectedValidatedInput(nameof(CreateUserAsync));
                    return CreateUserStatus.InvalidUsername;
            }
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public async Task<ChangePasswordStatus> ChangeOwnPasswordAsync(string currentPassword, string newPassword, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(currentPassword);
        ArgumentNullException.ThrowIfNull(newPassword);

        if (_session.CopySession() is not { } current)
        {
            return ChangePasswordStatus.NotAuthorized;
        }

        try
        {
            if (!PasswordRules.IsValid(newPassword))
            {
                return ChangePasswordStatus.InvalidNewPassword;
            }

            // The stored salt is needed to compute the proof of the current password.
            var serverSession = await _repository.GetSessionAsync(current.Token, cancellationToken).ConfigureAwait(false);
            if (serverSession is null)
            {
                _logger.PasswordChangeNotAuthorized();
                return ChangePasswordStatus.NotAuthorized;
            }

            var state = await _repository.GetAppStateAsync(cancellationToken).ConfigureAwait(false);
            var newSalt = _hasher.GenerateSalt(state.BcryptWorkFactor);

            // Two independent BCrypt computations: run them in parallel on the thread pool.
            var currentProofTask = _hasher.ComputeProofAsync(currentPassword, serverSession.PasswordSalt, cancellationToken);
            var newProofTask = _hasher.ComputeProofAsync(newPassword, newSalt, cancellationToken);
            await Task.WhenAll(currentProofTask, newProofTask).ConfigureAwait(false);

            var result = await _repository.SetOwnPasswordAsync(
                current.Token,
                await currentProofTask.ConfigureAwait(false),
                newSalt,
                await newProofTask.ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);

            switch (result.Status)
            {
                case SetOwnPasswordDbStatus.Changed:
                    _logger.PasswordChanged(current.User.UserId);
                    return ChangePasswordStatus.Changed;
                case SetOwnPasswordDbStatus.Unauthorized:
                    _logger.PasswordChangeNotAuthorized();
                    return ChangePasswordStatus.NotAuthorized;
                case SetOwnPasswordDbStatus.WrongCurrentPassword:
                    _logger.PasswordChangeWrongCurrent(current.User.UserId);
                    return ChangePasswordStatus.InvalidCurrentPassword;
                case SetOwnPasswordDbStatus.Paused:
                    _logger.PasswordChangeThrottled(current.User.UserId, result.RetryAfterSeconds);
                    return ChangePasswordStatus.Throttled;
                case SetOwnPasswordDbStatus.InvalidInput:
                    _logger.ServerRejectedValidatedInput(nameof(ChangeOwnPasswordAsync));
                    return ChangePasswordStatus.InvalidNewPassword;
                default:
                    // The repository only returns defined values; this guards a future enum member.
                    throw new DataAccessException(
                        "Database call app.usp_Users_SetOwnPassword returned a result that does not match the contract.",
                        new InvalidDataException("Unhandled status."));
            }
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    private async Task<LoginResult> CompleteLoginAsync(string password, Guid attemptId, string salt, CancellationToken cancellationToken)
    {
        // The only BCrypt computation of the attempt; it runs for real and fake salts alike.
        var proof = await _hasher.ComputeProofAsync(password, salt, cancellationToken).ConfigureAwait(false);
        var complete = await _repository.CompleteLoginAsync(attemptId, proof, MachineName, cancellationToken).ConfigureAwait(false);

        if (complete.Status != CompleteLoginStatus.Succeeded || complete.User is not { } user || complete.SessionToken is not { } token)
        {
            _logger.LoginFailed();
            return new LoginResult(LoginStatus.InvalidCredentials, null, ToRetryAfter(complete.RetryAfterSeconds));
        }

        // The rehash needs its own copy: the session owns (and later zeroes) the original.
        var rehashToken = complete.NeedsRehash ? (byte[])token.Clone() : null;
        var previousToken = _session.SignIn(user, token);
        _logger.LoginSucceeded(user.Username, user.UserId, user.Role);

        if (previousToken is not null)
        {
            await RevokeAsync(previousToken, cancellationToken).ConfigureAwait(false);
        }

        if (rehashToken is not null)
        {
            await TryRehashAsync(user, rehashToken, proof, password, cancellationToken).ConfigureAwait(false);
        }

        return new LoginResult(LoginStatus.Success, user, null);
    }

    /// <summary>
    /// Re-hashes the password with the current work factor. Never fails the login that triggered it.
    /// Takes ownership of <paramref name="token"/> and zeroes it.
    /// </summary>
    private async Task TryRehashAsync(AuthenticatedUser user, byte[] token, string currentProof, string password, CancellationToken cancellationToken)
    {
        try
        {
            var state = await _repository.GetAppStateAsync(cancellationToken).ConfigureAwait(false);
            var salt = _hasher.GenerateSalt(state.BcryptWorkFactor);
            var proof = await _hasher.ComputeProofAsync(password, salt, cancellationToken).ConfigureAwait(false);
            var result = await _repository.SetOwnPasswordAsync(token, currentProof, salt, proof, cancellationToken).ConfigureAwait(false);

            // Any non-success (including Paused) is logged and ignored: the login stands.
            if (result.Status == SetOwnPasswordDbStatus.Changed)
            {
                _logger.RehashSucceeded(user.UserId, state.BcryptWorkFactor);
            }
            else
            {
                _logger.RehashRejected(user.UserId, result.Status.ToString());
            }
        }
        catch (Exception ex) when (ex is DataAccessException or OperationCanceledException or InvalidOperationException or ArgumentException)
        {
            _logger.RehashFailed(user.UserId, ex);
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }

    /// <summary>Best-effort revocation of a session replaced by a new login. Zeroes <paramref name="token"/>.</summary>
    private async Task RevokeAsync(byte[] token, CancellationToken cancellationToken)
    {
        try
        {
            await _repository.LogoutAsync(token, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DataAccessException or OperationCanceledException)
        {
            _logger.LogoutServerCallFailed(ex);
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }

    private static CreateUserStatus? ValidateNewAccount(string name, string password)
    {
        if (!UsernameRules.IsValid(name))
        {
            return CreateUserStatus.InvalidUsername;
        }

        if (!PasswordRules.IsValid(password))
        {
            return CreateUserStatus.InvalidPassword;
        }

        return null;
    }

    private static TimeSpan? ToRetryAfter(int? seconds) =>
        seconds is { } s ? TimeSpan.FromSeconds(Math.Max(0, s)) : null;

    private static string? GetMachineName()
    {
        try
        {
            var name = Environment.MachineName;
            return name.Length <= MachineNameMaxLength ? name : name[..MachineNameMaxLength];
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
