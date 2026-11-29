namespace Licenta.Core.Security;

/// <summary>
/// Computes the BCrypt values exchanged with the database (docs/auth.md): a salt for a new
/// password and the 60-character proof for a password and salt.
/// </summary>
internal interface IPasswordHasher
{
    /// <summary>Generates a new <c>$2a$</c> salt with the given cost. Cheap; safe on any thread.</summary>
    string GenerateSalt(int workFactor);

    /// <summary>
    /// Computes the proof for <paramref name="password"/> and <paramref name="salt"/>. The work
    /// runs on a thread-pool thread, never on the caller's thread.
    /// </summary>
    Task<string> ComputeProofAsync(string password, string salt, CancellationToken cancellationToken);
}
