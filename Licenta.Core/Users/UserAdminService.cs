using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Logging;
using Licenta.Core.Security;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Users;

internal sealed class UserAdminService : IUserAdminService
{
    private readonly IUserAdminRepository _repository;
    private readonly IAuthRepository _authRepository;
    private readonly IPasswordHasher _hasher;
    private readonly SessionContext _session;
    private readonly ILogger<UserAdminService> _logger;

    public UserAdminService(
        IUserAdminRepository repository,
        IAuthRepository authRepository,
        IPasswordHasher hasher,
        SessionContext session,
        ILogger<UserAdminService> logger)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _authRepository = authRepository ?? throw new ArgumentNullException(nameof(authRepository));
        _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<UserListResult> ListAsync(CancellationToken cancellationToken = default)
    {
        if (CopyAdminSession(nameof(ListAsync)) is not { } current)
        {
            return new UserListResult(false, []);
        }

        try
        {
            var record = await _repository.ListUsersAsync(current.Token, cancellationToken).ConfigureAwait(false);
            if (record.Status != ListUsersDbStatus.Ok)
            {
                _logger.UserAdminNotAuthorized(nameof(ListAsync), current.User.UserId);
                return new UserListResult(false, []);
            }

            var users = new UserSummary[record.Users.Count];
            for (var i = 0; i < users.Length; i++)
            {
                var row = record.Users[i];
                users[i] = new UserSummary(
                    row.UserId,
                    row.Username,
                    row.Role,
                    row.IsActive,
                    row.CreatedAtUtc,
                    row.LastLoginAtUtc,
                    row.PausedSeconds is > 0 and var seconds ? TimeSpan.FromSeconds(seconds) : null);
            }

            return new UserListResult(true, users);
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public async Task<UserAdminStatus> SetActiveAsync(int userId, bool isActive, CancellationToken cancellationToken = default)
    {
        if (CopyAdminSession(nameof(SetActiveAsync)) is not { } current)
        {
            return UserAdminStatus.NotAuthorized;
        }

        try
        {
            if (userId == current.User.UserId)
            {
                return UserAdminStatus.OwnAccount;
            }

            var status = await _repository.SetUserActiveAsync(current.Token, userId, isActive, cancellationToken).ConfigureAwait(false);
            switch (status)
            {
                case SetUserActiveDbStatus.Done:
                    _logger.UserActiveChanged(userId, isActive, current.User.UserId);
                    return UserAdminStatus.Done;
                case SetUserActiveDbStatus.Unauthorized:
                    _logger.UserAdminNotAuthorized(nameof(SetActiveAsync), current.User.UserId);
                    return UserAdminStatus.NotAuthorized;
                case SetUserActiveDbStatus.NotFound:
                    return UserAdminStatus.NotFound;
                case SetUserActiveDbStatus.OwnAccount:
                    return UserAdminStatus.OwnAccount;
                default:
                    // This client never sends input the procedure can call invalid.
                    throw ContractViolation("app.usp_Users_SetActive");
            }
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public async Task<UserAdminStatus> ResetPasswordAsync(int userId, string username, string newPassword, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(username);
        ArgumentNullException.ThrowIfNull(newPassword);

        if (CopyAdminSession(nameof(ResetPasswordAsync)) is not { } current)
        {
            return UserAdminStatus.NotAuthorized;
        }

        try
        {
            if (userId == current.User.UserId)
            {
                return UserAdminStatus.OwnAccount;
            }

            if (!PasswordRules.IsValid(newPassword, username))
            {
                return UserAdminStatus.InvalidPassword;
            }

            var state = await _authRepository.GetAppStateAsync(cancellationToken).ConfigureAwait(false);
            var salt = _hasher.GenerateSalt(state.BcryptWorkFactor);
            var proof = await _hasher.ComputeProofAsync(newPassword, salt, cancellationToken).ConfigureAwait(false);
            var status = await _repository.ResetPasswordAsync(current.Token, userId, salt, proof, cancellationToken).ConfigureAwait(false);

            switch (status)
            {
                case ResetPasswordDbStatus.Done:
                    _logger.UserPasswordReset(userId, current.User.UserId);
                    return UserAdminStatus.Done;
                case ResetPasswordDbStatus.Unauthorized:
                    _logger.UserAdminNotAuthorized(nameof(ResetPasswordAsync), current.User.UserId);
                    return UserAdminStatus.NotAuthorized;
                case ResetPasswordDbStatus.NotFound:
                    return UserAdminStatus.NotFound;
                case ResetPasswordDbStatus.OwnAccount:
                    return UserAdminStatus.OwnAccount;
                default:
                    _logger.ServerRejectedValidatedInput(nameof(ResetPasswordAsync));
                    return UserAdminStatus.InvalidPassword;
            }
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    public async Task<UserAdminStatus> UnlockAsync(int userId, CancellationToken cancellationToken = default)
    {
        if (CopyAdminSession(nameof(UnlockAsync)) is not { } current)
        {
            return UserAdminStatus.NotAuthorized;
        }

        try
        {
            // The attempt limit of an account cannot be cleared with that account's own session
            // (docs/auth.md): the database refuses it too.
            if (userId == current.User.UserId)
            {
                return UserAdminStatus.OwnAccount;
            }

            var status = await _repository.UnlockUserAsync(current.Token, userId, cancellationToken).ConfigureAwait(false);
            switch (status)
            {
                case UnlockUserDbStatus.Done:
                    _logger.UserUnlocked(userId, current.User.UserId);
                    return UserAdminStatus.Done;
                case UnlockUserDbStatus.Unauthorized:
                    _logger.UserAdminNotAuthorized(nameof(UnlockAsync), current.User.UserId);
                    return UserAdminStatus.NotAuthorized;
                case UnlockUserDbStatus.OwnAccount:
                    return UserAdminStatus.OwnAccount;
                default:
                    return UserAdminStatus.NotFound;
            }
        }
        finally
        {
            SessionContext.Zero(current.Token);
        }
    }

    /// <summary>
    /// Fast local answer; every stored procedure checks the role again from the session.
    /// The caller owns the returned token copy and must zero it.
    /// </summary>
    private (AuthenticatedUser User, byte[] Token)? CopyAdminSession(string operation)
    {
        var session = _session.CopySession();
        if (session is { } current && current.User.Role == Role.Admin)
        {
            return current;
        }

        SessionContext.Zero(session?.Token);
        _logger.UserAdminNotAuthorized(operation, session?.User.UserId);
        return null;
    }

    private static DataAccessException ContractViolation(string procedure) => new(
        $"Database call {procedure} returned a result that does not match the contract.",
        new InvalidDataException("Unexpected status."));
}
