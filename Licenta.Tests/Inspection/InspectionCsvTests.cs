using System.Globalization;
using System.Text;
using Licenta.Core.Inspection;
using Licenta.Tests.Storage;

namespace Licenta.Tests.Inspection;

public sealed class InspectionCsvTests
{
    private static string Cell(string? value)
    {
        var builder = new StringBuilder();
        InspectionCsv.AppendText(builder, value);
        return builder.ToString();
    }

    private static InspectionHistoryItem Item(string project = "Line A", string? name = "a.png", string user = "op") =>
        new(
            12, 7, project, Guid.NewGuid(), Guid.NewGuid(), true, InspectionSource.Folder, name, 3, true,
            0.9375, 0.5, "Scratch", 1, 3.25, 0.125, 0.5, 120, 41, user,
            new DateTime(2026, 3, 1, 12, 30, 5, 123, DateTimeKind.Utc));

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("", "")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("two\nlines", "\"two\nlines\"")]
    [InlineData("cr\rlf", "\"cr\rlf\"")]
    public void Text_is_quoted_only_when_it_needs_to_be(string value, string expected) =>
        Assert.Equal(expected, Cell(value));

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+cmd", "'+cmd")]
    [InlineData("-2", "'-2")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("\tindented", "'\tindented")]
    public void Text_a_spreadsheet_could_take_for_a_formula_gets_an_apostrophe(string value, string expected) =>
        Assert.Equal(expected, Cell(value));

    [Fact]
    public void A_formula_with_a_comma_is_guarded_and_quoted()
    {
        Assert.Equal("\"'=A1,B1\"", Cell("=A1,B1"));
    }

    [Fact]
    public void A_null_text_is_an_empty_cell() => Assert.Equal(string.Empty, Cell(null));

    [Fact]
    public void The_header_lists_every_column_and_ends_with_a_line_break()
    {
        var builder = new StringBuilder();

        InspectionCsv.AppendHeader(builder);

        var line = builder.ToString();
        Assert.EndsWith("\r\n", line, StringComparison.Ordinal);
        Assert.Equal(InspectionCsv.Columns, line.TrimEnd().Split(','));
    }

    [Fact]
    public void A_row_has_as_many_cells_as_the_header_and_uses_fixed_formats()
    {
        var builder = new StringBuilder();

        InspectionCsv.AppendRow(builder, Item());

        Assert.Equal(
            "12,2026-03-01T12:30:05.123Z,Line A,folder,a.png,3,DEFECT,0.9375,0.5,Scratch,3.25,0.125,0.5,120,41,op\r\n",
            builder.ToString());
        Assert.Equal(InspectionCsv.Columns.Length, builder.ToString().TrimEnd().Split(',').Length);
    }

    [Fact]
    public void Numbers_and_dates_do_not_depend_on_the_culture_of_the_machine()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ro-RO");
            var builder = new StringBuilder();

            InspectionCsv.AppendRow(builder, Item());

            Assert.Contains(",0.9375,0.5,", builder.ToString(), StringComparison.Ordinal);
            Assert.Contains("2026-03-01T12:30:05.123Z", builder.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void A_hostile_name_cannot_break_out_of_its_cell_or_start_a_formula()
    {
        var builder = new StringBuilder();

        InspectionCsv.AppendRow(builder, Item(project: "=HYPERLINK(\"http://x\",\"y\")", name: "a,\"b\"\r\n=2", user: "@u"));

        var row = builder.ToString();
        Assert.Contains("\"'=HYPERLINK(\"\"http://x\"\",\"\"y\"\")\"", row, StringComparison.Ordinal);
        Assert.Contains("\"a,\"\"b\"\"\r\n=2\"", row, StringComparison.Ordinal);
        Assert.EndsWith(",'@u\r\n", row, StringComparison.Ordinal);
    }

    [Fact]
    public void A_camera_row_has_an_empty_file_name_and_an_ok_row_an_empty_type()
    {
        var builder = new StringBuilder();

        InspectionCsv.AppendRow(builder, Item(name: null) with { Source = InspectionSource.Camera, IsDefect = false, DefectTypeName = null });

        Assert.Contains(",camera,,3,OK,", builder.ToString(), StringComparison.Ordinal);
        Assert.Contains(",0.5,,3.25,", builder.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_null_row_is_rejected() =>
        Assert.Throws<ArgumentNullException>(() => InspectionCsv.AppendRow(new StringBuilder(), null!));

    [Fact]
    public void Only_full_paths_below_existing_folders_are_acceptable_destinations()
    {
        using var temp = new TempDirectory();

        Assert.True(InspectionCsv.IsAcceptableDestination(Path.Combine(temp.Path, "out.csv")));
        Assert.False(InspectionCsv.IsAcceptableDestination(null));
        Assert.False(InspectionCsv.IsAcceptableDestination("  "));
        Assert.False(InspectionCsv.IsAcceptableDestination("out.csv"));
        Assert.False(InspectionCsv.IsAcceptableDestination(Path.Combine(temp.Path, "missing", "out.csv")));
        Assert.False(InspectionCsv.IsAcceptableDestination(temp.Path + Path.DirectorySeparatorChar));
        Assert.False(InspectionCsv.IsAcceptableDestination(Path.Combine(temp.Path, "a\0b.csv")));
        Assert.False(InspectionCsv.IsAcceptableDestination(@"\.\C:\out.csv"));
        Assert.False(InspectionCsv.IsAcceptableDestination(@"\?\C:\out.csv"));
    }
}
