using System.Runtime.CompilerServices;
using System.Text;

namespace PackIt.Tests;

/// <summary>Finds the texts in the source code that are to be translated: every T("...") and T($"...").</summary>
internal static class SourceTexts
{
    public static string Root([CallerFilePath] string here = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    /// <summary>The texts as they are in the language files, in the order of the code.</summary>
    public static IReadOnlyList<string> FindAll() => [.. Directory.GetFiles(Path.Combine(Root(), "src"), "*.cs", SearchOption.AllDirectories)
        // The command line always speaks English. Of that program, only the window for files that unpack themselves is translated.
        .Where(f => !f.Contains(@"\obj\") && Path.GetFileName(f) != "Texts.cs" && (!f.Contains(@"\PackIt.Console\") || Path.GetFileName(f) == "ExtractorWindow.cs")).Order(StringComparer.Ordinal).SelectMany(f => In(File.ReadAllText(f))).Distinct()];

    public static List<string> In(string code)
    {
        var found = new List<string>();
        for (var i = code.IndexOf("T(", StringComparison.Ordinal); i >= 0; i = code.IndexOf("T(", i + 1, StringComparison.Ordinal))
        {
            if (i > 0 && (char.IsLetterOrDigit(code[i - 1]) || code[i - 1] is '_' or '.')) continue;
            if (IsRemark(code, i)) continue;
            var at = i + 2;
            if (code[at] is '"' or '$')
            {
                found.Add(ReadText(code, ref at));
                continue;
            }
            // T(number, "one", "more")
            List<string> forms = [];
            for (var depth = 0; depth >= 0 && forms.Count < 2; at++)
            {
                if (code[at] is '(' or '[') depth++;
                else if (code[at] is ')' or ']') depth--;
                else if (code[at] == '"') { var text = ReadText(code, ref at); at--; if (depth == 0) forms.Add(text); }
            }
            if (forms.Count == 2) found.Add(string.Join('|', forms));
        }
        return found;
    }

    private static bool IsRemark(string code, int at) => code[(code.LastIndexOf('\n', at) + 1)..at].TrimStart().StartsWith("//", StringComparison.Ordinal);

    private static string ReadText(string code, ref int at)
    {
        var hasValues = code[at] == '$';
        if (hasValues) at++;
        var text = new StringBuilder();
        var values = 0;
        for (at++; code[at] != '"'; at++)
        {
            if (code[at] == '\\') text.Append(code[++at] switch { 'n' => "\\n", var c => c.ToString() }); // as in the files
            else if (hasValues && code[at] is '{' or '}' && code[at + 1] == code[at]) text.Append(code[at++], 2);
            else if (hasValues && code[at] == '{')
            {
                var colon = -1;
                for (var depth = 0; ; at++)
                {
                    if (code[at] is '{' or '(' or '[') depth++;
                    else if (code[at] is '}' or ')' or ']') { if (--depth == 0) break; }
                    else if (code[at] == '"') { for (at++; code[at] != '"'; at++) if (code[at] == '\\') at++; }
                    else if (code[at] == ':' && depth == 1) colon = at;
                }
                text.Append('{').Append(values++).Append(colon < 0 ? "" : code[colon..at]).Append('}');
            }
            else text.Append(code[at]);
        }
        at++;
        return text.ToString();
    }
}
