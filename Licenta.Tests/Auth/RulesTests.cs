using Licenta.Core.Auth;

namespace Licenta.Tests.Auth;

public sealed class UsernameRulesTests
{
    [Theory]
    [InlineData("abc")]
    [InlineData("Admin")]
    [InlineData("john.doe_01-x")]
    [InlineData("  padded  ")]
    [InlineData("A.B")]
    public void Accepts_valid_names(string name) => Assert.Equal(UsernameCheck.Valid, UsernameRules.Validate(name));

    [Fact]
    public void Boundary_lengths()
    {
        Assert.Equal(UsernameCheck.TooShort, UsernameRules.Validate(new string('a', 2)));
        Assert.Equal(UsernameCheck.Valid, UsernameRules.Validate(new string('a', 3)));
        Assert.Equal(UsernameCheck.Valid, UsernameRules.Validate(new string('a', 50)));
        Assert.Equal(UsernameCheck.TooLong, UsernameRules.Validate(new string('a', 51)));
    }

    [Fact]
    public void Length_is_measured_after_trimming_spaces()
    {
        Assert.Equal(UsernameCheck.TooShort, UsernameRules.Validate("  ab  "));
        Assert.Equal(UsernameCheck.Valid, UsernameRules.Validate(" " + new string('a', 50) + " "));
        Assert.Equal("ab c", UsernameRules.Normalize("  ab c "));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_is_too_short(string? name) => Assert.Equal(UsernameCheck.TooShort, UsernameRules.Validate(name));

    [Theory]
    [InlineData("ștefan")]       // Romanian letter with comma below
    [InlineData("josé")]   // combining accent
    [InlineData("josé")]
    [InlineData("иван")]         // Cyrillic
    [InlineData("ａｂｃ")]       // full-width Latin
    [InlineData("١٢٣")]          // Arabic-Indic digits (char.IsDigit would accept them)
    [InlineData("john doe")]
    [InlineData("john\tdoe")]
    [InlineData("\tjohn")]       // only spaces are trimmed, like TRIM in SQL
    [InlineData("john@doe")]
    [InlineData("john'doe")]
    [InlineData("a;DROP")]
    [InlineData("abc\0")]
    public void Rejects_characters_outside_ascii_set(string name) =>
        Assert.Equal(UsernameCheck.InvalidCharacters, UsernameRules.Validate(name));
}

public sealed class PasswordRulesTests
{
    [Fact]
    public void Boundary_lengths()
    {
        Assert.Equal(PasswordCheck.TooShort, PasswordRules.Validate(string.Empty));
        Assert.Equal(PasswordCheck.Valid, PasswordRules.Validate("p"));
        Assert.Equal(PasswordCheck.Valid, PasswordRules.Validate(new string('p', 128)));
        Assert.Equal(PasswordCheck.TooLong, PasswordRules.Validate(new string('p', 129)));
    }

    [Fact]
    public void Null_is_too_short() => Assert.Equal(PasswordCheck.TooShort, PasswordRules.Validate(null));

    [Theory]
    [InlineData("1")]
    [InlineData("abc")]
    [InlineData("operator01")]
    [InlineData(" ")]
    public void Any_non_empty_password_is_allowed(string password) =>
        Assert.Equal(PasswordCheck.Valid, PasswordRules.Validate(password));

    [Fact]
    public void Non_ascii_passwords_are_allowed_and_not_trimmed()
    {
        Assert.Equal(PasswordCheck.Valid, PasswordRules.Validate("parolă-ștearsă"));

        // Leading spaces count: passwords are not trimmed.
        Assert.Equal(PasswordCheck.Valid, PasswordRules.Validate("  ab"));
    }
}
