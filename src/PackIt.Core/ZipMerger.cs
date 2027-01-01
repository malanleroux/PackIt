using System.Buffers.Binary;
using System.Text;

namespace PackIt.Core;

/// <summary>
/// Combines entries of existing zips into a new one by copying them byte for byte. Nothing is recompressed or
/// decrypted, so no password is needed and every compression method survives. An entry can get another name on the way.
/// </summary>
internal static class ZipMerger
{
    private const uint EndSignature = 0x06054b50, End64Signature = 0x06064b50, Locator64Signature = 0x07064b50;
    private const uint CentralSignature = 0x02014b50, LocalSignature = 0x04034b50;

    private const int LocalSize = 30, CentralSize = 46; // of a header, without the name and what comes after it

    private sealed record Entry(string Name, string Comment, byte[] Header, long Offset, long Length);

    private sealed record Contents(List<Entry> Entries, byte[] Comment);

    /// <summary>Writes the entries of <paramref name="zip"/>, then all of <paramref name="added"/>.</summary>
    /// <param name="newPath">See <see cref="Changes.NewPath"/>. It is for the entries of the first zip.</param>
    public static void Merge(ArchiveFile zip, ArchiveFile? added, Func<string, string?> newPath, string outputPath, ProgressTracker tracker)
    {
        var central = new MemoryStream();
        long count = 0;
        using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var comment = CopyEntries(zip, newPath);
        if (added is not null) CopyEntries(added, path => path);

        var start = output.Position;
        central.Position = 0;
        central.CopyTo(output);
        WriteEnd(output, count, central.Length, start, comment);

        byte[] CopyEntries(ArchiveFile file, Func<string, string?> pathOf)
        {
            using var input = file.Open();
            var contents = Read(input, file);
            var buffer = new byte[128 * 1024];
            foreach (var entry in contents.Entries)
            {
                tracker.StartFile(entry.Name);
                var (path, header, left) = (SafePath.Normalize(entry.Name), entry.Header, entry.Length);
                if (pathOf(path) is not { } wanted) continue;
                var newOffset = output.Position;
                input.Position = entry.Offset;
                if (wanted != path)
                {
                    var name = entry.Name[^1] is '/' or '\\' ? wanted + "/" : wanted;
                    var local = ReadAt(input, entry.Offset, LocalSize);
                    local = ReadAt(input, entry.Offset, LocalSize + U16(local, 26) + U16(local, 28));
                    output.Write(WithName(local, LocalSize, name, null));
                    left -= local.Length;
                    header = WithName(header, CentralSize, name, entry.Comment);
                }
                while (left > 0)
                {
                    var n = input.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
                    if (n == 0) throw new EndOfStreamException(T("The archive is damaged: it ends too early."));
                    output.Write(buffer, 0, n);
                    left -= n;
                    tracker.Add(n);
                }
                central.Write(WithOffset(header, newOffset));
                count++;
            }
            return contents.Comment;
        }
    }

    private static Contents Read(Stream file, ArchiveFile archive)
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
        var pos = 0;
        while (headers.Count < count)
        {
            if (pos + CentralSize > directory.Length || U32(directory, pos) != CentralSignature) throw Unsupported("its directory is damaged");
            var length = CentralSize + U16(directory, pos + 28) + U16(directory, pos + 30) + U16(directory, pos + 32);
            if (pos + length > directory.Length) throw Unsupported("its directory is damaged");
            var header = directory.AsSpan(pos, length).ToArray();
            headers.Add((header, GetOffset(header)));
            pos += length;
        }
        // The rest would be lost.
        if (pos + 4 <= directory.Length && U32(directory, pos) == CentralSignature) throw Unsupported("it has more files than it says");

        // Each entry's data runs until the next entry begins. That covers optional trailing data descriptors.
        var bounds = headers.Select(h => h.Offset).Append(start).Order().ToArray();
        for (var i = 1; i < bounds.Length; i++)
            if (bounds[i] == bounds[i - 1]) throw Unsupported("entries overlap");

        // The names come from where the listing gets them, so both always agree.
        using var zip = ZipSource.OpenZip(archive, null, default);
        if (zip.Count != headers.Count) throw Unsupported("its directory is damaged");
        var entries = new List<Entry>(headers.Count);
        for (var i = 0; i < headers.Count; i++)
        {
            var (header, offset) = headers[i];
            if (offset < 0 || offset + LocalSize > start || U32(ReadAt(file, offset, 4), 0) != LocalSignature)
                throw Unsupported("an entry is damaged");
            var next = bounds[Array.BinarySearch(bounds, offset) + 1];
            entries.Add(new Entry(ZipNames.NameOf(zip[i]), ZipNames.CommentOf(zip[i]), header, offset, next - offset));
        }
        return new Contents(entries, tail.AsSpan(end + 22).ToArray());
    }

    /// <summary>Puts another name into a header. Names with other than plain letters are UTF-8 from then on, and so is the comment.</summary>
    /// <param name="size">Of the fixed part, which tells the two kinds of headers apart.</param>
    private static byte[] WithName(byte[] header, int size, string name, string? comment)
    {
        const int utf8 = 0x800, unicodeName = 0x7075, unicodeComment = 0x6375;
        var at = size == CentralSize ? (Flags: 8, Name: 28, Extra: 30) : (Flags: 6, Name: 26, Extra: 28);
        int flags = U16(header, at.Flags);
        var extra = header.AsSpan(size + U16(header, at.Name), U16(header, at.Extra));
        var (newName, rest) = (Encoding.UTF8.GetBytes(name), header[(size + U16(header, at.Name) + extra.Length)..]);
        if (newName.Length > ushort.MaxValue) throw new ArchiveException(T("This name is too long."));
        if (newName.Length != name.Length && (flags & utf8) == 0)
        {
            flags |= utf8;
            if (!string.IsNullOrEmpty(comment)) rest = Encoding.UTF8.GetBytes(comment);
        }

        // These repeat the old name or comment for programs that know them, and would win from the new ones.
        var kept = new MemoryStream();
        for (var pos = 0; pos < extra.Length;)
        {
            var length = pos + 4 <= extra.Length ? Math.Min(4 + BinaryPrimitives.ReadUInt16LittleEndian(extra[(pos + 2)..]), extra.Length - pos) : extra.Length - pos;
            if (length < 4 || BinaryPrimitives.ReadUInt16LittleEndian(extra[pos..]) is not (unicodeName or unicodeComment)) kept.Write(extra.Slice(pos, length));
            pos += length;
        }

        byte[] result = [.. header.AsSpan(0, size), .. newName, .. kept.ToArray(), .. rest];
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(at.Flags), (ushort)flags);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(at.Name), (ushort)newName.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(at.Extra), (ushort)kept.Length);
        if (size == CentralSize) BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(32), checked((ushort)rest.Length));
        return result;
    }

    /// <summary>Finds the zip64 extra field: its start within the header and its total length, or (-1, 0).</summary>
    private static (int Start, int Length) FindZip64(byte[] header)
    {
        var pos = CentralSize + U16(header, 28);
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

    /// <summary>Gives a header of the list at the end another place to point to.</summary>
    public static byte[] WithOffset(byte[] header, long offset)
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
        var extraStart = CentralSize + U16(header, 28);
        var cut = start < 0 ? extraStart : start;
        byte[] result = [.. header.AsSpan(0, cut), .. field, .. header.AsSpan(cut + length)];
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(30), checked((ushort)(U16(header, 30) - length + field.Length)));
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(34), 0); // disk number
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(42), big ? uint.MaxValue : (uint)offset);
        return result;
    }

    public static void WriteEnd(Stream output, long count, long size, long start, byte[] comment)
    {
        using var w = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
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

    private static byte[] ReadAt(Stream file, long position, int length)
    {
        if (position < 0 || position + length > file.Length) throw Unsupported("its directory is damaged");
        var data = new byte[length];
        file.Position = position;
        file.ReadExactly(data);
        return data;
    }

    private static ArchiveException Unsupported(string reason) => new(T("This zip cannot be changed, because it is damaged or unusual. You can extract it and make a new one."), new InvalidDataException(reason));
    private static ushort U16(byte[] b, int at) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(at));
    private static uint U32(byte[] b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
    private static ulong U64(byte[] b, int at) => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(at));
}
