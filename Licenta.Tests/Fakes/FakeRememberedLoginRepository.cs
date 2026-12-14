using Licenta.Core.Auth;
using Licenta.Core.Data;

namespace Licenta.Tests.Fakes;

/// <summary>In-memory <see cref="IRememberedLoginRepository"/>: the tokens it knows, with scripted failures.</summary>
internal sealed class FakeRememberedLoginRepository : IRememberedLoginRepository
{
    /// <summary>The kept logins the "server" knows, by token, with their user.</summary>
    public Dictionary<string, AuthenticatedUser> Known { get; } = new(StringComparer.Ordinal);

    /// <summary>Who a valid session token belongs to when a login is kept; null: the session is not valid.</summary>
    public AuthenticatedUser? SessionUser { get; set; } = new(1, "admin.user", Role.Admin);

    public Exception? CreateException { get; set; }

    public Exception? ResumeException { get; set; }

    public Exception? ForgetException { get; set; }

    public List<string> Calls { get; } = [];

    public List<byte[]> Forgotten { get; } = [];

    /// <summary>The session tokens handed out by resumes, as returned (the caller may zero them).</summary>
    public List<byte[]> SessionTokens { get; } = [];

    public string? LastMachine { get; private set; }

    /// <summary>Runs inside each create call, before it answers.</summary>
    public Action? OnCreate { get; set; }

    public static string Key(byte[] token) => Convert.ToHexString(token);

    public Task<byte[]?> CreateRememberedLoginAsync(byte[] sessionToken, CancellationToken cancellationToken)
    {
        Calls.Add(nameof(CreateRememberedLoginAsync));
        OnCreate?.Invoke();
        if (CreateException is not null)
        {
            return Task.FromException<byte[]?>(CreateException);
        }

        if (SessionUser is null)
        {
            return Task.FromResult<byte[]?>(null);
        }

        var token = FakeAuthRepository.NewToken();
        Known[Key(token)] = SessionUser;
        return Task.FromResult<byte[]?>(token);
    }

    public Task<ResumedSessionRecord?> ResumeRememberedLoginAsync(byte[] rememberToken, string? machine, CancellationToken cancellationToken)
    {
        Calls.Add(nameof(ResumeRememberedLoginAsync));
        LastMachine = machine;
        if (ResumeException is not null)
        {
            return Task.FromException<ResumedSessionRecord?>(ResumeException);
        }

        if (!Known.TryGetValue(Key(rememberToken), out var user))
        {
            return Task.FromResult<ResumedSessionRecord?>(null);
        }

        var session = FakeAuthRepository.NewToken();
        SessionTokens.Add(session);
        return Task.FromResult<ResumedSessionRecord?>(new ResumedSessionRecord(session, user));
    }

    public Task ForgetRememberedLoginAsync(byte[] rememberToken, CancellationToken cancellationToken)
    {
        Calls.Add(nameof(ForgetRememberedLoginAsync));
        Forgotten.Add(rememberToken.ToArray());
        if (ForgetException is not null)
        {
            return Task.FromException(ForgetException);
        }

        Known.Remove(Key(rememberToken));
        return Task.CompletedTask;
    }
}
