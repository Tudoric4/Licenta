using Licenta.Core.Auth;

namespace Licenta.Tests.Fakes;

/// <summary>Scripted <see cref="IAuthService"/>: results, exceptions, recorded calls and an optional gate.</summary>
internal sealed class FakeAuthService : IAuthService
{
    public static readonly AuthenticatedUser DefaultUser = new(1, "Admin.User", Role.Admin);

    public LoginResult LoginResult { get; set; } = new(LoginStatus.Success, DefaultUser, null);

    public SessionCheck CheckResult { get; set; } = SessionCheck.Valid;

    public CreateUserStatus CreateFirstAdminResult { get; set; } = CreateUserStatus.Created;

    public CreateUserStatus CreateUserResult { get; set; } = CreateUserStatus.Created;

    public ChangePasswordStatus ChangePasswordResult { get; set; } = ChangePasswordStatus.Changed;

    public Exception? LoginException { get; set; }

    public Exception? LogoutException { get; set; }

    public Exception? CheckSessionException { get; set; }

    public Exception? CreateException { get; set; }

    public Exception? ChangePasswordException { get; set; }

    /// <summary>When set, every call waits for it before returning, so a test can observe the in-flight state.</summary>
    public TaskCompletionSource? Gate { get; set; }

    /// <summary>Runs inside <see cref="LoginAsync"/> before it returns (for example to dispose the view scope).</summary>
    public Action? OnLogin { get; set; }

    public List<(string Username, string Password)> LoginCalls { get; } = [];

    public List<CancellationToken> LogoutTokens { get; } = [];

    public int LogoutCount => LogoutTokens.Count;

    public int CheckSessionCount { get; private set; }

    public List<(string Username, string Password)> CreateFirstAdminCalls { get; } = [];

    public List<(string Username, string Password, Role Role)> CreateUserCalls { get; } = [];

    public List<(string Current, string New)> ChangePasswordCalls { get; } = [];

    public async Task<LoginResult> LoginAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        LoginCalls.Add((username, password));
        await WaitForGateAsync();
        OnLogin?.Invoke();
        return LoginException is null ? LoginResult : throw LoginException;
    }

    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        LogoutTokens.Add(cancellationToken);
        await WaitForGateAsync();
        if (LogoutException is not null)
        {
            throw LogoutException;
        }
    }

    public async Task<SessionCheck> CheckSessionAsync(CancellationToken cancellationToken = default)
    {
        CheckSessionCount++;
        await WaitForGateAsync();
        return CheckSessionException is null ? CheckResult : throw CheckSessionException;
    }

    public async Task<CreateUserStatus> CreateFirstAdminAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        CreateFirstAdminCalls.Add((username, password));
        await WaitForGateAsync();
        return CreateException is null ? CreateFirstAdminResult : throw CreateException;
    }

    public async Task<CreateUserStatus> CreateUserAsync(string username, string password, Role role, CancellationToken cancellationToken = default)
    {
        CreateUserCalls.Add((username, password, role));
        await WaitForGateAsync();
        return CreateException is null ? CreateUserResult : throw CreateException;
    }

    public async Task<ChangePasswordStatus> ChangeOwnPasswordAsync(string currentPassword, string newPassword, CancellationToken cancellationToken = default)
    {
        ChangePasswordCalls.Add((currentPassword, newPassword));
        await WaitForGateAsync();
        return ChangePasswordException is null ? ChangePasswordResult : throw ChangePasswordException;
    }

    private async Task WaitForGateAsync()
    {
        if (Gate is { } gate)
        {
            await gate.Task;
        }
    }
}
