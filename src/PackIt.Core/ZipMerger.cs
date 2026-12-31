using System.Buffers.Binary;
using ZipFile = ICSharpCode.SharpZipLib.Zip.ZipFile;

namespace PackIt.Core;

/// <summary>
/// Combines entries of existing zips into a new one by copying them byte for byte. Nothing is recompressed or
/// decrypted, so no password is needed and every compression method survives.
/// </summary>
internal static class ZipMerger
{
    private const uint EndSignature = 0x06054b50, End64Signature = 0x06064b50, Locator64Signature = 0x07064b50;
    private const uint CentralSignature = 0x02014b50, LocalSignature = 0x04034b50;

    private sealed record Entry(string Name, byte[] Header, long Offset, long Length);

    private sealed record Contents(List<Entry> Entries, byte[] Comment);

    /// <summary>Writes the kept entries of <paramref name="basePath"/>, then all of <paramref name="addPath"/>.</summary>
    /// <param name="keep">Decides, by original entry name, what is kept from the base archive.</param>
    public static void Merge(string basePath, string? addPath, Func<string, bool> keep, string outputPath, ProgressTracker tracker)
    {
        var central = new MemoryStream();
        long count = 0;
        using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var comment = CopyEntries(basePath, keep);
        if (addPath is not null) CopyEntries(addPath, _ => true);

        var start = output.Position;
        central.Position = 0;
        central.CopyTo(output);
        WriteEnd(output, count, central.Length, start, comment);

        byte[] CopyEntries(string path, Func<string, bool> filter)
        {
            using var input = File.OpenRead(path);
            var contents = Read(input, path);
            var buffer = new byte[128 * 1024];
            foreach (var entry in contents.Entries.Where(e => filter(e.Name)))
            {
                tracker.StartFile(entry.Name);
                var newOffset = output.Position;
                input.Position = entry.Offset;
                for (var left = entry.Length; left > 0;)
                {
                    var n = input.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
                    if (n == 0) throw new EndOfStreamException("The zip file is truncated.");
                    output.Write(buffer, 0, n);
                    left -= n;
                    tracker.Add(n);
                }
                central.Write(WithOffset(entry.Header, newOffset));
                count++;
            }
            return contents.Comment;
        }
    }

    private static Contents Read(FileStream file, string path)
    {
        var tail = new byte[(int)Math.Min(file.Length, 22 + 65535)];
        file.Position = file.Length - tail.Length;
        file.ReadExactly(tail);
        var end = tail.Length - 22;
        while (end >= 0 && !(U32(tail, end) == EndSignature && end + 22 + U16(tail, end + 20) == tail.Length)) end--;
        if (end < 0) throw Unsupported("its directory was not found");
        if (U16(tail, end + 4) is not (0 or 0xFFFF)) throw Unsupported("it is split into several parts");

        long count = U16(tail, end + 10), size = U32(tail, end + 12), start = U32(tail, end + 16);
        var endPosition = file.Length - tail.Length + end;
        var directoryEnd = endPosition;
        if (endPosition >= 20)
        {
            var locator = ReadAt(file, endPosition - 20, 20);
            if (U32(locator, 0) == Locator64Signature)
            {
                directoryEnd = checked((long)U64(locator, 8));
                var end64 = ReadAt(file, directoryEnd, 56);
                if (U32(end64, 0) != End64Signature) throw Unsupported("its directory is damaged");
                count = checked((long)U64(end64, 32));
                size = checked((long)U64(end64, 40));
                start = checked((long)U64(end64, 48));
            }
        }
        if (start < 0 || size < 0 || start + size > directoryEnd || size > int.MaxValue)
            throw Unsupported("its directory is damaged");

        var directory = ReadAt(file, start, (int)size);
        var headers = new List<(byte[] Header, long Offset)>();
        for (var pos = 0; headers.Count < count;)
        {
            if (pos + 46 > directory.Length || U32(directory, pos) != CentralSignature) throw Unsupported("its directory is damaged");
            var length = 46 + U16(directory, pos + 28) + U16(directory, pos + 30) + U16(directory, pos + 32);
            if (pos + length > directory.Length) throw Unsupported("its directory is damaged");
            var header = directory.AsSpan(pos, length).ToArray();
            headers.Add((header, GetOffset(header)));
            pos += length;
        }

        // Each entry's data runs until the next entry begins. That covers optional trailing data descriptors.
        var bounds = headers.Select(h => h.Offset).Append(start).Order().ToArray();
        for (var i = 1; i < bounds.Length; i++)
            if (bounds[i] == bounds[i - 1]) throw Unsupported("entries overlap");

        // Take names from the same library that lists the archive, so both always agree.
        using var zip = new ZipFile(path);
        if (zip.Count != headers.Count) throw Unsupported("its directory is damaged");
        var entries = new List<Entry>(headers.Count);
        for (var i = 0; i < headers.Count; i++)
        {
            var (header, offset) = headers[i];
            if (offset < 0 || offset + 30 > start || U32(ReadAt(file, offset, 4), 0) != LocalSignature)
                throw Unsupported("an entry is damaged");
            var next = bounds[Array.BinarySearch(bounds, offset) + 1];
            entries.Add(new Entry(zip[i].Name, header, offset, next - offset));
        }
        return new Contents(entries, tail.AsSpan(end + 22).ToArray());
    }

    /// <summary>Finds the zip64 extra field: its start within the header and its total length, or (-1, 0).</summary>
    private static (int Start, int Length) FindZip64(byte[] header)
    {
        var pos = 46 + U16(header, 28);
        var end = pos + U16(header, 30);
        while (pos + 4 <= end)
        {
            var length = 4 + U16(header, pos + 2);
            if (pos + length > end) break;
            if (U16(header, pos) == 1) return (pos, length);
            pos += length;
        }
        return (-1, 0);
    }

    private static int Zip64SizesLength(byte[] header) =>
        (U32(header, 24) == uint.MaxValue ? 8 : 0) + (U32(header, 20) == uint.MaxValue ? 8 : 0);

    private static long GetOffset(byte[] header)
    {
        var offset = U32(header, 42);
        if (offset != uint.MaxValue) return offset;
        var (start, length) = FindZip64(header);
        var skip = 4 + Zip64SizesLength(header);
        if (start < 0 || length < skip + 8) throw Unsupported("an entry is damaged");
        return checked((long)U64(header, start + skip));
    }

    private static byte[] WithOffset(byte[] header, long offset)
    {
        var (start, length) = FindZip64(header);
        var sizes = Zip64SizesLength(header);
        if (sizes > 0 && (start < 0 || length < 4 + sizes)) throw Unsupported("an entry is damaged");
        var big = offset >= uint.MaxValue;

        // Rebuild the zip64 field with the original sizes and, when required, the new offset.
        var field = new byte[sizes + (big ? 8 : 0) is var n and > 0 ? 4 + n : 0];
        if (field.Length > 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(field, 1);
            BinaryPrimitives.WriteUInt16LittleEndian(field.AsSpan(2), (ushort)(field.Length - 4));
            if (sizes > 0) header.AsSpan(start + 4, sizes).CopyTo(field.AsSpan(4));
            if (big) BinaryPrimitives.WriteUInt64LittleEndian(field.AsSpan(4 + sizes), (ulong)offset);
        }
        var extraStart = 46 + U16(header, 28);
        var cut = start < 0 ? extraStart : start;
        byte[] result = [.. header.AsSpan(0, cut), .. field, .. header.AsSpan(cut + length)];
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(30), checked((ushort)(U16(header, 30) - length + field.Length)));
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(34), 0); // disk number
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(42), big ? uint.MaxValue : (uint)offset);
        return result;
    }

    private static void WriteEnd(Stream output, long count, long size, long start, byte[] comment)
    {
        using var w = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true);
        if (count >= ushort.MaxValue || size >= uint.MaxValue || start >= uint.MaxValue)
        {
            var position = output.Position;
            w.Write(End64Signature); w.Write(44L); w.Write((ushort)45); w.Write((ushort)45); w.Write(0); w.Write(0);
            w.Write(count); w.Write(count); w.Write(size); w.Write(start);
            w.Write(Locator64Signature); w.Write(0); w.Write(position); w.Write(1);
        }
        w.Write(EndSignature); w.Write(0);
        w.Write((ushort)Math.Min(count, ushort.MaxValue)); w.Write((ushort)Math.Min(count, ushort.MaxValue));
        w.Write((uint)Math.Min(size, uint.MaxValue)); w.Write((uint)Math.Min(start, uint.MaxValue));
        w.Write((ushort)comment.Length); w.Write(comment);
    }

    private static byte[] ReadAt(FileStream file, long position, int length)
    {
        if (position < 0 || position + length > file.Length) throw Unsupported("its directory is damaged");
        var data = new byte[length];
        file.Position = position;
        file.ReadExactly(data);
        return data;
    }

    private static ArchiveException Unsupported(string reason) => new($"This zip cannot be modified: {reason}.");
    private static ushort U16(byte[] b, int at) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(at));
    private static uint U32(byte[] b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
    private static ulong U64(byte[] b, int at) => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(at));
}
