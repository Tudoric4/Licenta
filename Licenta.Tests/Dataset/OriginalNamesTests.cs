using Licenta.Core.Dataset;

namespace Licenta.Tests.Dataset;

public sealed class OriginalNamesTests
{
    private static void AssertAcceptable(string result)
    {
        // What the database and DatasetRules accept: 1 to 150 characters, no control characters.
        Assert.Equal(result, DatasetRules.NormalizeName(result, DatasetRules.OriginalNameMaxLength));
    }

    [Theory]
    [InlineData("photo.jpg", "photo.jpg")]
    [InlineData(@"C:\Users\me\photos\photo.jpg", "photo.jpg")]
    [InlineData("/home/me/photos/photo.jpg", "photo.jpg")]
    [InlineData(@"C:\mixed/separators\of/both kinds.png", "both kinds.png")]
    [InlineData(@"\\server\share\scan 1.bmp", "scan 1.bmp")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData(@"..\..\windows\system32\config.sys", "config.sys")]
    [InlineData("lot-7_part.final.webp", "lot-7_part.final.webp")]
    public void Only_the_file_name_without_its_folder_is_kept(string input, string expected)
    {
        Assert.Equal(expected, OriginalNames.Sanitize(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/")]
    [InlineData(@"\")]
    [InlineData("folder/")]
    [InlineData(@"C:\folder\")]
    [InlineData("   ")]
    [InlineData("\0\0")]
    [InlineData("\u202E\u202E")]
    public void A_name_with_nothing_left_becomes_the_fallback(string? input)
    {
        Assert.Equal("image", OriginalNames.Sanitize(input));
    }

    [Fact]
    public void Control_characters_are_removed()
    {
        Assert.Equal("ab.jpg", OriginalNames.Sanitize("a\0b\r\n.jpg"));
        Assert.Equal("ab", OriginalNames.Sanitize("a\u001Bb\u007F"));
        Assert.Equal("ab", OriginalNames.Sanitize("a\u0085b"));
    }

    [Theory]
    [InlineData("\u202E")] // right-to-left override
    [InlineData("\u202D")] // left-to-right override
    [InlineData("\u202A")]
    [InlineData("\u202B")]
    [InlineData("\u202C")]
    [InlineData("\u2066")] // isolates
    [InlineData("\u2067")]
    [InlineData("\u2068")]
    [InlineData("\u2069")]
    [InlineData("\u200E")] // marks
    [InlineData("\u200F")]
    [InlineData("\u061C")]
    public void Text_direction_marks_are_removed(string mark)
    {
        Assert.Equal("invoicegpj.exe", OriginalNames.Sanitize("invoice" + mark + "gpj.exe"));
    }

    [Fact]
    public void The_classic_extension_spoof_loses_its_reordering_mark()
    {
        // "photo\u202Egpj.exe" is displayed as "photoexe.jpg"; without the mark it reads as what it is.
        var result = OriginalNames.Sanitize("photo\u202Egpj.exe");

        Assert.Equal("photogpj.exe", result);
        Assert.DoesNotContain('\u202E', result);
    }

    [Fact]
    public void Surrogates_are_removed_whole_and_never_left_half()
    {
        var result = OriginalNames.Sanitize("a\uD83D\uDE00b\uD800c\uDC00d");

        Assert.Equal("abcd", result);
        AssertAcceptable(result);
    }

    [Fact]
    public void Runs_of_whitespace_collapse_to_one_space_and_the_ends_are_trimmed()
    {
        Assert.Equal("a b c", OriginalNames.Sanitize("  a   b\t\t c  "));
        Assert.Equal("a b", OriginalNames.Sanitize("a\u00A0\u2003 b"));
        Assert.Equal("a.jpg", OriginalNames.Sanitize("   a.jpg   "));
    }

    [Fact]
    public void Non_ascii_letters_are_kept()
    {
        Assert.Equal("placă_față.jpg", OriginalNames.Sanitize(@"D:\poze\placă_față.jpg"));
        Assert.Equal("製品.png", OriginalNames.Sanitize("製品.png"));
    }

    [Fact]
    public void An_over_long_name_is_cut_to_150_characters()
    {
        var result = OriginalNames.Sanitize(new string('x', 400) + ".jpg");

        Assert.Equal(DatasetRules.OriginalNameMaxLength, result.Length);
        AssertAcceptable(result);
    }

    [Fact]
    public void An_over_long_name_cut_in_the_middle_of_whitespace_is_still_valid()
    {
        // Cut exactly after a space: the trailing space must go, leaving a shorter valid name.
        var input = new string('x', 149) + " " + new string('y', 50);

        var result = OriginalNames.Sanitize(input);

        Assert.Equal(new string('x', 149), result);
        AssertAcceptable(result);
    }

    [Fact]
    public void A_name_made_only_of_removed_characters_before_the_limit_does_not_lose_the_rest()
    {
        // 300 control characters first: they must not use up the 150 character budget.
        var result = OriginalNames.Sanitize(new string('\u0001', 300) + "name.jpg");

        Assert.Equal("name.jpg", result);
    }

    [Fact]
    public void The_result_always_satisfies_the_database_rules_for_hostile_input()
    {
        var random = new Random(42);
        var alphabet = new[]
        {
            'a', 'Z', '0', ' ', '\t', '\n', '\0', '/', '\\', '.', ':', '\u202E', '\u200F', '\uD800', '\uDC00', '\u0085',
            '\u00A0', '\u2028', '\u2029', 'ș', '製', '\uFFFF', '\u200B', '\uFEFF',
        };

        for (var i = 0; i < 2000; i++)
        {
            var length = random.Next(0, 400);
            var chars = new char[length];
            for (var j = 0; j < length; j++)
            {
                chars[j] = alphabet[random.Next(alphabet.Length)];
            }

            var result = OriginalNames.Sanitize(new string(chars));

            AssertAcceptable(result);
            Assert.DoesNotContain('/', result);
            Assert.DoesNotContain('\\', result);
        }
    }

    [Fact]
    public void Line_and_paragraph_separators_never_survive()
    {
        // U+2028 and U+2029 are separators, not control characters: they count as whitespace.
        var result = OriginalNames.Sanitize("a\u2028b\u2029c");

        Assert.Equal("a b c", result);
    }
}
