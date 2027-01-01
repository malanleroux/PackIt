using System.Text;
using PackIt.Core;

namespace PackIt.Tests;

/// <summary>What other programs do while PackIt is working.</summary>
internal static class Others
{
    /// <summary>Does something a moment later, on a thread of its own. A timer would have to wait for the other tests.</summary>
    public static void Later(int milliseconds, Action action) =>
        new Thread(() => { Thread.Sleep(milliseconds); action(); }) { Priority = ThreadPriority.Highest, IsBackground = true }.Start();

    /// <summary>Opens a file the way a virus scanner does: others may read it, but not change or delete it.</summary>
    public static void Hold(string file, int milliseconds, FileShare share = FileShare.Read)
    {
        var opened = new FileStream(file, FileMode.Open, FileAccess.Read, share);
        Later(milliseconds, opened.Dispose);
    }

    /// <summary>Deletes the folder of a test, even if a virus scanner is still looking at a file in it.</summary>
    public static void DeleteFolder(string folder)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { Directory.Delete(folder, true); return; }
            catch (Exception ex) when (attempt < 50 && ex is IOException or UnauthorizedAccessException) { Thread.Sleep(100); }
        }
    }
}

/// <summary>Makes zips as other programs do, byte by byte.</summary>
internal static class ForeignZip
{
    public const string Comment = "Kommentar ä", AllComment = "Über alles";

    /// <summary>A field that PackIt does not know, and that has to survive every change.</summary>
    public static readonly byte[] UnknownField = [0xFE, 0xCA, 2, 0, 7, 7];

    private static readonly Encoding Old = GetOld();

    private static Encoding GetOld()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(437);
    }

    /// <summary>Writes a zip whose files all hold their own name. Nothing in it says that a name is UTF-8.</summary>
    /// <param name="system">The system it says it was made on: 0 for DOS and Windows, 3 for Unix.</param>
    /// <param name="isUtf8">Whether the names are UTF-8 all the same.</param>
    /// <param name="withField">Whether the names are there a second time, in the field for UTF-8 names.</param>
    public static void Write(string path, string[] names, byte system = 0, bool isUtf8 = false, bool withField = false)
    {
        var (output, central) = (new MemoryStream(), new MemoryStream());
        var (comment, all) = (Old.GetBytes(Comment), Old.GetBytes(AllComment));
        foreach (var name in names)
        {
            var (unicode, data, offset) = (Encoding.UTF8.GetBytes(name), Encoding.UTF8.GetBytes(name), (uint)output.Position);
            var bytes = isUtf8 ? unicode : Old.GetBytes(name); // what this character set lacks becomes a question mark
            byte[] extra = [.. withField ? (byte[])[0x75, 0x70, .. U16(5 + unicode.Length), 1, .. Crc(bytes), .. unicode] : [], .. UnknownField];
            byte[] shared = [20, 0, 8, 0, 0, 0, 0x21, 0x43, 0x65, 0x52]; // the checksum and the sizes follow the data
            output.Write([.. "PK\x3\x4"u8, .. shared, .. new byte[12], .. U16(bytes.Length), .. U16(extra.Length), .. bytes, .. extra, .. data]);
            output.Write([.. "PK\x7\x8"u8, .. Crc(data), .. U32(data.Length), .. U32(data.Length)]);
            central.Write([.. "PK\x1\x2"u8, 20, system, .. shared, .. Crc(data), .. U32(data.Length), .. U32(data.Length), .. U16(bytes.Length), .. U16(extra.Length),
                .. U16(comment.Length), .. new byte[8], .. U32(offset), .. bytes, .. extra, .. comment]);
        }
        var start = output.Position;
        central.WriteTo(output);
        output.Write([.. "PK\x5\x6"u8, 0, 0, 0, 0, .. U16(names.Length), .. U16(names.Length), .. U32(central.Length), .. U32(start), .. U16(all.Length), .. all]);
        File.WriteAllBytes(path, output.ToArray());
    }

    private static byte[] U16(int value) => BitConverter.GetBytes((ushort)value);
    private static byte[] U32(long value) => BitConverter.GetBytes((uint)value);

    private static byte[] Crc(byte[] data)
    {
        var crc = new ICSharpCode.SharpZipLib.Checksum.Crc32();
        crc.Update(data);
        return BitConverter.GetBytes((uint)crc.Value);
    }
}

/// <summary>Does something once, when the first progress is reported.</summary>
internal sealed class OnReport(Action action) : IProgress<ProgressInfo>
{
    private int _done;
    public void Report(ProgressInfo value) { if (Interlocked.Exchange(ref _done, 1) == 0) action(); }
}
