using System.Security.Cryptography;
using Licenta.Core.Security;

namespace Licenta.Services;

/// <summary>
/// Windows data protection (DPAPI) for the current Windows account: what is protected here can
/// be read back only by the same account on the same computer, and the system keeps the key.
/// </summary>
public sealed class DpapiSecretProtector : ISecretProtector
{
    // Not a secret: it only keeps a blob protected for something else from being accepted here.
    private static readonly byte[] Purpose = "Licenta.Station.Secrets.v1"u8.ToArray();

    public byte[] Protect(ReadOnlySpan<byte> plain)
    {
        var copy = plain.ToArray();
        try
        {
            return ProtectedData.Protect(copy, Purpose, DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(copy);
        }
    }

    public byte[]? Unprotect(ReadOnlySpan<byte> blob)
    {
        if (blob.IsEmpty)
        {
            return null;
        }

        try
        {
            return ProtectedData.Unprotect(blob.ToArray(), Purpose, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException)
        {
            // Not ours, changed, or protected for another account or computer.
            return null;
        }
    }
}
