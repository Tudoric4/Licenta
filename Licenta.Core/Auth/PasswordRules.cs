namespace Licenta.Core.Auth;

/// <summary>Outcome of <see cref="PasswordRules.Validate"/>.</summary>
public enum PasswordCheck
{
    Valid,
    TooShort,
    TooLong,

    /// <summary>The password equals the username, ignoring letter case.</summary>
    SameAsUsername,
}

/// <summary>
/// Password rules for new passwords. The database never sees the password, so these rules can
/// only be enforced here (docs/auth.md). Lengths are counted in UTF-16 code units, like
/// <see cref="string.Length"/>. The password is never trimmed.
/// </summary>
public static class PasswordRules
{
    public const int MinLength = 10;
    public const int MaxLength = 128;

    /// <summary>Validates a new password for the given username. Never throws.</summary>
    public static PasswordCheck Validate(string? password, string? username)
    {
        if (password is null || password.Length < MinLength)
        {
            return PasswordCheck.TooShort;
        }

        if (password.Length > MaxLength)
        {
            return PasswordCheck.TooLong;
        }

        if (string.Equals(password, UsernameRules.Normalize(username), StringComparison.OrdinalIgnoreCase))
        {
            return PasswordCheck.SameAsUsername;
        }

        return PasswordCheck.Valid;
    }

    public static bool IsValid(string? password, string? username) => Validate(password, username) == PasswordCheck.Valid;
}
