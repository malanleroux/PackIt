using System.Text;

namespace PackIt.Core;

/// <summary>
/// Turns the characters of a password into bytes. The zip format does not say how. For plain letters, digits and symbols all programs do
/// the same, but not for "ü" or "語". So reading tries the ways that are in use, one after another.
/// </summary>
internal static class ZipPassword
{
    private static readonly Encoding Windows = WithCharactersOfWindows();

    /// <summary>For a new zip. 7-Zip knows only the character set of Windows. What that lacks can only be written as Unicode.</summary>
    public static byte[] ForNew(string password)
    {
        var bytes = Windows.GetBytes(password);
        return Windows.GetString(bytes) == password ? bytes : Encoding.UTF8.GetBytes(password);
    }

    /// <summary>All ways to try, without doubles.</summary>
    public static IReadOnlyList<byte[]> ForReading(string password)
    {
        var ways = new List<byte[]>();
        foreach (var characters in new[] { Encoding.UTF8, Windows, ZipNames.OldCharacters })
        {
            var bytes = characters.GetBytes(password);
            if (!ways.Any(w => w.AsSpan().SequenceEqual(bytes))) ways.Add(bytes);
        }
        return ways;
    }

    private static Encoding WithCharactersOfWindows()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(0); // the character set that Windows programs without Unicode have on this computer
    }
}
