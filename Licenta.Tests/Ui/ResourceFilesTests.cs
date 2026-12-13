using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Licenta.Core.Ui;

namespace Licenta.Tests.Ui;

/// <summary>
/// Checks the interface texts by reading the source files of the WPF project (which cannot be
/// loaded here: it needs Windows). Step 2 is "done" only when no visible text is written
/// directly in XAML or C#; these tests keep it that way.
/// </summary>
public sealed partial class ResourceFilesTests
{
    private static readonly string AppDirectory = Path.Combine(FindRepositoryRoot(), "Licenta");
    private static readonly IReadOnlyDictionary<string, string> English = ReadResx("Strings.resx");
    private static readonly IReadOnlyDictionary<string, string> Romanian = ReadResx("Strings.ro.resx");

    /// <summary>XAML attributes whose value is shown to the user.</summary>
    private static readonly string[] VisibleTextAttributes =
    [
        "Text", "Content", "Header", "Title", "ToolTip", "PlaceholderText", "Message", "Description",
        "PrimaryButtonText", "SecondaryButtonText", "CloseButtonText", "PaneTitle",
    ];

    [Fact]
    public void Every_key_exists_in_both_languages()
    {
        Assert.NotEmpty(English);
        Assert.Empty(English.Keys.Except(Romanian.Keys, StringComparer.Ordinal));
        Assert.Empty(Romanian.Keys.Except(English.Keys, StringComparer.Ordinal));
    }

    [Fact]
    public void No_text_is_empty()
    {
        Assert.Empty(English.Where(t => string.IsNullOrWhiteSpace(t.Value)).Select(t => t.Key));
        Assert.Empty(Romanian.Where(t => string.IsNullOrWhiteSpace(t.Value)).Select(t => t.Key));
    }

    [Fact]
    public void Placeholders_are_the_same_in_both_languages()
    {
        var different = English.Keys
            .Where(key => Romanian.ContainsKey(key))
            .Where(key => !Placeholders(English[key]).SequenceEqual(Placeholders(Romanian[key])))
            .ToList();

        Assert.Empty(different);
    }

    [Theory]
    [InlineData("History_Exporting")]
    [InlineData("History_Exported")]
    [InlineData("History_ExportedTruncated")]
    [InlineData("Inspection_Done")]
    [InlineData("Inspection_Stopped")]
    [InlineData("Inspection_Feedback_SavedQueue")]
    [InlineData("Inspection_Feedback_UndoneQueue")]
    [InlineData("Inspection_Feedback_Err_DatasetFull")]
    [InlineData("Retrain_AutoStarted")]
    [InlineData("Retrain_Queue")]
    [InlineData("Retrain_QueueOff")]
    [InlineData("Retrain_Item_Feedback")]
    [InlineData("Retrain_Item_Champion")]
    [InlineData("Retrain_Item_Challenger")]
    [InlineData("Retrain_ThresholdSaved")]
    public void A_count_is_never_followed_by_a_noun_that_would_need_a_plural_form(string key)
    {
        // "1 rows" and "20 rânduri" are wrong; the count stands after a label ("Rows exported: {0}").
        var nounAfterCount = new Regex(@"\{\d\}\s+\p{L}");

        Assert.DoesNotMatch(nounAfterCount, English[key]);
        Assert.DoesNotMatch(nounAfterCount, Romanian[key]);
    }

    [Fact]
    public void Every_key_used_from_code_exists()
    {
        var keys = typeof(TextKeys)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToList();

        Assert.NotEmpty(keys);
        var missing = keys.Where(key => !English.ContainsKey(key)).ToList();
        Assert.Empty(missing);
    }

    [Fact]
    public void Every_key_used_from_xaml_exists()
    {
        var used = XamlFiles()
            .SelectMany(file => LocKey().Matches(File.ReadAllText(file)).Select(m => (File: Path.GetFileName(file), Key: m.Groups[1].Value)))
            .ToList();

        Assert.NotEmpty(used);
        Assert.Empty(used.Where(u => !English.ContainsKey(u.Key)).Select(u => $"{u.File}: {u.Key}"));
    }

    [Fact]
    public void Every_literal_key_in_csharp_exists()
    {
        var used = Directory.EnumerateFiles(AppDirectory, "*.cs", SearchOption.AllDirectories)
            .Where(IsSourceFile)
            .SelectMany(file => LiteralKey().Matches(File.ReadAllText(file)).Select(m => (File: Path.GetFileName(file), Key: m.Groups[1].Value)))
            .ToList();

        Assert.Empty(used.Where(u => !English.ContainsKey(u.Key)).Select(u => $"{u.File}: {u.Key}"));
    }

    [Fact]
    public void Xaml_contains_no_hard_coded_visible_text()
    {
        var offenders = new List<string>();
        foreach (var file in XamlFiles())
        {
            var document = XDocument.Load(file);
            foreach (var attribute in document.Descendants().SelectMany(e => e.Attributes()))
            {
                // Attached properties are written Owner.Property: AutomationProperties.Name, ToolTipService.ToolTip.
                var property = attribute.Name.LocalName[(attribute.Name.LocalName.LastIndexOf('.') + 1)..];

                // A value in braces is a binding or {loc:Loc ...}; text without letters is punctuation.
                if ((VisibleTextAttributes.Contains(property, StringComparer.Ordinal) || property is "Name" && attribute.Name.LocalName.Contains('.'))
                    && attribute.Name.Namespace == XNamespace.None
                    && !attribute.Value.StartsWith('{')
                    && attribute.Value.Any(char.IsLetter))
                {
                    offenders.Add($"{Path.GetFileName(file)}: {attribute.Parent!.Name.LocalName}.{attribute.Name.LocalName}=\"{attribute.Value}\"");
                }

                // Text hidden inside a binding: {Binding X, FallbackValue=..., StringFormat=...}.
                if (attribute.Value.StartsWith('{') && BindingText().IsMatch(attribute.Value))
                {
                    offenders.Add($"{Path.GetFileName(file)}: {attribute.Parent!.Name.LocalName}.{attribute.Name.LocalName}=\"{attribute.Value}\"");
                }
            }

            // Text written between tags, for example <TextBlock>Hello</TextBlock>.
            offenders.AddRange(document.DescendantNodes()
                .OfType<XText>()
                .Where(text => text.Value.Any(char.IsLetter))
                .Select(text => $"{Path.GetFileName(file)}: text \"{text.Value.Trim()}\""));
        }

        Assert.Empty(offenders);
    }

    /// <summary>
    /// The view-models build the texts that carry values. They must take every text from the
    /// localizer: a string literal with a space in it is a sentence written in code.
    /// </summary>
    [Fact]
    public void View_models_contain_no_sentence_literals()
    {
        var directory = Path.Combine(FindRepositoryRoot(), "Licenta.Core", "ViewModels");
        var offenders = Directory.EnumerateFiles(directory, "*.cs")
            .SelectMany(file => File.ReadLines(file)
                .Select(line => line.TrimStart())
                .Where(line => !line.StartsWith("//", StringComparison.Ordinal) && !line.StartsWith("throw ", StringComparison.Ordinal))
                .SelectMany(line => SentenceLiterals(line).Select(literal => $"{Path.GetFileName(file)}: {literal}")))
            .Where(o => !o.Contains("needs a signed-in user", StringComparison.Ordinal))
            .ToList();

        Assert.Empty(offenders);
    }

    [Fact]
    public void Csharp_views_assign_no_literal_text()
    {
        // Text = "...", Content = "...", Title = "...", Message = "..." with a literal that contains a letter.
        var offenders = Directory.EnumerateFiles(AppDirectory, "*.cs", SearchOption.AllDirectories)
            .Where(IsSourceFile)
            .SelectMany(file => LiteralAssignment().Matches(File.ReadAllText(file)).Select(m => $"{Path.GetFileName(file)}: {m.Value}"))
            .ToList();

        Assert.Empty(offenders);
    }

    private static IEnumerable<string> XamlFiles() =>
        Directory.EnumerateFiles(AppDirectory, "*.xaml", SearchOption.AllDirectories).Where(IsSourceFile);

    private static bool IsSourceFile(string path)
    {
        var relative = Path.GetRelativePath(AppDirectory, path);
        return !relative.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !relative.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> Placeholders(string text) =>
        Placeholder().Matches(text).Select(m => m.Value).Order(StringComparer.Ordinal).ToList();

    private static Dictionary<string, string> ReadResx(string fileName)
    {
        var document = XDocument.Load(Path.Combine(AppDirectory, "Resources", fileName));
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var data in document.Root!.Elements("data"))
        {
            // Add throws on a duplicate key, which is itself an error in the file.
            texts.Add(data.Attribute("name")!.Value, data.Element("value")?.Value ?? string.Empty);
        }

        return texts;
    }

    private static string FindRepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Licenta.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root (folder with Licenta.slnx) not found.");
    }

    [GeneratedRegex(@"\{loc:Loc\s+([A-Za-z0-9_]+)\s*\}", RegexOptions.CultureInvariant)]
    private static partial Regex LocKey();

    [GeneratedRegex(@"(?:Texts\.(?:Get|Format)|CreateBinding|ShowError)\(\s*""([A-Za-z0-9_]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex LiteralKey();

    [GeneratedRegex("""\b(?:Text|Content|Title|Message|Header|ToolTip|PlaceholderText|PrimaryButtonText|SecondaryButtonText|CloseButtonText)\s*=\s*[$@]*"[^"]*\p{L}[^"]*"\s*[,;}]""", RegexOptions.CultureInvariant)]
    private static partial Regex LiteralAssignment();

    [GeneratedRegex(@"(?:FallbackValue|TargetNullValue|StringFormat)\s*=\s*[^,}]*\p{L}", RegexOptions.CultureInvariant)]
    private static partial Regex BindingText();

    [GeneratedRegex(@"\{\d+\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    /// <summary>
    /// The string literals of a line, taken one by one (so a quote that closes one literal is not
    /// taken for the opening of the next). A plain literal is a sentence when it has two words; an
    /// interpolated one when it has any letter outside its {holes}: "{a}: {b}" is only a join.
    /// </summary>
    private static IEnumerable<string> SentenceLiterals(string line)
    {
        foreach (Match match in StringLiteral().Matches(line))
        {
            var interpolated = match.Value.StartsWith('$');
            var body = match.Value[(interpolated ? 2 : 1)..^1];
            if (interpolated)
            {
                body = Interpolation().Replace(body, string.Empty);
            }

            if (interpolated ? body.Any(char.IsLetter) : TwoWords().IsMatch(body))
            {
                yield return match.Value;
            }
        }
    }

    [GeneratedRegex(@"\$?""(?:[^""\\]|\\.)*""", RegexOptions.CultureInvariant)]
    private static partial Regex StringLiteral();

    [GeneratedRegex(@"\{[^}]*\}", RegexOptions.CultureInvariant)]
    private static partial Regex Interpolation();

    [GeneratedRegex(@"\p{L}+ \p{L}+", RegexOptions.CultureInvariant)]
    private static partial Regex TwoWords();
}
