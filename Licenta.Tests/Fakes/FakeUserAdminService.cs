using Licenta.Core.Auth;
using Licenta.Core.Users;

namespace Licenta.Tests.Fakes;

/// <summary>Scripted <see cref="IUserAdminService"/>.</summary>
internal sealed class FakeUserAdminService : IUserAdminService
{
    public UserListResult ListResult { get; set; } = new(true, []);

    public UserAdminStatus SetActiveResult { get; set; } = UserAdminStatus.Done;

    public UserAdminStatus ResetResult { get; set; } = UserAdminStatus.Done;

    public UserAdminStatus UnlockResult { get; set; } = UserAdminStatus.Done;

    public Exception? Exception { get; set; }

    /// <summary>When set, every call waits for it before returning.</summary>
    public TaskCompletionSource? Gate { get; set; }

    public int ListCount { get; private set; }

    public List<(int UserId, bool IsActive)> SetActiveCalls { get; } = [];

    public List<(int UserId, string Username, string Password)> ResetCalls { get; } = [];

    public List<int> UnlockCalls { get; } = [];

    public static UserSummary Summary(
        int id,
        string name,
        Role role = Role.Operator,
        bool isActive = true,
        TimeSpan? pausedFor = null,
        DateTime? lastLoginUtc = null) =>
        new(id, name, role, isActive, new DateTime(2026, 1, 15, 10, 30, 0, DateTimeKind.Utc), lastLoginUtc, pausedFor);

    public async Task<UserListResult> ListAsync(CancellationToken cancellationToken = default)
    {
        ListCount++;
        await WaitForGateAsync();
        return Exception is null ? ListResult : throw Exception;
    }

    public async Task<UserAdminStatus> SetActiveAsync(int userId, bool isActive, CancellationToken cancellationToken = default)
    {
        SetActiveCalls.Add((userId, isActive));
        await WaitForGateAsync();
        return Exception is null ? SetActiveResult : throw Exception;
    }

    public async Task<UserAdminStatus> ResetPasswordAsync(int userId, string username, string newPassword, CancellationToken cancellationToken = default)
    {
        ResetCalls.Add((userId, username, newPassword));
        await WaitForGateAsync();
        return Exception is null ? ResetResult : throw Exception;
    }

    public async Task<UserAdminStatus> UnlockAsync(int userId, CancellationToken cancellationToken = default)
    {
        UnlockCalls.Add(userId);
        await WaitForGateAsync();
        return Exception is null ? UnlockResult : throw Exception;
    }

    private async Task WaitForGateAsync()
    {
        if (Gate is { } gate)
        {
            await gate.Task;
        }
    }
}
