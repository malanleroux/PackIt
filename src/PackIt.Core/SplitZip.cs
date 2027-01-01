using System.Buffers.Binary;

namespace PackIt.Core;

/// <summary>
/// A zip in several files says for each entry in which file it starts, and where in that file. This makes a list of the entries that is
/// right for all the files behind each other, so that they can be read as one zip.
/// </summary>
internal static class SplitZip
{
    private const int EndSize = 22, End64Size = 56, LocatorSize = 20, HeaderSize = 46;
    private const uint EndSignature = 0x06054b50, End64Signature = 0x06064b50, LocatorSignature = 0x07064b50, HeaderSignature = 0x02014b50;

    /// <summary>In how many files a zip is, according to the last one of them. Null if that is damaged.</summary>
    public static long? CountFiles(string last)
    {
        using var zip = new JoinedStream([last], [], default);
        var tail = Read(zip, Math.Max(0, zip.Length - EndSize - ushort.MaxValue), zip.Length);
        if (FindEnd(tail) is not (>= 0 and var end)) return null;
        var endAt = zip.Length - tail.Length + end;
        return endAt >= LocatorSize && Read(zip, endAt - LocatorSize, endAt) is var locator && U32(locator, 0) == LocatorSignature ? U32(locator, 16) : U16(tail, end + 4) + 1;
    }

    /// <summary>
    /// Some programs put more than 65,535 files in a zip, although it then needs a second record to tell how many. Without that, the number
    /// starts again at zero. With exactly as many, the number looks as if there is a second record.
    /// </summary>
    public static bool HasMoreThanItSays(string path)
    {
        const int most = ushort.MaxValue;
        if (!File.Exists(path) || new FileInfo(path).Length < most * (HeaderSize + 1L)) return false;
        using var zip = new JoinedStream([path], [], default);
        if (!Read(zip, 0, 2).AsSpan().SequenceEqual("PK"u8)) return false;
        var tail = Read(zip, zip.Length - EndSize - most, zip.Length);
        if (FindEnd(tail) is not (>= 0 and var end) || U16(tail, end + 4) != 0) return false;
        var endAt = zip.Length - tail.Length + end;
        var isFull = U16(tail, end + 10) == most;
        if (isFull && U32(Read(zip, endAt - LocatorSize, endAt), 0) == LocatorSignature) return false;
        long size = U32(tail, end + 12), start = U32(tail, end + 16);
        if (size <= (long)most * HeaderSize || size > int.MaxValue || start + size > zip.Length) return false;
        var directory = Read(zip, start, start + size);
        var at = 0;
        for (var i = 0; i < U16(tail, end + 10); i++)
        {
            if (at + HeaderSize > directory.Length || U32(directory, at) != HeaderSignature) return false;
            at += HeaderSize + U16(directory, at + 28) + U16(directory, at + 30) + U16(directory, at + 32);
        }
        return (isFull && at == directory.Length) || at + HeaderSize <= directory.Length && U32(directory, at) == HeaderSignature;
    }

    private static int FindEnd(byte[] tail)
    {
        var end = tail.Length - EndSize;
        while (end >= 0 && !(U32(tail, end) == EndSignature && end + EndSize + U16(tail, end + 20) == tail.Length)) end--;
        return end;
    }

    /// <summary>The new list, which has to come after the last file.</summary>
    public static byte[] MakeDirectory(IReadOnlyList<string> parts)
    {
        using var zip = new JoinedStream(parts, [], default);
        var last = zip.StartOf(parts.Count - 1);
        var tail = Read(zip, Math.Max(last, zip.Length - EndSize - ushort.MaxValue), zip.Length);
        var end = FindEnd(tail);
        if (end < 0) throw Damaged.Archive();
        // The files are numbered from zero, so the last number tells how many there should be.
        long disks = U16(tail, end + 4) + 1, count = U16(tail, end + 10), size = U32(tail, end + 12), disk = U16(tail, end + 6), start = U32(tail, end + 16);
        var endAt = zip.Length - tail.Length + end;
        if (endAt >= LocatorSize && Read(zip, endAt - LocatorSize, endAt) is var locator && U32(locator, 0) == LocatorSignature)
        {
            disks = U32(locator, 16);
            var at = Start(U32(locator, 4)) + (long)U64(locator, 8);
            var end64 = Read(zip, at, at + End64Size);
            if (U32(end64, 0) != End64Signature) throw Damaged.Archive();
            (disk, count, size, start) = (U32(end64, 20), (long)U64(end64, 32), (long)U64(end64, 40), (long)U64(end64, 48));
        }
        if (disks > parts.Count) throw SplitFiles.Missing(Path.ChangeExtension(parts[^1], $".z{parts.Count:D2}"));
        if (size is < 0 or > int.MaxValue) throw Damaged.Archive();

        start += Start(disk);
        var directory = Read(zip, start, start + size);
        var result = new MemoryStream();
        var found = 0L;
        for (var at = 0; found < count || (at + 4 <= directory.Length && U32(directory, at) == HeaderSignature); found++) // see HasMoreThanItSays
        {
            if (at + HeaderSize > directory.Length || U32(directory, at) != HeaderSignature) throw Damaged.Archive();
            var (name, extra, comment) = (U16(directory, at + 28), U16(directory, at + 30), U16(directory, at + 32));
            var length = HeaderSize + name + extra + comment;
            if (at + length > directory.Length) throw Damaged.Archive();
            WriteEntry(result, directory.AsSpan(at, length), name, extra);
            at += length;
        }
        WriteEnd(result, zip.Length, found);
        return result.ToArray();

        long Start(long number) => number < parts.Count ? zip.StartOf((int)number) : throw Damaged.Archive();

        void WriteEntry(Stream output, Span<byte> header, int name, int extra)
        {
            // What does not fit in the header is in a field behind it: both sizes, the place and the number of the file, in this order.
            var (fields, other) = (new List<ulong>(), new MemoryStream());
            var large = ReadOnlySpan<byte>.Empty;
            for (var rest = (ReadOnlySpan<byte>)header.Slice(HeaderSize + name, extra); rest.Length >= 4;)
            {
                var fieldSize = Math.Min(4 + U16(rest, 2), rest.Length);
                if (U16(rest, 0) == 1) large = rest[4..fieldSize];
                else other.Write(rest[..fieldSize]);
                rest = rest[fieldSize..];
            }
            foreach (var at in new[] { 24, 20 })
                if (U32(header, at) == uint.MaxValue) fields.Add(Next(ref large));
            long place = U32(header, 42) == uint.MaxValue ? (long)Next(ref large) : U32(header, 42), number = U16(header, 34);
            if (number == ushort.MaxValue) number = large.Length >= 4 ? U32(large, 0) : throw Damaged.Archive();
            place += Start(number);

            BinaryPrimitives.WriteUInt16LittleEndian(header[34..], 0);
            BinaryPrimitives.WriteUInt32LittleEndian(header[42..], (uint)Math.Min(place, uint.MaxValue));
            if (place >= uint.MaxValue) fields.Add((ulong)place);
            BinaryPrimitives.WriteUInt16LittleEndian(header[30..], checked((ushort)(other.Length + (fields.Count == 0 ? 0 : 4 + 8 * fields.Count))));
            output.Write(header[..(HeaderSize + name)]);
            if (fields.Count > 0) output.Write([1, 0, (byte)(8 * fields.Count), 0, .. fields.SelectMany(BitConverter.GetBytes)]);
            other.WriteTo(output);
            output.Write(header[(HeaderSize + name + extra)..]);
        }
    }

    private static ulong Next(ref ReadOnlySpan<byte> field)
    {
        if (field.Length < 8) throw Damaged.Archive();
        var value = U64(field, 0);
        field = field[8..];
        return value;
    }

    private static void WriteEnd(MemoryStream output, long start, long count)
    {
        var (size, end) = (output.Length, new byte[End64Size + LocatorSize + EndSize]);
        var span = end.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span, End64Signature);
        BinaryPrimitives.WriteUInt64LittleEndian(span[4..], End64Size - 12);
        span[12] = span[14] = 45; // the version of the format that has this
        BinaryPrimitives.WriteInt64LittleEndian(span[24..], count);
        BinaryPrimitives.WriteInt64LittleEndian(span[32..], count);
        BinaryPrimitives.WriteInt64LittleEndian(span[40..], size);
        BinaryPrimitives.WriteInt64LittleEndian(span[48..], start);
        span = span[End64Size..];
        BinaryPrimitives.WriteUInt32LittleEndian(span, LocatorSignature);
        BinaryPrimitives.WriteInt64LittleEndian(span[8..], start + size);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], 1);
        span = span[LocatorSize..];
        BinaryPrimitives.WriteUInt32LittleEndian(span, EndSignature);
        span[8..20].Fill(0xFF);
        output.Write(end);
    }

    private static byte[] Read(Stream file, long start, long end)
    {
        if (start < 0 || end < start || end > file.Length) throw Damaged.Archive();
        var bytes = new byte[end - start];
        file.Position = start;
        file.ReadExactly(bytes);
        return bytes;
    }

    private static int U16(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);
    private static uint U32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
    private static ulong U64(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt64LittleEndian(data[at..]);
}
