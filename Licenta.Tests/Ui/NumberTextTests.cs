using Licenta.Core.Ui;

namespace Licenta.Tests.Ui;

public sealed class NumberTextTests
{
    [Theory]
    [InlineData("99.5", 99.5)]
    [InlineData("99,5", 99.5)]
    [InlineData(" 12 ", 12d)]
    [InlineData("0", 0d)]
    [InlineData("-3,25", -3.25)]
    [InlineData("+7.", 7d)]
    [InlineData(".5", 0.5)]
    [InlineData(",5", 0.5)]
    public void A_number_is_read_with_a_decimal_point_or_a_decimal_comma(string text, double expected)
    {
        Assert.Equal(expected, NumberText.ParseDouble(text));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("12a")]
    [InlineData("1 2")]
    [InlineData("1.234,5")]
    [InlineData("1,234.5")]
    [InlineData("1..2")]
    [InlineData("--1")]
    [InlineData("1-")]
    [InlineData("1e3")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("∞")]
    [InlineData("١٢")]
    [InlineData("-")]
    [InlineData(".")]
    [InlineData("123456789012345678901234567890123")]
    public void What_is_not_one_plain_number_is_refused(string? text)
    {
        Assert.Null(NumberText.ParseDouble(text));
        Assert.Null(NumberText.ParseInt(text));
    }

    [Theory]
    [InlineData("100", 100)]
    [InlineData(" 30 ", 30)]
    [InlineData("-5", -5)]
    [InlineData("+5", 5)]
    public void A_whole_number_is_read(string text, int expected)
    {
        Assert.Equal(expected, NumberText.ParseInt(text));
    }

    [Theory]
    [InlineData("99.5")]
    [InlineData("99,5")]
    [InlineData("1.0")]
    [InlineData("99999999999")]
    public void A_whole_number_field_refuses_fractions_and_numbers_too_large(string text)
    {
        Assert.Null(NumberText.ParseInt(text));
    }

    [Fact]
    public void Numbers_are_shown_with_a_decimal_point_whatever_the_culture_of_the_thread()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("ro-RO");

            Assert.Equal("99.5", NumberText.Format(99.5));
            Assert.Equal("99", NumberText.Format(99d));
            Assert.Equal("12.3457", NumberText.Format(12.34567));
            Assert.Equal("100000", NumberText.Format(100000));
            Assert.Equal(99.5, NumberText.ParseDouble("99,5"));
            Assert.Equal(99.5, NumberText.ParseDouble("99.5"));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData(99.5)]
    [InlineData(0.1)]
    [InlineData(25d)]
    [InlineData(12.25)]
    public void What_is_shown_is_read_back_as_the_same_number(double value)
    {
        Assert.Equal(value, NumberText.ParseDouble(NumberText.Format(value)));
    }
}
