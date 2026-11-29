using Licenta.Core.Data;

namespace Licenta.Tests.Fakes;

/// <summary>In-memory <see cref="IUserAdminRepository"/> with scripted answers and recorded calls.</summary>
internal sealed class FakeUserAdminRepository : IUserAdminRepository
{
    public UserListRecord ListResult { get; set; } = new(ListUsersDbStatus.Ok, []);

    public SetUserActiveDbStatus SetActiveStatus { get; set; } = SetUserActiveDbStatus.Done;

    public ResetPasswordDbStatus ResetStatus { get; set; } = ResetPasswordDbStatus.Done;

    public UnlockUserDbStatus UnlockStatus { get; set; } = UnlockUserDbStatus.Done;

    /// <summary>Thrown by every call when set.</summary>
    public Exception? Exception { get; set; }

    public List<string> Calls { get; } = [];

    /// <summary>The token arrays exactly as received (not copies), so a test can check they were zeroed afterwards.</summary>
    public List<byte[]> ReceivedTokens { get; } = [];

    public (int UserId, bool IsActive)? LastSetActive { get; private set; }

    public (int UserId, string Salt, string Proof)? LastReset { get; private set; }

    public int? LastUnlockUserId { get; private set; }

    public Task<UserListRecord> ListUsersAsync(byte[] sessionToken, CancellationToken cancellationToken)
    {
        Record(nameof(ListUsersAsync), sessionToken);
        return Exception is null ? Task.FromResult(ListResult) : Task.FromException<UserListRecord>(Exception);
    }

    public Task<SetUserActiveDbStatus> SetUserActiveAsync(byte[] sessionToken, int userId, bool isActive, CancellationToken cancellationToken)
    {
        Record(nameof(SetUserActiveAsync), sessionToken);
        LastSetActive = (userId, isActive);
        return Exception is null ? Task.FromResult(SetActiveStatus) : Task.FromException<SetUserActiveDbStatus>(Exception);
    }

    public Task<ResetPasswordDbStatus> ResetPasswordAsync(byte[] sessionToken, int userId, string salt, string proof, CancellationToken cancellationToken)
    {
        Record(nameof(ResetPasswordAsync), sessionToken);
        LastReset = (userId, salt, proof);
        return Exception is null ? Task.FromResult(ResetStatus) : Task.FromException<ResetPasswordDbStatus>(Exception);
    }

    public Task<UnlockUserDbStatus> UnlockUserAsync(byte[] sessionToken, int userId, CancellationToken cancellationToken)
    {
        Record(nameof(UnlockUserAsync), sessionToken);
        LastUnlockUserId = userId;
        return Exception is null ? Task.FromResult(UnlockStatus) : Task.FromException<UnlockUserDbStatus>(Exception);
    }

    private void Record(string call, byte[] token)
    {
        Calls.Add(call);
        ReceivedTokens.Add(token);
    }
}
