using System.Buffers.Binary;
using ICSharpCode.SharpZipLib.Zip.Compression;

namespace PackIt.Core;

/// <summary>
/// Finds the files in a damaged zip. Each file has a header of its own, so the list at the end of the zip is not needed. Files that are
/// not encrypted are only saved if their checksum is right.
/// </summary>
internal static class ZipRepair
{
    private const int LocalSize = 30, CentralSize = 46, Zip64 = 1, AesField = 0x9901, UnicodeName = 0x7075;
    private const int IsEncrypted = 1, SizesFollow = 8, IsUtf8 = 0x800;
    private static ReadOnlySpan<byte> LocalSignature => "PK\x3\x4"u8;
    private static ReadOnlySpan<byte> CentralSignature => "PK\x1\x2"u8;
    private static ReadOnlySpan<byte> DescriptorSignature => "PK\x7\x8"u8;

    /// <summary>What a header says about a file. Both kinds of headers say the same.</summary>
    /// <param name="Packed">The size of the data in the zip, or null if that comes after the data.</param>
    private sealed record Entry(string Name, int Flags, int Method, uint Crc, long? Packed, long Size, long Place, byte[] Header);

    private sealed record Saved(long Length, uint Crc, long Packed, long Size);

    public static RepairResult Repair(ArchiveFile file, Stream output, ProgressTracker tracker)
    {
        using var zip = file.Open();
        tracker.Expect(zip.Length);
        var (known, lost) = ReadLists(zip, tracker);
        var (central, names) = (new MemoryStream(), new HashSet<string>(StringComparer.Ordinal));
        long count = 0, files = 0, isUnchecked = 0;
        for (var at = Find(zip, 0, LocalSignature, tracker); at >= 0;)
        {
            var header = Read(zip, at, LocalSize);
            var entry = ReadHeader(zip, at, isCentral: false);
            var listed = known.GetValueOrDefault(at);
            // The list at the end says the same once more. Either of both can be damaged.
            var agreed = entry is null || listed is null ? entry : entry with { Flags = listed.Flags, Method = listed.Method };
            var saved = agreed is null ? null : Check(zip, at, agreed, listed, tracker);
            if (saved is null && entry is not null && listed is not null && ((entry.Flags | listed.Flags) & IsEncrypted) == 0 && Check(zip, at, entry, null, tracker) is { } other) (saved, listed) = (other, null);
            else entry = agreed;
            if (entry is null || saved is null)
            {
                if ((listed ?? entry)?.Name is { } name && !names.Contains(name)) lost.Add(name);
                // What is inside a damaged file can look like a file too, if it is a zip itself.
                var next = listed is null ? at + 4 : known.Keys.Where(k => k > at).DefaultIfEmpty(zip.Length).Min();
                at = Find(zip, next, LocalSignature, tracker);
                continue;
            }
            tracker.StartFile(entry.Name);
            var place = output.Position;
            output.Write(listed is null ? entry.Header : MakeLocal(entry, listed));
            Copy(zip, at + entry.Header.Length, saved.Length - entry.Header.Length, output);
            central.Write(ZipMerger.WithOffset(listed?.Header ?? MakeCentral(entry, saved), place));
            names.Add(entry.Name);
            count++;
            if (!entry.Name.EndsWith('/')) files++;
            if ((entry.Flags & IsEncrypted) != 0) isUnchecked++;
            tracker.Add(0);
            at = Find(zip, at + saved.Length, LocalSignature, tracker);
        }
        var start = output.Position;
        central.WriteTo(output);
        ZipMerger.WriteEnd(output, count, central.Length, start, []);
        List<string> warnings = [];
        if (known.Count == 0) warnings.Add(T("The list of files at the end of this archive is gone. If the archive ends too early, files that came after that are lost, and their names are not known."));
        if (isUnchecked > 0) warnings.Add(T("Files with a password could not be checked. Test the new archive to find out whether they are all right."));
        return new RepairResult((int)files, [.. lost.Where(l => !l.EndsWith('/') && !names.Contains(l)).Distinct()], warnings.Count == 0 ? null : string.Join(' ', warnings));
    }

    /// <summary>Looks for lists of files anywhere in the zip. Only those are believed that are right about at least one file.</summary>
    private static (Dictionary<long, Entry> Known, List<string> Lost) ReadLists(Stream zip, ProgressTracker tracker)
    {
        var (known, lost) = (new Dictionary<long, Entry>(), new List<string>());
        for (var at = Find(zip, 0, CentralSignature, tracker, isCounted: true); at >= 0; at = Find(zip, at, CentralSignature, tracker, isCounted: true))
        {
            var (right, wrong) = (new List<Entry>(), new List<Entry>());
            while (ReadHeader(zip, at, isCentral: true) is { } entry)
            {
                var isThere = entry.Place < at && Read(zip, entry.Place, LocalSize) is { } local && local.AsSpan().StartsWith(LocalSignature)
                    && ReadHeader(zip, entry.Place, isCentral: false) is { } other && other.Name == entry.Name;
                (isThere ? right : wrong).Add(entry);
                at += entry.Header.Length;
                tracker.Check();
            }
            if (right.Count == 0) at += wrong.Count == 0 ? 4 : 0;
            else
            {
                foreach (var entry in right) known[entry.Place] = entry;
                lost.AddRange(wrong.Select(w => w.Name));
            }
        }
        return (known, lost);
    }

    /// <summary>Reads a header of one of both kinds. Returns null if it cannot be one.</summary>
    private static Entry? ReadHeader(Stream zip, long at, bool isCentral)
    {
        var size = isCentral ? CentralSize : LocalSize;
        if (Read(zip, at, size) is not { } start || !start.AsSpan().StartsWith(isCentral ? CentralSignature : LocalSignature)) return null;
        var shift = isCentral ? 2 : 0; // there is one more field at the start of the list's kind
        int flags = U16(start, 6 + shift), method = U16(start, 8 + shift), nameLength = U16(start, 26 + shift), extraLength = U16(start, 28 + shift);
        var crc = U32(start, 14 + shift);
        long packed = U32(start, 18 + shift), unpacked = U32(start, 22 + shift), place = isCentral ? U32(start, 42) : at;
        if (method > 99 || nameLength is 0 or > 8192 || start[4 + shift] > 90) return null;
        var length = size + nameLength + extraLength + (isCentral ? U16(start, 32) : 0);
        if (Read(zip, at, length) is not { } header) return null;
        var name = header[size..(size + nameLength)];
        if (name.Any(b => b < 32)) return null;

        ReadOnlySpan<byte> extra = header.AsSpan(size + nameLength, extraLength), large = [];
        for (; extra.Length >= 4 && extra.Length >= 4 + U16(extra, 2); extra = extra[(4 + U16(extra, 2))..])
            if (U16(extra, 0) == Zip64) large = extra.Slice(4, U16(extra, 2));
        if (unpacked == uint.MaxValue && !Next(ref large, ref unpacked) || packed == uint.MaxValue && !Next(ref large, ref packed) || place == uint.MaxValue && !Next(ref large, ref place)) return null;
        var isKnown = isCentral || (flags & SizesFollow) == 0;
        // The same letters give the same text here, which is all that matters for comparing. For showing, UTF-8 is most often right.
        return new Entry(System.Text.Encoding.UTF8.GetString(name).Replace('\\', '/'), flags, method, crc, isKnown ? packed : null, unpacked, place, header);

        static bool Next(ref ReadOnlySpan<byte> large, ref long value)
        {
            if (large.Length < 8) return false;
            value = BinaryPrimitives.ReadInt64LittleEndian(large);
            large = large[8..];
            return value >= 0;
        }
    }

    /// <summary>Checks the data of a file. Returns null if it is damaged.</summary>
    private static Saved? Check(Stream zip, long at, Entry local, Entry? listed, ProgressTracker tracker)
    {
        var (start, entry) = (at + local.Header.Length, listed ?? local);
        var isEncrypted = (local.Flags & IsEncrypted) != 0;
        if (entry.Packed is null && local.Method == 8 && !isEncrypted)
        {
            // Deflate tells itself where it ends.
            var (crc, packed, size) = Inflate(zip, start, zip.Length - start, tracker);
            return packed < 0 || FindDescriptor(zip, start + packed, crc, packed, size) is not { } descriptor ? null : new Saved(start + packed + descriptor - at, crc, packed, size);
        }
        if (entry.Packed is not { } length)
        {
            // The sizes are after the data, in a record that has to agree with where it is.
            for (var end = Find(zip, start, DescriptorSignature, tracker); end >= 0; end = Find(zip, end + 4, DescriptorSignature, tracker))
            {
                if (Read(zip, end, 16) is not { } d || U32(d, 8) != end - start) continue;
                if (isEncrypted || IsRight(zip, start, local.Method, end - start, U32(d, 12), U32(d, 4), tracker)) return new Saved(end + 16 - at, U32(d, 4), end - start, U32(d, 12));
            }
            return null;
        }
        if (length > zip.Length - start) return null;
        var after = (local.Flags & SizesFollow) == 0 ? 0 : FindDescriptor(zip, start + length, entry.Crc, length, entry.Size) ?? 0;
        var result = new Saved(start + length + after - at, entry.Crc, length, entry.Size);
        if (!isEncrypted && local.Method is 0 or 8 or 12 or 20 or 93) return IsRight(zip, start, local.Method, length, entry.Size, entry.Crc, tracker) ? result : null;
        // There is no way to look inside, but at least it has to be followed by something of a zip.
        return start + length + after == zip.Length || Read(zip, start + length + after, 2) is [(byte)'P', (byte)'K'] ? result : null;
    }

    /// <summary>How long the record after the data is, with or without a signature, and with sizes of 4 or 8 bytes. Null if there is none.</summary>
    private static int? FindDescriptor(Stream zip, long at, uint crc, long packed, long size)
    {
        foreach (var signature in new[] { 4, 0 })
            foreach (var wide in new[] { false, true })
            {
                var length = signature + (wide ? 20 : 12);
                if (Read(zip, at, length) is not { } d || (signature == 4 && !d.AsSpan().StartsWith(DescriptorSignature)) || U32(d, signature) != crc) continue;
                if (wide ? BinaryPrimitives.ReadInt64LittleEndian(d.AsSpan(signature + 4)) == packed && BinaryPrimitives.ReadInt64LittleEndian(d.AsSpan(signature + 12)) == size
                        : U32(d, signature + 4) == (uint)packed && U32(d, signature + 8) == (uint)size) return length;
            }
        return null;
    }

    private static bool IsRight(Stream zip, long start, int method, long packed, long size, uint expected, ProgressTracker tracker)
    {
        if (method == 8) return Inflate(zip, start, packed, tracker) == (expected, packed, size);
        try
        {
            zip.Position = start;
            using var contents = ZipEntryData.Unpack(new PartStream(zip, packed), method);
            var (crc, total, buffer) = (new ICSharpCode.SharpZipLib.Checksum.Crc32(), 0L, new byte[64 * 1024]);
            for (int read; total <= size && (read = contents.Read(buffer, 0, buffer.Length)) > 0; total += read)
            {
                crc.Update(new ArraySegment<byte>(buffer, 0, read));
                tracker.Check();
            }
            return total == size && (uint)crc.Value == expected;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or UnauthorizedAccessException)) { return false; } // whatever damaged data leads to
    }

    /// <summary>Unpacks Deflate. The packed size is -1 if the data is damaged.</summary>
    private static (uint Crc, long Packed, long Size) Inflate(Stream zip, long start, long most, ProgressTracker tracker)
    {
        var (inflater, crc) = (new Inflater(noHeader: true), new ICSharpCode.SharpZipLib.Checksum.Crc32());
        byte[] input = new byte[64 * 1024], output = new byte[64 * 1024];
        zip.Position = start;
        try
        {
            while (!inflater.IsFinished)
            {
                var count = inflater.Inflate(output);
                crc.Update(new ArraySegment<byte>(output, 0, count));
                if (count > 0 || inflater.IsFinished) continue;
                if (!inflater.IsNeedingInput) return (0, -1, 0);
                tracker.Check();
                var read = zip.Read(input, 0, (int)Math.Min(input.Length, most));
                if (read == 0) return (0, -1, 0);
                most -= read;
                inflater.SetInput(input, 0, read);
            }
            return ((uint)crc.Value, inflater.TotalIn, inflater.TotalOut);
        }
        catch (Exception ex) when (ex is not (IOException or OperationCanceledException or UnauthorizedAccessException)) { return (0, -1, 0); } // whatever damaged data leads to
    }

    /// <summary>The header before the data, but with what the list at the end says. Programs refuse a file if the two do not agree.</summary>
    private static byte[] MakeLocal(Entry entry, Entry listed)
    {
        var header = entry.Header.ToArray();
        listed.Header.AsSpan(6, 10).CopyTo(header.AsSpan(4)); // version, flags, method, time and date
        var large = -1;
        for (var at = LocalSize + U16(header, 26); at + 4 <= header.Length && at + 4 + U16(header, at + 2) <= header.Length; at += 4 + U16(header, at + 2))
            if (U16(header, at) == Zip64 && U16(header, at + 2) >= 16) large = at + 4;
        if ((listed.Flags & SizesFollow) != 0)
        {
            // Zeros here, or what comes after the data.
            for (var at = 14; at < 26; at += 4)
                if (U32(header, at) is not (0 or uint.MaxValue) and var value && value != U32(listed.Header, at + 2)) BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(at), large < 0 || at == 14 ? 0 : uint.MaxValue);
            return header;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(14), listed.Crc);
        if (entry.Packed == listed.Packed && entry.Size == listed.Size) return header;
        if (large >= 0)
        {
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(large), listed.Size);
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(large + 8), listed.Packed!.Value);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(18), large >= 0 ? uint.MaxValue : (uint)Math.Min(listed.Packed!.Value, uint.MaxValue));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(22), large >= 0 ? uint.MaxValue : (uint)Math.Min(listed.Size, uint.MaxValue));
        return header;
    }

    /// <summary>Makes what the list at the end says about a file.</summary>
    private static byte[] MakeCentral(Entry entry, Saved saved)
    {
        var local = entry.Header;
        var nameLength = U16(local, 26);
        var extra = new MemoryStream();
        var isLarge = saved.Packed >= uint.MaxValue || saved.Size >= uint.MaxValue;
        if (isLarge)
        {
            List<byte> sizes = [];
            if (saved.Size >= uint.MaxValue) sizes.AddRange(BitConverter.GetBytes(saved.Size));
            if (saved.Packed >= uint.MaxValue) sizes.AddRange(BitConverter.GetBytes(saved.Packed));
            extra.Write([Zip64, 0, (byte)sizes.Count, 0, .. sizes]);
        }
        // Other fields have another form here, or are about details such as the exact time.
        for (var rest = local.AsSpan(LocalSize + nameLength); rest.Length >= 4 && rest.Length >= 4 + U16(rest, 2); rest = rest[(4 + U16(rest, 2))..])
            if (U16(rest, 0) is AesField or UnicodeName) extra.Write(rest[..(4 + U16(rest, 2))]);

        var name = local.AsSpan(LocalSize, nameLength);
        // Old names with accents that are valid UTF-8 come from Linux and macOS. Marking them so gets them read like that.
        var isFromUnix = (entry.Flags & IsUtf8) == 0 && !System.Text.Ascii.IsValid(name) && System.Text.Unicode.Utf8.IsValid(name);
        var header = new byte[CentralSize];
        CentralSignature.CopyTo(header);
        (header[4], header[5]) = ((byte)Math.Max(local[4], isLarge ? 45 : 20), (byte)(isFromUnix ? 3 : 0));
        local.AsSpan(4, 10).CopyTo(header.AsSpan(6)); // version, flags, method, time and date
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), saved.Crc);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), (uint)Math.Min(saved.Packed, uint.MaxValue));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), (uint)Math.Min(saved.Size, uint.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(28), (ushort)nameLength);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(30), (ushort)extra.Length);
        header[38] = (byte)(entry.Name.EndsWith('/') ? FileAttributes.Directory : FileAttributes.Archive);
        return [.. header, .. name, .. extra.ToArray()];
    }

    private static void Copy(Stream from, long at, long length, Stream to)
    {
        var buffer = new byte[128 * 1024];
        from.Position = at;
        while (length > 0)
        {
            var read = from.Read(buffer, 0, (int)Math.Min(length, buffer.Length));
            if (read == 0) throw Damaged.EndsTooEarly();
            to.Write(buffer, 0, read);
            length -= read;
        }
    }

    /// <summary>Returns null if there are not that many bytes.</summary>
    private static byte[]? Read(Stream zip, long at, int length)
    {
        if (at < 0 || at > zip.Length - length) return null;
        var bytes = new byte[length];
        zip.Position = at;
        zip.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>Finds the next place with these four bytes, or -1.</summary>
    private static long Find(Stream zip, long from, ReadOnlySpan<byte> signature, ProgressTracker tracker, bool isCounted = false)
    {
        var buffer = new byte[256 * 1024];
        while (from < zip.Length)
        {
            zip.Position = from;
            var read = zip.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            var found = buffer.AsSpan(0, read).IndexOf(signature);
            var step = found >= 0 ? found : read < buffer.Length ? read : read - 3; // the signature can lie across the end
            if (isCounted) tracker.Add(step);
            else tracker.Check();
            from += step;
            if (found >= 0) return from;
            if (read < buffer.Length) break;
        }
        return -1;
    }

    private static int U16(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);
    private static uint U32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
}
