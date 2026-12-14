namespace Licenta.Core.Security;

/// <summary>
/// Encrypts small secrets the application keeps on this computer, so that only the Windows
/// account that stored them can read them back. Implemented by the Windows application (DPAPI).
/// </summary>
public interface ISecretProtector
{
    /// <summary>The protected form of <paramref name="plain"/>. Throws <see cref="System.Security.Cryptography.CryptographicException"/> when the system refuses.</summary>
    byte[] Protect(ReadOnlySpan<byte> plain);

    /// <summary>
    /// What was protected, or null when <paramref name="blob"/> was not produced by
    /// <see cref="Protect"/> for this account on this computer (or was changed since). Never throws
    /// for bad input.
    /// </summary>
    byte[]? Unprotect(ReadOnlySpan<byte> blob);
}
