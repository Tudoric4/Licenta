using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Licenta.Core.Security;

namespace Licenta.Tests.Fakes;

/// <summary>Deterministic, instant stand-in for BCrypt that keeps the 29/60-character shapes.</summary>
internal sealed class FakePasswordHasher : IPasswordHasher
{
    private int _proofCount;

    public int ProofCount => Volatile.Read(ref _proofCount);

    public List<int> SaltWorkFactors { get; } = [];

    public static string SaltFor(int workFactor) =>
        string.Create(CultureInfo.InvariantCulture, $"$2a${workFactor:D2}$") + new string('s', 22);

    public static string ProofFor(string password, string salt)
    {
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(password + "|" + salt)));
        return salt + digest[..31];
    }

    public string GenerateSalt(int workFactor)
    {
        SaltWorkFactors.Add(workFactor);
        return SaltFor(workFactor);
    }

    public Task<string> ComputeProofAsync(string password, string salt, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _proofCount);
        return Task.FromResult(ProofFor(password, salt));
    }
}
