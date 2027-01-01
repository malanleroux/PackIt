using System.Buffers.Binary;

namespace PackIt.Core;

/// <summary>
/// Programs that unpack themselves, for people who have nothing to open an archive with. Such a file is the small packit.exe with a
/// zip behind it. Programs for zips can open it as well, because they look for the list of files at the end.
/// </summary>
public static class SelfExtracting
{
    private const int Window = 2; // the subsystem of programs that have a window, and not a console
    private const long LargestProgram = uint.MaxValue; // Windows does not start larger ones

    /// <summary>Writes the small program as one that shows a window.</summary>
    internal static void WriteProgram(Stream program, Stream output)
    {
        using var copy = new MemoryStream();
        program.CopyTo(copy);
        var data = copy.ToArray();
        var header = HeaderOf(data) ?? throw new InvalidDataException("This is not a program.");
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(header + 0x5C), Window);

        // A signature is about the file as it was, so it would be a wrong one. It is always at the end.
        var signature = data.AsSpan(header + 0xA8, 8);
        var start = BinaryPrimitives.ReadUInt32LittleEndian(signature);
        var length = start == 0 ? data.Length : (int)start;
        signature.Clear();
        output.Write(data, 0, length);
    }

    /// <summary>Whether a program was made by <see cref="WriteProgram"/>. It asks this about itself.</summary>
    public static bool Is(string program)
    {
        var start = new byte[4096];
        using var file = new FileStream(program, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
        return HeaderOf(start) is { } header && BinaryPrimitives.ReadUInt16LittleEndian(start.AsSpan(header + 0x5C)) == Window;
    }

    public static void ThrowIfTooLarge(long size)
    {
        if (size > LargestProgram) throw new ArchiveException(T("Windows cannot start programs of more than 4 GB. Choose another type of archive."));
    }

    /// <summary>Where the header of a 64-bit program starts, or null if it is not one.</summary>
    private static int? HeaderOf(ReadOnlySpan<byte> data)
    {
        if (data.Length < 0x200 || data[0] != 'M' || data[1] != 'Z') return null;
        var at = BinaryPrimitives.ReadInt32LittleEndian(data[0x3C..]);
        return at > 0 && at + 0xB0 < data.Length && data[at..].StartsWith("PE\0\0"u8) && BinaryPrimitives.ReadUInt16LittleEndian(data[(at + 0x18)..]) == 0x20B ? at : null;
    }
}
