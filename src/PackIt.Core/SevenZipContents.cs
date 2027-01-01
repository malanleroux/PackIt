using System.Buffers.Binary;
using System.Text;
using SharpCompress.Compressors.LZMA;

namespace PackIt.Core;

/// <summary>A file, or an empty folder, as the header of a .7z file describes it. The times are those of Windows.</summary>
internal sealed record SevenZipFile(string Name, bool HasData, bool IsDirectory, long? Created, long? Accessed, long? Modified, uint? Attributes)
{
    public static SevenZipFile From(InputFile input, bool hasData) => new(input.EntryName.TrimEnd('/'), hasData, input.IsDirectory, null, null,
        input.Modified.ToFileTimeUtc(), (uint)(input.IsDirectory ? FileAttributes.Directory : FileAttributes.Archive));
}

/// <summary>What 7-Zip calls a folder: data that is compressed as one stream, from one or more files.</summary>
internal sealed class SevenZipFolder
{
    /// <summary>How to unpack it, as the header says it.</summary>
    public byte[] Definition = [];

    /// <summary>The sizes after each step of unpacking. Which of them is the last one, only the definition tells.</summary>
    public List<long> UnpackSizes = [];

    public List<long> PackedSizes = [];
    public long Position; // of the packed data in the file
    public bool IsEncrypted;
    public int MainOutput; // the step that gives the contents
    public uint? Crc;
    public readonly List<(SevenZipFile File, long Size, uint? Crc)> Files = [];
}

/// <summary>Reads the whole header of a .7z file, so that the file can be written again with changes.</summary>
internal sealed class SevenZipContents
{
    public const int SignatureSize = 32;

    private const int Most = 1 << 28; // a header of this size would have millions of files

    private readonly Stream _file;
    private readonly string? _password;

    public List<SevenZipFolder> Folders { get; private set; } = [];

    /// <summary>Files without data, and folders.</summary>
    public List<SevenZipFile> Empty { get; } = [];

    /// <summary>Whether the names cannot be seen without the password.</summary>
    public bool IsHeaderEncrypted { get; private set; }

    public SevenZipContents(Stream file, string? password)
    {
        (_file, _password) = (file, password);
        var start = ReadAt(0, SignatureSize);
        if (!start.AsSpan().StartsWith<byte>([0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]) || BinaryPrimitives.ReadUInt32LittleEndian(start.AsSpan(8)) != Checksum.Of(start, 12, 20)) throw Damaged.Archive();
        long offset = BinaryPrimitives.ReadInt64LittleEndian(start.AsSpan(12)), size = BinaryPrimitives.ReadInt64LittleEndian(start.AsSpan(20));
        if (size == 0) return; // an empty archive
        var header = ReadAt(SignatureSize + offset, size);
        if (Checksum.Of(header, 0, header.Length) != BinaryPrimitives.ReadUInt32LittleEndian(start.AsSpan(28))) throw Damaged.Archive();

        var input = new Reader(header);
        for (var type = input.Byte(); type != 1; type = input.Byte())
        {
            if (type != 0x17 || ReadStreams(input) is not [var folder]) throw Damaged.Archive();
            IsHeaderEncrypted |= folder.IsEncrypted;
            header = Unpack(folder);
            if (folder.Crc is { } crc && crc != Checksum.Of(header, 0, header.Length)) throw folder.IsEncrypted ? WrongPassword() : Damaged.Archive();
            input = new Reader(header);
        }
        ReadHeader(input);
    }

    private static ArchivePasswordException WrongPassword() => new(T("The password is wrong, or the archive is damaged."));

    private static ArchiveException Unknown() => new(T("This .7z file uses a feature that PackIt cannot change. You can extract it and make a new one."));

    private byte[] ReadAt(long position, long size)
    {
        if (position < 0 || size is < 0 or > Most || position > _file.Length - size) throw Damaged.EndsTooEarly();
        var bytes = new byte[size];
        _file.Position = position;
        _file.ReadExactly(bytes);
        return bytes;
    }

    private void ReadHeader(Reader input)
    {
        var type = input.Byte();
        if (type == 2) throw Unknown(); // properties of the whole archive, which no program writes
        if (type == 3) throw Unknown(); // data for the header itself
        if (type == 4)
        {
            Folders = ReadStreams(input);
            type = input.Byte();
        }
        if (type == 5)
        {
            ReadFiles(input);
            type = input.Byte();
        }
        if (type != 0) throw Damaged.Archive();
    }

    /// <summary>Reads where the packed data is, how to unpack it, and how to divide it into files.</summary>
    private static List<SevenZipFolder> ReadStreams(Reader input)
    {
        long position = SignatureSize;
        List<long> packed = [];
        List<SevenZipFolder> folders = [];
        var type = input.Byte();
        if (type == 6)
        {
            position += input.Number();
            var count = input.Count();
            for (type = input.Byte(); type != 0; type = input.Byte())
            {
                if (type == 9) for (var i = 0; i < count; i++) packed.Add(input.Number());
                else if (type == 0x0A) input.Checksums(count);
                else throw Damaged.Archive();
            }
            type = input.Byte();
        }
        if (type == 7)
        {
            if (input.Byte() != 0x0B) throw Damaged.Archive();
            var count = input.Count();
            if (input.Byte() != 0) throw Unknown();
            var next = 0;
            for (var i = 0; i < count; i++)
            {
                var (folder, sources, steps) = ReadFolder(input);
                if (next + sources > packed.Count) throw Damaged.Archive();
                folder.PackedSizes = packed.GetRange(next, sources);
                folder.Position = position;
                position = checked(position + folder.PackedSizes.Sum());
                next += sources;
                folder.UnpackSizes = [.. new long[steps]];
                folders.Add(folder);
            }
            if (input.Byte() != 0x0C) throw Damaged.Archive();
            foreach (var folder in folders)
                for (var i = 0; i < folder.UnpackSizes.Count; i++) folder.UnpackSizes[i] = input.Number();
            for (type = input.Byte(); type != 0; type = input.Byte())
            {
                if (type != 0x0A) throw Damaged.Archive();
                var checksums = input.Checksums(folders.Count);
                for (var i = 0; i < folders.Count; i++) folders[i].Crc = checksums[i];
            }
            type = input.Byte();
        }

        // Without more information, each folder is one file.
        var counts = folders.Select(_ => 1).ToList();
        var sizes = folders.Select(f => new List<long>()).ToList();
        var known = folders.Select(f => new List<uint?>()).ToList();
        var hasSizes = false;
        if (type == 8)
        {
            type = input.Byte();
            if (type == 0x0D)
            {
                for (var i = 0; i < folders.Count; i++) counts[i] = input.Count();
                type = input.Byte();
            }
            ReadSizes(type == 9);
            if (type == 9) type = input.Byte();
            hasSizes = true;
            for (; type != 0; type = input.Byte())
            {
                if (type != 0x0A) throw Damaged.Archive();
                // The checksum of a folder with one file is that of the file.
                var missing = Enumerable.Range(0, folders.Count).Where(i => counts[i] != 1 || folders[i].Crc is null).ToList();
                var checksums = input.Checksums(missing.Sum(i => counts[i]));
                var at = 0;
                foreach (var i in missing) for (var j = 0; j < counts[i]; j++) known[i].Add(checksums[at++]);
            }
            type = input.Byte();
        }
        if (type != 0) throw Damaged.Archive();
        if (!hasSizes) ReadSizes(false);

        for (var i = 0; i < folders.Count; i++)
        {
            if (known[i].Count == 0) known[i].AddRange(counts[i] == 1 ? [folders[i].Crc] : new uint?[counts[i]]);
            for (var j = 0; j < counts[i]; j++) folders[i].Files.Add((null!, sizes[i][j], known[i][j])); // the files follow
        }
        return folders;

        void ReadSizes(bool areThere)
        {
            for (var i = 0; i < folders.Count; i++)
            {
                var left = folders[i].UnpackSizes[folders[i].MainOutput];
                for (var j = 0; j < counts[i]; j++)
                {
                    // The last one is what is left.
                    var size = j == counts[i] - 1 ? left : areThere ? input.Number() : throw Damaged.Archive();
                    if (size > left) throw Damaged.Archive();
                    left -= size;
                    sizes[i].Add(size);
                }
            }
        }
    }

    private static (SevenZipFolder Folder, int Sources, int Steps) ReadFolder(Reader input)
    {
        var start = input.Position;
        var folder = new SevenZipFolder();
        int ins = 0, outs = 0;
        var steps = input.Count(32);
        for (var i = 0; i < steps; i++)
        {
            var flags = input.Byte();
            if ((flags & 0xC0) != 0) throw Unknown();
            var id = input.Bytes(flags & 15);
            folder.IsEncrypted |= id is [0x06, 0xF1, 0x07, 0x01];
            ins += (flags & 0x10) != 0 ? input.Count(32) : 1;
            outs += (flags & 0x10) != 0 ? input.Count(32) : 1;
            if ((flags & 0x20) != 0) input.Bytes(input.Count());
        }
        var used = new HashSet<int>();
        for (var i = 0; i < outs - 1; i++)
        {
            input.Count();
            used.Add(input.Count());
        }
        folder.MainOutput = Enumerable.Range(0, outs).FirstOrDefault(i => !used.Contains(i));
        var sources = ins - (outs - 1);
        if (outs < 1 || sources < 1) throw Damaged.Archive();
        if (sources > 1) for (var i = 0; i < sources; i++) input.Count();
        folder.Definition = input.Since(start);
        return (folder, sources, outs);
    }

    private void ReadFiles(Reader input)
    {
        var count = input.Count();
        bool[] isEmpty = new bool[count], isEmptyFile = [];
        string[] names = [];
        long?[] created = new long?[count], accessed = new long?[count], modified = new long?[count];
        var attributes = new uint?[count];
        for (var type = input.Byte(); type != 0; type = input.Byte())
        {
            var property = new Reader(input.Bytes(input.Count(Most)));
            switch (type)
            {
                case 0x0E: isEmpty = property.Bits(count); break;
                case 0x0F: isEmptyFile = property.Bits(isEmpty.Count(e => e)); break;
                case 0x11:
                    ThrowIfElsewhere(property);
                    names = Encoding.Unicode.GetString(property.Rest()).Split('\0');
                    if (names.Length != count + 1) throw Damaged.Archive();
                    break;
                case 0x12: created = ReadTimes(property); break;
                case 0x13: accessed = ReadTimes(property); break;
                case 0x14: modified = ReadTimes(property); break;
                case 0x15:
                    var known = property.OptionalBits(count);
                    ThrowIfElsewhere(property);
                    for (var i = 0; i < count; i++) if (known[i]) attributes[i] = property.UInt32();
                    break;
                case 0x19: break; // only fills up space
                default: throw Unknown(); // such as marks for deleted files
            }
        }
        if (names.Length == 0 && count > 0) throw Unknown();

        var places = Folders.SelectMany(f => Enumerable.Range(0, f.Files.Count).Select(i => (Folder: f, Index: i))).GetEnumerator();
        for (int i = 0, empty = 0; i < count; i++)
        {
            var isFolder = isEmpty[i] && !(empty < isEmptyFile.Length && isEmptyFile[empty]);
            if (isEmpty[i]) empty++;
            var file = new SevenZipFile(names[i], !isEmpty[i], isFolder, created[i], accessed[i], modified[i], attributes[i]);
            if (isEmpty[i]) Empty.Add(file);
            else if (places.MoveNext()) places.Current.Folder.Files[places.Current.Index] = places.Current.Folder.Files[places.Current.Index] with { File = file };
            else throw Damaged.Archive();
        }
        if (places.MoveNext()) throw Damaged.Archive();

        long?[] ReadTimes(Reader property)
        {
            var known = property.OptionalBits(count);
            ThrowIfElsewhere(property);
            return [.. known.Select(k => k ? (long?)property.Int64() : null)];
        }

        static void ThrowIfElsewhere(Reader property)
        {
            if (property.Byte() != 0) throw Unknown();
        }
    }

    /// <summary>Unpacks the header, which is always LZMA or LZMA2, or not compressed. It can be encrypted.</summary>
    private byte[] Unpack(SevenZipFolder folder)
    {
        var definition = new Reader(folder.Definition);
        var steps = new List<(byte[] Id, byte[] Settings)>();
        for (var left = definition.Number(); left > 0; left--)
        {
            var flags = definition.Byte();
            if ((flags & 0x10) != 0) throw Unknown();
            steps.Add((definition.Bytes(flags & 15), (flags & 0x20) != 0 ? definition.Bytes(definition.Count()) : []));
        }
        if (folder.PackedSizes.Count != 1) throw Unknown();
        var data = ReadAt(folder.Position, folder.PackedSizes[0]);
        // Each step reads what another one gives. The last one to read from is the one whose result is the header.
        List<int> order = [folder.MainOutput];
        var pairs = Enumerable.Range(0, steps.Count - 1).Select(_ => (In: definition.Count(), Out: definition.Count())).ToList();
        while (pairs.FindIndex(p => p.In == order[0]) is >= 0 and var i && order.Count <= steps.Count) order.Insert(0, pairs[i].Out);
        if (order.Count != steps.Count) throw Damaged.Archive();
        foreach (var i in order)
        {
            var (id, settings) = steps[i];
            var size = folder.UnpackSizes[i];
            if (size > Most) throw Damaged.Archive();
            try
            {
                if (id is [0x06, 0xF1, 0x07, 0x01])
                {
                    if (string.IsNullOrEmpty(_password)) throw new ArchivePasswordException(T("This archive is password protected."));
                    data = SevenZipKey.Decrypt(data, settings, _password);
                    if (size > data.Length) throw Damaged.Archive();
                    data = data[..(int)size];
                }
                else if (id is [0x03, 0x01, 0x01] or [0x21])
                {
                    using var lzma = LzmaStream.Create(settings, new MemoryStream(data), data.Length, size);
                    data = new byte[size];
                    lzma.ReadExactly(data);
                }
                else if (id is not [0x00]) throw Unknown();
            }
            catch (Exception ex) when (ex is not ArchiveException) { throw folder.IsEncrypted ? WrongPassword() : Damaged.Archive(ex); }
        }
        return data;
    }

    /// <summary>Takes a header apart.</summary>
    private sealed class Reader(byte[] data)
    {
        public int Position { get; private set; }

        public byte Byte() => Position < data.Length ? data[Position++] : throw Damaged.Archive();

        public byte[] Bytes(int count)
        {
            if (count < 0 || count > data.Length - Position) throw Damaged.Archive();
            Position += count;
            return data[(Position - count)..Position];
        }

        public byte[] Since(int start) => data[start..Position];
        public byte[] Rest() => Bytes(data.Length - Position);
        public uint UInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Bytes(4));
        public long Int64() => BinaryPrimitives.ReadInt64LittleEndian(Bytes(8));

        /// <summary>The number of ones at the start of the first byte tells how many bytes follow.</summary>
        public long Number()
        {
            var first = Byte();
            var value = 0UL;
            var mask = 0x80;
            for (var i = 0; i < 8; i++, mask >>= 1)
            {
                if ((first & mask) == 0)
                {
                    value |= (ulong)(first & (mask - 1)) << (8 * i);
                    break;
                }
                value |= (ulong)Byte() << (8 * i);
            }
            return value <= long.MaxValue ? (long)value : throw Damaged.Archive();
        }

        /// <summary>A number of things. Each takes up space, so there cannot be more than bits.</summary>
        public int Count(int? most = null) => Number() is var n && n <= (most ?? 8L * data.Length) ? (int)n : throw Damaged.Archive();

        public bool[] Bits(int count)
        {
            var bytes = Bytes((count + 7) / 8);
            return [.. Enumerable.Range(0, count).Select(i => (bytes[i / 8] & 0x80 >> i % 8) != 0)];
        }

        public bool[] OptionalBits(int count) => Byte() != 0 ? [.. Enumerable.Repeat(true, count)] : Bits(count);

        public uint?[] Checksums(int count) => [.. OptionalBits(count).Select(known => known ? (uint?)UInt32() : null)];
    }
}
