using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

// This is also in the files that unpack themselves. See Program.cs of PackIt.Console.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace PackIt.Core;

/// <summary>
/// The texts that people see. In the code they are in English. <c>T</c> gives them in the language of the user. The translations are
/// in the folder Languages, and docs/TRANSLATING.md explains how to improve them or add one.
/// </summary>
public static class Texts
{
    /// <summary>The languages, as the files with the translations are called, and what the people who speak them call them.</summary>
    public static readonly (string Code, string Name)[] Languages =
    [
        ("af", "Afrikaans"), ("de", "Deutsch"), ("en", "English"), ("es", "Español"), ("fr", "Français"), ("it", "Italiano"), ("nl", "Nederlands"),
        ("pl", "Polski"), ("pt-BR", "Português (Brasil)"), ("ja", "日本語"), ("zh-Hans", "简体中文"),
    ];

    private const string English = "en", SettingsKey = @"HKEY_CURRENT_USER\Software\PackIt", Setting = "Language";

    private sealed record Translations(string Language, Dictionary<string, string> Texts);

    private static Translations? _translations;

    private static Translations Current => _translations ??= Load(Wanted());

    /// <summary>The language in use.</summary>
    public static string Language => Current.Language;

    /// <summary>What the user chose, or null for the language of Windows. A change only counts after <see cref="Refresh"/>.</summary>
    public static string? Chosen
    {
        get => OperatingSystem.IsWindows() && Registry.GetValue(SettingsKey, Setting, null) is string { Length: > 0 } code ? code : null;
        set { if (OperatingSystem.IsWindows()) Registry.SetValue(SettingsKey, Setting, value ?? ""); }
    }

    /// <summary>Uses what was chosen last, perhaps in another program.</summary>
    public static void Refresh() => Use(Wanted());

    public static void Use(string language)
    {
        if (_translations?.Language != language) _translations = Load(language);
    }

    /// <summary>A text without values, for example T("The password is wrong.").</summary>
    public static string T(string english) => Translate(english);

    /// <summary>A text with values, for example T($"{name} already exists"). That one is translated as "{0} already exists".</summary>
    public static string T(Filled english) => english.In(Translate(english.Text));

    /// <summary>A text that depends on a number, for example T(count, "{0:N0} file", "{0:N0} files").</summary>
    public static string T(long number, string one, string more)
    {
        var forms = Current.Texts.TryGetValue($"{one}|{more}", out var translation) ? translation.Split('|') : [one, more];
        return string.Format(CultureInfo.CurrentCulture, forms[Math.Min(FormFor(Current.Language, number), forms.Length - 1)], number);
    }

    private static string Translate(string english) => Current.Texts.GetValueOrDefault(english, english);

    /// <summary>How many forms a language has for numbers of things: "1 file" and "2 files" are two.</summary>
    public static int FormsIn(string language) => language switch { "pl" => 3, "ja" or "zh-Hans" => 1, _ => 2 };

    /// <summary>Which of the forms goes with a number.</summary>
    public static int FormFor(string language, long number) => language switch
    {
        "ja" or "zh-Hans" => 0,
        "fr" or "pt-BR" => number is 0 or 1 ? 0 : 1,
        "pl" => number == 1 ? 0 : number % 10 is >= 2 and <= 4 && number % 100 is < 12 or > 14 ? 1 : 2,
        _ => number == 1 ? 0 : 1,
    };

    private static string Wanted()
    {
        try { return Chosen ?? Closest(WindowsLanguage()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return English; }
    }

    /// <summary>"de-AT" gives "de". English if there is nothing that fits.</summary>
    public static string Closest(string windows)
    {
        // The two ways to write Chinese are not the same to read.
        if (windows.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return windows is "zh-CN" or "zh-SG" or "zh" || windows.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase) ? "zh-Hans" : English;
        var main = windows.Split('-')[0];
        return Languages.Select(l => l.Code).FirstOrDefault(c => c.Split('-')[0].Equals(main, StringComparison.OrdinalIgnoreCase)) ?? English;
    }

    /// <summary>The classes of .NET do not know it in the helper for File Explorer, which has no data about languages.</summary>
    private static string WindowsLanguage()
    {
        if (!OperatingSystem.IsWindows()) return CultureInfo.CurrentUICulture.Name;
        var name = new char[85];
        var length = LCIDToLocaleName(GetUserDefaultUILanguage(), name, name.Length, 0);
        return length > 1 ? new string(name, 0, length - 1) : English;
    }

    private static Translations Load(string language)
    {
        using var file = typeof(Texts).Assembly.GetManifestResourceStream(language + ".txt");
        if (file is null) return new(language, []); // English, or a language of another version
        using var reader = new StreamReader(file, Encoding.UTF8);
        return new(language, Read(reader.ReadToEnd()));
    }

    /// <summary>Each text is on a line of its own, and its translation on the next, after "= ". Lines that start with # are remarks.</summary>
    public static Dictionary<string, string> Read(string file)
    {
        var texts = new Dictionary<string, string>();
        string? english = null;
        foreach (var line in file.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (line.StartsWith("= ", StringComparison.Ordinal) && english is not null) texts.Add(WithLines(english), WithLines(line[2..]));
            english = line.Length == 0 || line[0] is '#' or '=' ? null : line;
        }
        return texts;

        static string WithLines(string text) => text.Replace("\\n", "\n");
    }

    [DllImport("kernel32.dll")]
    private static extern ushort GetUserDefaultUILanguage();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int LCIDToLocaleName(uint id, [Out] char[] name, int size, uint flags);

    /// <summary>Keeps the values apart from the text around them, so that a translation can put them elsewhere.</summary>
    [InterpolatedStringHandler]
    public readonly struct Filled(int literalLength, int formattedCount)
    {
        private readonly StringBuilder _text = new(literalLength + formattedCount * 4);
        private readonly List<object?> _values = new(formattedCount);

        internal string Text => _text.ToString();
        internal string In(string translation) => string.Format(CultureInfo.CurrentCulture, translation, [.. _values]);

        public void AppendLiteral(string text) => _text.Append(text.Replace("{", "{{").Replace("}", "}}"));

        public void AppendFormatted<TValue>(TValue value, string? format = null)
        {
            _text.Append('{').Append(_values.Count);
            if (format is not null) _text.Append(':').Append(format);
            _text.Append('}');
            _values.Add(value);
        }
    }
}
