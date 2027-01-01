using System.Text;

namespace PackIt;

/// <summary>Reads the text in a file for the preview.</summary>
internal static class PlainText
{
    /// <summary>How many bytes of a file are read.</summary>
    public const int Most = 256 * 1024;

    /// <summary>The text in a file, or null if it holds something else. The end may be cut off in the middle of a letter.</summary>
    public static string? From(byte[] data)
    {
        if (data.Length == 0) return T("(This file is empty)");
        Encoding? encoding = data switch
        {
            [0xEF, 0xBB, 0xBF, ..] => Encoding.UTF8,
            [0xFF, 0xFE, ..] => Encoding.Unicode,
            [0xFE, 0xFF, ..] => Encoding.BigEndianUnicode,
            _ => null,
        };
        if (encoding is null && data.AsSpan().Contains((byte)0)) return null;
        encoding ??= IsUtf8(data) ? Encoding.UTF8 : Encoding.GetEncoding(0); // 0: the old character set of this computer
        var text = encoding.GetString(data).TrimStart('\uFEFF');
        // A few odd characters can be in a text, such as the one that starts a new page. Many of them mean that it is not one.
        if (text.Count(c => c < ' ' && c is not ('\t' or '\r' or '\n' or '\f' or '\x1B')) > text.Length / 100) return null;
        if (data.Length >= Most) text += Environment.NewLine + Environment.NewLine + T("(The rest is not shown)");
        return text.ReplaceLineEndings();
    }

    private static bool IsUtf8(ReadOnlySpan<byte> data)
    {
        // Leaves out a last letter that is cut off.
        for (var back = 1; back <= Math.Min(3, data.Length); back++)
        {
            var part = data[^back];
            if (part < 0x80) break;
            if (part >= 0xC0) { data = data[..^back]; break; }
        }
        return System.Text.Unicode.Utf8.IsValid(data);
    }
}
