namespace Licenta.Core.Auth;

/// <summary>Outcome of <see cref="PasswordRules.Validate"/>.</summary>
public enum PasswordCheck
{
    Valid,

    /// <summary>The password is empty.</summary>
    TooShort,
    TooLong,
}

/// <summary>
/// Rules for new passwords: the user chooses any password that is not empty, up to
/// <see cref="MaxLength"/> characters (a request of the user, 2026-12-14; docs/auth.md). The upper
/// bound only keeps the input of BCrypt bounded. The database never sees the password, so these
/// rules can only be enforced here. Lengths are counted in UTF-16 code units, like
/// <see cref="string.Length"/>. The password is never trimmed.
/// </summary>
public static class PasswordRules
{
    public const int MinLength = 1;
    public const int MaxLength = 128;

    /// <summary>Validates a new password. Never throws.</summary>
    public static PasswordCheck Validate(string? password)
    {
        if (password is null || password.Length < MinLength)
        {
            return PasswordCheck.TooShort;
        }

        return password.Length > MaxLength ? PasswordCheck.TooLong : PasswordCheck.Valid;
    }

    public static bool IsValid(string? password) => Validate(password) == PasswordCheck.Valid;
}
