using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using ICSharpCode.SharpZipLib.Zip;

namespace PackIt.Core;

/// <summary>
/// Finds out what the files in a zip are called. A zip says so when a name is UTF-8. File Explorer and many other programs write
/// accented names in the old character set of the computer instead, and some leave out that they used UTF-8.
/// </summary>
internal static class ZipNames
{
    private const int Unix = 3, MacOS = 19; // the systems whose programs use UTF-8, even where they do not say so

    /// <summary>The character set that MS-DOS programs had on this computer.</summary>
    public static readonly Encoding OldCharacters = GetOldCharacters();

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

    /// <summary>For the zip library. It hands over each byte of an old name as one character, so that none gets lost.</summary>
    public static readonly Encoding AsBytes = Encoding.Latin1;

    public static string NameOf(ZipEntry entry) => Decode(entry, entry.Name, field: 0x7075);

    public static string CommentOf(ZipEntry entry) => Decode(entry, entry.Comment ?? "", field: 0x6375);

    private static string Decode(ZipEntry entry, string text, ushort field)
    {
        if (entry.IsUnicodeText) return text;
        var bytes = AsBytes.GetBytes(text);
        // The field comes first. Characters that the old set lacks are often question marks in the old name.
        return FromField(entry.ExtraData, field, bytes)
            ?? (entry.HostSystem is Unix or MacOS ? FromUtf8(bytes) : null)
            ?? OldCharacters.GetString(bytes);
    }

    /// <summary>Some programs add the text as UTF-8 in a field of its own. That is only valid while the old text is still the same.</summary>
    private static string? FromField(ReadOnlySpan<byte> fields, ushort wanted, byte[] old)
    {
        while (fields.Length >= 4)
        {
            var size = BinaryPrimitives.ReadUInt16LittleEndian(fields[2..]);
            if (size > fields.Length - 4) return null;
            var field = fields.Slice(4, size);
            if (BinaryPrimitives.ReadUInt16LittleEndian(fields) == wanted)
                return size > 5 && field[0] == 1 && BinaryPrimitives.ReadUInt32LittleEndian(field[1..]) == Checksum.Of(old, 0, old.Length) ? FromUtf8(field[5..]) : null;
            fields = fields[(4 + size)..];
        }
        return null;
    }

    /// <summary>A name from Linux or an old program, in a file that does not say which characters it uses.</summary>
    public static string Guess(ReadOnlySpan<byte> name) =>
        FromUtf8(name) ?? Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage).GetString(name);

    private static string? FromUtf8(ReadOnlySpan<byte> bytes)
    {
        try { return StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
    }

    private static Encoding GetOldCharacters()
    {
        const int original = 437; // that of the first PCs, which the zip format started with
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try { return Encoding.GetEncoding(OperatingSystem.IsWindows() ? (int)GetOEMCP() : original); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return Encoding.GetEncoding(original); }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();
}
