using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using PackIt.Core;

namespace PackIt.Tests;

public class LanguageTests
{
    /// <summary>The other tests look for English texts, whatever the language of this PC is.</summary>
    [ModuleInitializer]
    internal static void SpeakEnglish() => Texts.Use("en");

    private static readonly IReadOnlyList<string> English = SourceTexts.FindAll();

    private static IEnumerable<string> Codes => Texts.Languages.Select(l => l.Code).Where(c => c != "en");

    public static TheoryData<string> Translated => [.. Codes];

    private static string FileOf(string language) => File.ReadAllText(Path.Combine(SourceTexts.Root(), "src", "PackIt.Core", "Languages", language + ".txt"));

    private static string OnOneLine(string text) => text.Replace("\n", "\\n");

    [Fact]
    public void TheTextsInTheCodeAreFound()
    {
        Assert.True(English.Count > 250, $"Only {English.Count} texts were found.");
        Assert.Equal(["Open", "{0} of {1:N0}\\nis \"new\"", "{0:N0} file|{0:N0} files"],
            SourceTexts.In("""a(T("Open"), T($"{Name(x, "}")} of {count:N0}\nis \"new\""), T(list.Count(f => f.Is("x")), "{0:N0} file", "{0:N0} files"), SetT("no")); // T("no")""").Take(3));
    }

    [Theory, MemberData(nameof(Translated))]
    public void EveryTextIsTranslated(string language)
    {
        var translations = Texts.Read(FileOf(language)).Keys.Select(OnOneLine).ToHashSet();
        Assert.Empty(English.Except(translations)); // missing
        Assert.Empty(translations.Except(English)); // no longer used
    }

    [Theory, MemberData(nameof(Translated))]
    public void TranslationsFitTheirText(string language)
    {
        foreach (var (english, translation) in Texts.Read(FileOf(language)))
        {
            Assert.False(string.IsNullOrWhiteSpace(translation), english);
            var isNumber = IsNumber(english);
            var forms = isNumber ? translation.Split('|') : [translation];
            if (isNumber) Assert.True(forms.Length == Texts.FormsIn(language), $"{translation}: {forms.Length} forms");
            foreach (var form in forms)
            {
                Assert.True(Values(english).SequenceEqual(Values(form)), $"{form}: other values than {english}");
                // One key to press with Alt, or none
                Assert.True(Regex.Count(english, "&") == Regex.Count(form, "&"), $"{form}: needs as many & as {english}");
                Assert.True(english.EndsWith("...") == form.EndsWith("..."), form);
            }
        }

        static bool IsNumber(string text) => text.Split('|') is [var one, var more] && one.Contains("{0:N0}") && more.Contains("{0:N0}");
        static IEnumerable<string> Values(string text) => Regex.Matches(text, @"\{\d[^}]*\}").Select(m => m.Value).Distinct().Order();
    }

    [Fact]
    public void EveryLanguageFileIsInTheListAndInTheProgram()
    {
        var files = Directory.GetFiles(Path.Combine(SourceTexts.Root(), "src", "PackIt.Core", "Languages"), "*.txt").Select(f => Path.GetFileNameWithoutExtension(f)!);
        Assert.Equal(Codes.Order(), files.Order());
        foreach (var language in Codes) Assert.NotNull(typeof(Texts).Assembly.GetManifestResourceInfo(language + ".txt"));
    }

    [Theory]
    [InlineData("en-ZA", "en"), InlineData("af-ZA", "af"), InlineData("de-AT", "de"), InlineData("pt-BR", "pt-BR"), InlineData("pt-PT", "pt-BR"), InlineData("fr", "fr")]
    [InlineData("zh-CN", "zh-Hans"), InlineData("zh-Hans-HK", "zh-Hans"), InlineData("zh-TW", "en"), InlineData("zh-HK", "en"), InlineData("xh-ZA", "en"), InlineData("", "en")]
    public void TheLanguageOfWindowsIsUsedWhenPackItHasIt(string windows, string expected) => Assert.Equal(expected, Texts.Closest(windows));

    [Theory]
    [InlineData("de", 1, "1 Datei"), InlineData("de", 0, "0 Dateien"), InlineData("fr", 0, "0 fichier"), InlineData("fr", 2, "2 fichiers"), InlineData("ja", 5, "5 個のファイル")]
    [InlineData("pl", 1, "1 plik"), InlineData("pl", 3, "3 pliki"), InlineData("pl", 5, "5 plików"), InlineData("pl", 12, "12 plików"), InlineData("pl", 22, "22 pliki"), InlineData("pl", 112, "112 plików")]
    public void NumbersGetTheRightForm(string language, int number, string expected)
    {
        // Through the rule and the file, as the language in use is the same for all tests that run at this moment.
        Assert.Equal(expected, string.Format(Texts.Read(FileOf(language))["{0:N0} file|{0:N0} files"].Split('|')[Texts.FormFor(language, number)], number));
    }
}
