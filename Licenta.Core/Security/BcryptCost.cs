using System.Globalization;

namespace Licenta.Core.Security;

/// <summary>
/// The BCrypt cost range accepted anywhere in Core (docs/auth.md: 10–16). A cost outside it,
/// whether in a salt or in <c>BcryptWorkFactor</c>, is refused before any BCrypt computation:
/// cost 31 would pin a CPU core for days, and BCrypt cannot be interrupted.
/// </summary>
internal static class BcryptCost
{
    public const int Min = 10;
    public const int Max = 16;

    public static bool IsAllowed(int cost) => cost is >= Min and <= Max;

    /// <summary>
    /// Reads the cost of a salt (or proof) of the form <c>$2x$NN$...</c>. Returns false when the
    /// shape is wrong or the cost is outside <see cref="Min"/>–<see cref="Max"/>.
    /// </summary>
    public static bool TryGetAllowedCost(string? saltOrProof, out int cost)
    {
        cost = 0;
        if (saltOrProof is null
            || saltOrProof.Length < 7
            || saltOrProof[0] != '$'
            || saltOrProof[1] != '2'
            || saltOrProof[3] != '$'
            || saltOrProof[6] != '$'
            || !char.IsAsciiDigit(saltOrProof[4])
            || !char.IsAsciiDigit(saltOrProof[5]))
        {
            return false;
        }

        cost = int.Parse(saltOrProof.AsSpan(4, 2), NumberStyles.None, CultureInfo.InvariantCulture);
        return IsAllowed(cost);
    }
}
