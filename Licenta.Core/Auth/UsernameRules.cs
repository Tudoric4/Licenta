namespace Licenta.Core.Auth;

/// <summary>Outcome of <see cref="UsernameRules.Validate"/>.</summary>
public enum UsernameCheck
{
    Valid,
    TooShort,
    TooLong,

    /// <summary>Contains a character outside <c>A-Z a-z 0-9 . _ -</c>.</summary>
    InvalidCharacters,
}

/// <summary>
/// Client-side username rules. They mirror the checks in the stored procedures (docs/auth.md),
/// so a name that passes here is accepted by the database and vice versa.
/// </summary>
public static class UsernameRules
{
    public const int MinLength = 3;
    public const int MaxLength = 50;

    /// <summary>
    /// Removes leading and trailing spaces. Only the space character is removed, exactly like
    /// <c>TRIM</c> in the stored procedures; other whitespace is left in place and then
    /// rejected by <see cref="Validate"/>.
    /// </summary>
    public static string Normalize(string? username) => (username ?? string.Empty).Trim(' ');

    /// <summary>Validates the normalized form of <paramref name="username"/>. Never throws.</summary>
    public static UsernameCheck Validate(string? username)
    {
        var name = Normalize(username);

        if (name.Length < MinLength)
        {
            return UsernameCheck.TooShort;
        }

        if (name.Length > MaxLength)
        {
            return UsernameCheck.TooLong;
        }

        foreach (var c in name)
        {
            if (!IsAllowed(c))
            {
                return UsernameCheck.InvalidCharacters;
            }
        }

        return UsernameCheck.Valid;
    }

    public static bool IsValid(string? username) => Validate(username) == UsernameCheck.Valid;

    // ASCII only on purpose: char.IsLetter would accept letters with diacritics and other scripts.
    private static bool IsAllowed(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-';
}
