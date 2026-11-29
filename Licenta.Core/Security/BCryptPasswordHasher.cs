using BCrypt.Net;

namespace Licenta.Core.Security;

/// <summary>
/// BCrypt.Net-Next in "enhanced entropy" mode: the password is pre-hashed with SHA-384, so
/// passwords longer than BCrypt's 72-byte limit are not truncated. Only costs in
/// <see cref="BcryptCost.Min"/>–<see cref="BcryptCost.Max"/> ever reach BCrypt.
/// </summary>
internal sealed class BCryptPasswordHasher : IPasswordHasher
{
    public const int SaltLength = 29;
    public const int ProofLength = 60;

    public string GenerateSalt(int workFactor)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(workFactor, BcryptCost.Min);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(workFactor, BcryptCost.Max);

        // 'a' is the library default; stated explicitly because the database accepts $2a$, $2b$, $2y$.
        return BCrypt.Net.BCrypt.GenerateSalt(workFactor, 'a');
    }

    public Task<string> ComputeProofAsync(string password, string salt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(salt);

        // Checked on the caller's thread, before any work is scheduled: a hostile cost must
        // never start an uninterruptible computation.
        if (salt.Length != SaltLength || !BcryptCost.TryGetAllowedCost(salt, out _))
        {
            throw new ArgumentException("The salt does not have the expected format or cost.", nameof(salt));
        }

        // BCrypt is CPU-bound for hundreds of milliseconds at cost 12; never run it on the caller
        // (a WPF UI thread). The token only prevents the start: BCrypt itself is not interruptible.
        return Task.Run(() => ComputeProof(password, salt), cancellationToken);
    }

    private static string ComputeProof(string password, string salt)
    {
        var proof = BCrypt.Net.BCrypt.HashPassword(password, salt, enhancedEntropy: true, HashType.SHA384);

        if (proof.Length != ProofLength || !proof.StartsWith(salt, StringComparison.Ordinal))
        {
            // Never include the proof itself in the message.
            throw new InvalidOperationException("BCrypt returned a value of unexpected shape.");
        }

        return proof;
    }
}
