using System.Collections.Concurrent;
using Licenta.Core.Auth;
using Licenta.Core.Data;

namespace Licenta.Tests.Integration;

/// <summary>
/// Decorates the real repository and records every proof the client sent and every session
/// token it sent or received (as hex, copied before the session zeroes the arrays).
/// </summary>
internal sealed class CapturingAuthRepository(IAuthRepository inner) : IAuthRepository
{
    public ConcurrentBag<string> Proofs { get; } = [];

    public ConcurrentBag<string> TokensHex { get; } = [];

    public Task<AppStateRecord> GetAppStateAsync(CancellationToken cancellationToken) => inner.GetAppStateAsync(cancellationToken);

    public Task<BeginLoginRecord> BeginLoginAsync(string username, CancellationToken cancellationToken) => inner.BeginLoginAsync(username, cancellationToken);

    public async Task<CompleteLoginRecord> CompleteLoginAsync(Guid attemptId, string proof, string? machine, CancellationToken cancellationToken)
    {
        Proofs.Add(proof);
        var result = await inner.CompleteLoginAsync(attemptId, proof, machine, cancellationToken);
        if (result.SessionToken is { } token)
        {
            TokensHex.Add(Convert.ToHexString(token));
        }

        return result;
    }

    public Task LogoutAsync(byte[] sessionToken, CancellationToken cancellationToken)
    {
        TokensHex.Add(Convert.ToHexString(sessionToken));
        return inner.LogoutAsync(sessionToken, cancellationToken);
    }

    public Task<SessionRecord?> GetSessionAsync(byte[] sessionToken, CancellationToken cancellationToken)
    {
        TokensHex.Add(Convert.ToHexString(sessionToken));
        return inner.GetSessionAsync(sessionToken, cancellationToken);
    }

    public Task<CreateFirstAdminDbStatus> CreateFirstAdminAsync(string username, string salt, string proof, string? machine, CancellationToken cancellationToken)
    {
        Proofs.Add(proof);
        return inner.CreateFirstAdminAsync(username, salt, proof, machine, cancellationToken);
    }

    public Task<CreateUserDbStatus> CreateUserAsync(byte[] sessionToken, string username, Role role, string salt, string proof, CancellationToken cancellationToken)
    {
        TokensHex.Add(Convert.ToHexString(sessionToken));
        Proofs.Add(proof);
        return inner.CreateUserAsync(sessionToken, username, role, salt, proof, cancellationToken);
    }

    public Task<SetOwnPasswordRecord> SetOwnPasswordAsync(byte[] sessionToken, string currentProof, string newSalt, string newProof, CancellationToken cancellationToken)
    {
        TokensHex.Add(Convert.ToHexString(sessionToken));
        Proofs.Add(currentProof);
        Proofs.Add(newProof);
        return inner.SetOwnPasswordAsync(sessionToken, currentProof, newSalt, newProof, cancellationToken);
    }
}
