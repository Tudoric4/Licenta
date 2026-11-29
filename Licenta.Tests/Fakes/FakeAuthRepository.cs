using Licenta.Core.Auth;
using Licenta.Core.Data;

namespace Licenta.Tests.Fakes;

/// <summary>In-memory <see cref="IAuthRepository"/> with scripted answers and recorded calls.</summary>
internal sealed class FakeAuthRepository : IAuthRepository
{
    public AppStateRecord State { get; set; } = new(SchemaVersion: 1, HasUsers: true, BcryptWorkFactor: 12);

    public Exception? GetStateException { get; set; }

    public BeginLoginRecord Begin { get; set; } = new(BeginLoginStatus.Continue, Guid.NewGuid(), FakePasswordHasher.SaltFor(12), null);

    public CompleteLoginRecord Complete { get; set; } = Success(new AuthenticatedUser(1, "Admin.User", Role.Admin));

    public SessionRecord? Session { get; set; }

    public CreateFirstAdminDbStatus FirstAdminStatus { get; set; } = CreateFirstAdminDbStatus.Created;

    public CreateUserDbStatus CreateUserStatus { get; set; } = CreateUserDbStatus.Created;

    public SetOwnPasswordDbStatus SetOwnPasswordStatus { get; set; } = SetOwnPasswordDbStatus.Changed;

    public int? SetOwnPasswordRetryAfterSeconds { get; set; }

    public Exception? SetOwnPasswordException { get; set; }

    public Exception? LogoutException { get; set; }

    public List<string> Calls { get; } = [];

    public List<byte[]> LogoutTokens { get; } = [];

    public string? LastBeginUsername { get; private set; }

    public string? LastCompleteProof { get; private set; }

    public (string CurrentProof, string NewSalt, string NewProof)? LastSetOwnPassword { get; private set; }

    public (string Username, Role Role, string Salt, string Proof)? LastCreateUser { get; private set; }

    public static CompleteLoginRecord Success(AuthenticatedUser user, bool needsRehash = false) =>
        new(CompleteLoginStatus.Succeeded, NewToken(), user, needsRehash, null);

    public static byte[] NewToken()
    {
        var token = new byte[32];
        Random.Shared.NextBytes(token);
        token[0] |= 1; // never all zeros, so "zeroed" is observable
        return token;
    }

    public Task<AppStateRecord> GetAppStateAsync(CancellationToken cancellationToken)
    {
        Record(nameof(GetAppStateAsync));
        return GetStateException is null ? Task.FromResult(State) : Task.FromException<AppStateRecord>(GetStateException);
    }

    public Task<BeginLoginRecord> BeginLoginAsync(string username, CancellationToken cancellationToken)
    {
        Record(nameof(BeginLoginAsync));
        LastBeginUsername = username;
        return Task.FromResult(Begin);
    }

    public Task<CompleteLoginRecord> CompleteLoginAsync(Guid attemptId, string proof, string? machine, CancellationToken cancellationToken)
    {
        Record(nameof(CompleteLoginAsync));
        LastCompleteProof = proof;
        return Task.FromResult(Complete);
    }

    public Task LogoutAsync(byte[] sessionToken, CancellationToken cancellationToken)
    {
        Record(nameof(LogoutAsync));
        LogoutTokens.Add((byte[])sessionToken.Clone());
        return LogoutException is null ? Task.CompletedTask : Task.FromException(LogoutException);
    }

    public Task<SessionRecord?> GetSessionAsync(byte[] sessionToken, CancellationToken cancellationToken)
    {
        Record(nameof(GetSessionAsync));
        return Task.FromResult(Session);
    }

    public Task<CreateFirstAdminDbStatus> CreateFirstAdminAsync(string username, string salt, string proof, string? machine, CancellationToken cancellationToken)
    {
        Record(nameof(CreateFirstAdminAsync));
        return Task.FromResult(FirstAdminStatus);
    }

    public Task<CreateUserDbStatus> CreateUserAsync(byte[] sessionToken, string username, Role role, string salt, string proof, CancellationToken cancellationToken)
    {
        Record(nameof(CreateUserAsync));
        LastCreateUser = (username, role, salt, proof);
        return Task.FromResult(CreateUserStatus);
    }

    public Task<SetOwnPasswordRecord> SetOwnPasswordAsync(byte[] sessionToken, string currentProof, string newSalt, string newProof, CancellationToken cancellationToken)
    {
        Record(nameof(SetOwnPasswordAsync));
        LastSetOwnPassword = (currentProof, newSalt, newProof);
        return SetOwnPasswordException is null
            ? Task.FromResult(new SetOwnPasswordRecord(SetOwnPasswordStatus, SetOwnPasswordRetryAfterSeconds))
            : Task.FromException<SetOwnPasswordRecord>(SetOwnPasswordException);
    }

    private void Record(string call)
    {
        lock (Calls)
        {
            Calls.Add(call);
        }
    }
}
