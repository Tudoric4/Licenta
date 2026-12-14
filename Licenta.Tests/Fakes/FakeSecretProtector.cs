using Licenta.Core.Security;

namespace Licenta.Tests.Fakes;

/// <summary>
/// A reversible stand-in for DPAPI: a marker and every byte flipped, so what is stored is never
/// the plain text and anything not produced here is refused. Not encryption.
/// </summary>
internal sealed class FakeSecretProtector : ISecretProtector
{
    private static readonly byte[] Marker = [0xC5, 0x17, 0x9A, 0x02];

    /// <summary>Another marker: what one "account" protected, the other cannot read.</summary>
    public byte Account { get; set; }

    public bool FailProtect { get; set; }

    public int Protected { get; private set; }

    /// <summary>Runs at the start of each <see cref="Protect"/> call.</summary>
    public Action? BeforeProtect { get; set; }

    public byte[] Protect(ReadOnlySpan<byte> plain)
    {
        BeforeProtect?.Invoke();
        if (FailProtect)
        {
            throw new System.Security.Cryptography.CryptographicException("refused");
        }

        Protected++;
        var blob = new byte[Marker.Length + 1 + plain.Length];
        Marker.CopyTo(blob, 0);
        blob[Marker.Length] = Account;
        for (var i = 0; i < plain.Length; i++)
        {
            blob[Marker.Length + 1 + i] = (byte)(plain[i] ^ 0xFF);
        }

        return blob;
    }

    public byte[]? Unprotect(ReadOnlySpan<byte> blob)
    {
        if (blob.Length < Marker.Length + 1 || !blob[..Marker.Length].SequenceEqual(Marker) || blob[Marker.Length] != Account)
        {
            return null;
        }

        var plain = new byte[blob.Length - Marker.Length - 1];
        for (var i = 0; i < plain.Length; i++)
        {
            plain[i] = (byte)(blob[Marker.Length + 1 + i] ^ 0xFF);
        }

        return plain;
    }
}
