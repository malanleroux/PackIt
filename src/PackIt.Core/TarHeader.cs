using System.Buffers.Binary;
using System.Text;

namespace PackIt.Core;

/// <summary>
/// What comes before the data of a file in a tar. It is one block of 512 bytes, the header itself. Names that are too long for it, and
/// other things that it has no place for, are in more blocks before it. There are two kinds of those, made by GNU tar and by pax.
/// </summary>
internal sealed class TarHeader
{
    public const int BlockSize = 512;

    private const string Path = "path", LinkPath = "linkpath", SizeKey = "size", TimeKey = "mtime", Sparse = "GNU.sparse.", SparseName = Sparse + "name";

    // Where things are in a block.
    private const int NameAt = 0, NameLength = 100, SizeAt = 124, TimeAt = 136, ChecksumAt = 148, TypeAt = 156, LinkAt = 157, MagicAt = 257, PrefixAt = 345;

    /// <summary>Something that a pax header tells. <paramref name="Bytes"/> is all of it, and the value is what comes before the last one of them.</summary>
    private sealed record Record(string Key, byte[] Bytes, int ValueAt)
    {
        public byte[]? Value => ValueAt < Bytes.Length - 1 ? Bytes[ValueAt..^1] : null; // an empty one takes back what was said before
    }

    private readonly List<byte[]> _before = [];
    private readonly List<Record> _records = [];
    private readonly byte[] _block;
    private byte[]? _paxBlock, _longName, _longLink;

    private TarHeader(byte[] block) => _block = block;

    public char Type => (char)_block[TypeAt];

    /// <summary>The names as they are in the archive. Most are UTF-8, but old programs used the characters of their own system.</summary>
    public byte[] Name { get; private set; } = [];
    public byte[] Link { get; private set; } = [];

    /// <summary>The length of the data in the archive, and of the file after extracting. They differ if the file has holes.</summary>
    public long Stored { get; private set; }
    public long Size { get; private set; }

    public DateTime? Modified { get; private set; }
    public bool IsSparse { get; private set; }

    /// <summary>A block that holds a long name is empty, which only damage does. Then the name is the start of it, as far as it fits in the header.</summary>
    public bool HasLostName { get; private set; }

    /// <summary>This is no file. It tells something about all files after it.</summary>
    public bool IsGlobal => Type == 'g';

    public bool IsHardLink => Type == '1';
    public bool IsDirectory => Type is '5' or 'D' || (Type is '0' or '\0' && Name is [.., (byte)'/']); // the oldest tars have no type for folders

    /// <summary>A name or size that is meant for every file after it. Programs do not agree on what that means.</summary>
    public bool ReplacesForAll => IsGlobal && _records.Any(r => r.Key is Path or LinkPath or SizeKey || r.Key.StartsWith(Sparse, StringComparison.Ordinal));

    /// <summary>Everything as it was read.</summary>
    public byte[] Blocks => [.. _before.SelectMany(b => b), .. _block];

    /// <summary>Everything, but with another name, or with another file that a link points to. Null leaves that as it is.</summary>
    public byte[] With(byte[]? name, byte[]? link)
    {
        var block = _block.ToArray();
        var hasSparseName = _records.Any(r => r.Key == SparseName);
        var records = _records.Where(r => !(name is not null && r.Key is Path or SparseName && name is not null) && !(link is not null && r.Key == LinkPath)).ToList();
        if (name is not null && hasSparseName)
        {
            records.Add(NewRecord(SparseName, name));
            name = AsSparse(name);
        }
        // Long names in the way of GNU become pax records too, because not every program accepts both for one file.
        name ??= _longName;
        link ??= _longLink;
        if (name is not null)
        {
            if (!Fits(name)) records.Add(NewRecord(Path, name));
            Put(name, NameAt);
            if (PrefixLength(block) is var length and > 0) block.AsSpan(PrefixAt, length).Clear();
        }
        if (link is not null)
        {
            if (!Fits(link)) records.Add(NewRecord(LinkPath, link));
            Put(link, LinkAt);
        }
        SetChecksum(block);
        if (records.Count == 0) return block;

        byte[] data = [.. records.SelectMany(r => r.Bytes)];
        var pax = _paxBlock?.ToArray() ?? NewPaxBlock();
        WriteOctal(pax.AsSpan(SizeAt, 12), data.Length);
        SetChecksum(pax);
        return [.. pax, .. data, .. new byte[Padding(data.Length)], .. block];

        // Every program agrees about plain letters, but other characters are only sure to be UTF-8 in a pax record.
        static bool Fits(byte[] text) => text.Length <= NameLength && Ascii.IsValid(text);

        void Put(byte[] text, int at)
        {
            var field = block.AsSpan(at, NameLength);
            field.Clear();
            if (text.Length > NameLength)
            {
                // Only for programs that do not know pax. Some of them take every name with a slash at its end for a folder.
                var cut = NameLength - 1;
                while (cut > 0 && (text[cut] & 0xC0) == 0x80) cut--; // not inside a character
                while (cut > 0 && text[cut - 1] == '/') cut--;
                text = [.. text.AsSpan(0, cut), .. text[^1] == '/' ? "/"u8 : []];
            }
            text.CopyTo(field);
        }
    }

    /// <summary>GNU tar gives a file with holes this second name. Programs that do not know such files show it, and extract the data without the holes.</summary>
    private static byte[] AsSparse(byte[] name)
    {
        var slash = name.AsSpan().LastIndexOf((byte)'/') + 1;
        return [.. name.AsSpan(0, slash), .. "GNUSparseFile.0/"u8, .. name.AsSpan(slash)];
    }

    private byte[] NewPaxBlock()
    {
        var block = new byte[BlockSize];
        "././@PaxHeader"u8.CopyTo(block);
        WriteOctal(block.AsSpan(100, 8), Convert.ToInt32("644", 8));
        WriteOctal(block.AsSpan(108, 8), 0);
        WriteOctal(block.AsSpan(116, 8), 0);
        _block.AsSpan(TimeAt, 12).CopyTo(block.AsSpan(TimeAt));
        block[TypeAt] = (byte)'x';
        "ustar\000"u8.CopyTo(block.AsSpan(MagicAt));
        return block;
    }

    private static Record NewRecord(string key, byte[] value)
    {
        // A record starts with its own length, which includes the digits of that length.
        var rest = key.Length + value.Length + 3;
        var length = rest + 1;
        while (length != rest + length.ToString().Length) length = rest + length.ToString().Length;
        byte[] start = Encoding.ASCII.GetBytes($"{length} {key}=");
        return new Record(key, [.. start, .. value, (byte)'\n'], start.Length);
    }

    /// <summary>How long the first part of a name can be that is split in two; 0 if this kind of header has no place for it.</summary>
    private static int PrefixLength(ReadOnlySpan<byte> block) =>
        !block[MagicAt..].StartsWith("ustar\0"u8) ? 0 : block[508..].SequenceEqual("tar\0"u8) ? 131 : 155; // star has two times after it

    private static ReadOnlySpan<byte> Text(ReadOnlySpan<byte> field) => field.IndexOf((byte)0) is var end and >= 0 ? field[..end] : field;

    /// <summary>Reads a number in octal digits, or in binary if the first bit is set.</summary>
    private static long Number(ReadOnlySpan<byte> field)
    {
        long value = 0;
        if (field[0] >= 0x80)
        {
            value = (sbyte)(field[0] << 1) >> 1; // the next bit is the sign
            foreach (var b in field[1..])
            {
                if (value is > long.MaxValue >> 8 or < long.MinValue >> 8) throw Damaged.Archive();
                value = value << 8 | b;
            }
            return value;
        }
        foreach (var b in field.TrimStart(" \0"u8))
        {
            if (b is < (byte)'0' or > (byte)'7') break;
            value = value << 3 | (uint)(b - '0');
        }
        return value;
    }

    private static void WriteOctal(Span<byte> field, long value) => Encoding.ASCII.GetBytes(Convert.ToString(value, 8).PadLeft(field.Length - 1, '0') + "\0", field);

    private static int Padding(long size) => (int)(-size & (BlockSize - 1));

    public static bool IsEmpty(ReadOnlySpan<byte> block) => !block.ContainsAnyExcept((byte)0);

    /// <summary>Whether this is a header. Hardly anything else has the right sum in the right place.</summary>
    public static bool IsHeader(ReadOnlySpan<byte> block)
    {
        var field = block.Slice(ChecksumAt, 8);
        if (!field.ContainsAnyInRange((byte)'0', (byte)'7')) return false;
        var expected = Number(field);
        return expected == Sum(block, signed: false) || expected == Sum(block, signed: true); // some old programs had signed bytes
    }

    private static long Sum(ReadOnlySpan<byte> block, bool signed)
    {
        long sum = 8 * ' ';
        for (var i = 0; i < BlockSize; i++)
            if (i is < ChecksumAt or >= ChecksumAt + 8) sum += signed ? (sbyte)block[i] : block[i];
        return sum;
    }

    private static void SetChecksum(byte[] block)
    {
        WriteOctal(block.AsSpan(ChecksumAt, 7), Sum(block, signed: false));
        block[ChecksumAt + 7] = (byte)' ';
    }

    /// <summary>Goes through a tar from front to back.</summary>
    internal sealed class TarScanner(Stream tar)
    {
        // Real ones have a few kilobytes at most. A damaged or hostile size must not fill the memory.
        private const int MostBefore = 8 << 20;

        private readonly Dictionary<string, Record> _global = [];
        private const int RecordSize = 20 * BlockSize;

        private byte[]? _ahead, _skipped;
        private long _data, _position;
        private int _padding;

        /// <summary>After the last file: whether the mark was there that ends a tar. Without it, a part may be missing.</summary>
        public bool HasEnd { get; private set; }

        /// <summary>After <see cref="FindNext"/>: whether it passed data that does not belong behind the end of a tar.</summary>
        public bool HasPassedData { get; private set; }

        /// <summary>Goes to the next file, whether or not the data of the one before it was read. Returns null at the end.</summary>
        public TarHeader? Next()
        {
            Skip();
            List<byte[]> before = [];
            List<Record> records = [];
            byte[]? paxBlock = null, longName = null, longLink = null;
            var hasLostName = false;
            while (true)
            {
                var block = _ahead ?? ReadBlock();
                _ahead = null;
                if (block is null && before.Count == 0) return null;
                if (block is null) throw Damaged.EndsTooEarly();
                if (IsEmpty(block) && before.Count == 0)
                {
                    HasEnd = true;
                    return null;
                }
                if (!IsHeader(block)) throw Damaged.Archive();
                var type = (char)block[TypeAt];
                if (type is not ('L' or 'K' or 'x' or 'X' or 'g')) return Finish(block);

                var size = Number(block.AsSpan(SizeAt, 12));
                if (size < 0 || size > MostBefore - before.Sum(b => b.Length)) throw Damaged.Archive();
                var data = new byte[size + Padding(size)];
                ReadAll(data);
                var text = data.AsSpan(0, (int)size);
                if (type == 'g')
                {
                    // It can be between another file and what belongs to that, so it does not become a part of it.
                    var global = new TarHeader([.. block, .. data]);
                    global._records.AddRange(Parse(text));
                    if (before.Count > 0) throw Damaged.Archive();
                    foreach (var r in global._records.Where(r => r.Key is Path or LinkPath or SizeKey or TimeKey)) _global[r.Key] = r;
                    return global;
                }
                before.Add(block);
                before.Add(data);
                if (type is 'L' or 'K')
                {
                    var longText = Text(text) is { Length: > 0 } there ? there.ToArray() : null;
                    hasLostName |= longText is null;
                    if (type == 'L') longName = longText;
                    else longLink = longText;
                }
                else
                {
                    var found = Parse(text);
                    records.AddRange(found);
                    hasLostName |= size > 0 && found.Count == 0;
                    paxBlock = block;
                    // What comes last counts.
                    if (found.Any(r => r.Key == Path)) longName = null;
                    if (found.Any(r => r.Key == LinkPath)) longLink = null;
                }
            }

            TarHeader Finish(byte[] block)
            {
                if (block[TypeAt] == 'S') block = WithSparseBlocks(block);
                var header = new TarHeader(block) { _paxBlock = paxBlock, _longName = longName, _longLink = longLink, HasLostName = hasLostName };
                header._before.AddRange(before);
                header._records.AddRange(records);
                var name = Text(block.AsSpan(NameAt, NameLength));
                var prefix = PrefixLength(block) is var length and > 0 ? Text(block.AsSpan(PrefixAt, length)) : [];
                header.Name = Value(SparseName) ?? longName ?? Value(Path) ?? (prefix.Length > 0 ? [.. prefix, (byte)'/', .. name] : name.ToArray());
                header.Link = longLink ?? Value(LinkPath) ?? Text(block.AsSpan(LinkAt, NameLength)).ToArray();
                header.Modified = TimeOf(Value(TimeKey), block);

                var size = Value(SizeKey) is { } digits ? Digits(digits) : Number(block.AsSpan(SizeAt, 12));
                // The largest one leaves room for adding the padding.
                if (size is < 0 or > long.MaxValue - BlockSize) throw Damaged.Archive();
                // These have no data, whatever their size says.
                if (header.Type is >= '2' and <= '6') size = 0;
                // Some programs give a link the size of its file without writing the data, and others do write it.
                if (header.IsHardLink && size > 0 && ((_ahead = ReadBlock()) is null || IsEmpty(_ahead) || IsHeader(_ahead))) size = 0;
                (header.Stored, header.Size, _data, _padding) = (size, size, size, Padding(size));

                header.IsSparse = header.Type == 'S' || records.Any(r => r.Key.StartsWith(Sparse, StringComparison.Ordinal));
                if (header.Type == 'S') header.Size = Number(block.AsSpan(483, 12));
                else if (header.IsSparse) header.Size = (Value(Sparse + "realsize") ?? Value(Sparse + "size")) is { } real ? Digits(real) : size;
                if (header.Size < 0) throw Damaged.Archive();
                return header;
            }

            byte[]? Value(string key) => (records.LastOrDefault(r => r.Key == key) ?? _global.GetValueOrDefault(key))?.Value;
        }

        /// <summary>The list of parts of a file with holes goes on after the header if it is long.</summary>
        private byte[] WithSparseBlocks(byte[] block)
        {
            var all = new MemoryStream();
            all.Write(block);
            for (var goesOn = block[482] != 0; goesOn; goesOn = block[504] != 0)
            {
                if (all.Length > MostBefore) throw Damaged.Archive();
                ReadAll(block = new byte[BlockSize]);
                all.Write(block);
            }
            return all.ToArray();
        }

        private static List<Record> Parse(ReadOnlySpan<byte> data)
        {
            var records = new List<Record>();
            while (data.Length > 0 && data[0] != 0)
            {
                var (space, equals) = (data.IndexOf((byte)' '), data.IndexOf((byte)'='));
                if (space < 1 || space > 9 || equals < space) throw Damaged.Archive();
                var length = Digits(data[..space]);
                if (length <= equals + 1 || length > data.Length || data[(int)length - 1] != '\n') throw Damaged.Archive();
                records.Add(new Record(Encoding.UTF8.GetString(data[(space + 1)..equals]), data[..(int)length].ToArray(), equals + 1));
                data = data[(int)length..];
            }
            return records;
        }

        private static long Digits(ReadOnlySpan<byte> text) =>
            long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : throw Damaged.Archive();

        private static DateTime? TimeOf(byte[]? text, byte[] block)
        {
            var seconds = decimal.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign | System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture, out var exact) ? exact : Number(block.AsSpan(TimeAt, 12));
            const long most = 250_000_000_000; // nearly the year 9900
            return seconds is > -60_000_000_000 and < most ? DateTime.UnixEpoch.AddTicks((long)(seconds * TimeSpan.TicksPerSecond)).ToLocalTime() : null;
        }

        /// <summary>Reads the data of the current file.</summary>
        public int Read(Span<byte> buffer)
        {
            if (buffer.Length > _data) buffer = buffer[..(int)_data];
            if (buffer.Length == 0) return 0;
            if (_ahead is not null)
            {
                // What was read to see whether there is data, and was data.
                var n = Math.Min(buffer.Length, _ahead.Length);
                _ahead.AsSpan(0, n).CopyTo(buffer);
                _ahead = n < _ahead.Length ? _ahead[n..] : null;
                _data -= n;
                if (_data == 0) (_ahead, _padding) = (null, 0); // the zeros after the data are in the same block
                return n;
            }
            var read = tar.Read(buffer);
            if (read == 0) throw Damaged.EndsTooEarly();
            _position += read;
            _data -= read;
            return read;
        }

        /// <summary>After damage, or after what looked like the end: looks for the next header, which <see cref="Next"/> then returns. False if there is none.</summary>
        public bool FindNext()
        {
            (_ahead, _data, _padding, HasPassedData) = (null, 0, 0, false);
            // A tar ends with two empty blocks. Old programs leave anything behind those, up to the end of a record. So data right after the
            // first one, or after that record, shows that there were zeros in the place of a header.
            var isMore = false;
            var (start, endOfRecord) = (_position, (_position + BlockSize + RecordSize - 1) / RecordSize * RecordSize);
            while (true)
            {
                var (at, block) = (_position, new byte[BlockSize]);
                var read = ReadUpTo(block);
                if (!IsEmpty(block))
                {
                    if (read == BlockSize && IsHeader(block))
                    {
                        _ahead = block;
                        return true;
                    }
                    if (read < BlockSize) return false; // some programs add a line of text, such as a checksum
                    if (at == start) HasPassedData = true;
                    isMore |= at >= endOfRecord;
                }
                else if (isMore && read == BlockSize) HasPassedData = true; // the real end comes after it
                if (read < BlockSize) return false;
            }
        }

        /// <summary>Fills the buffer, unless the tar ends before that.</summary>
        private int ReadUpTo(Span<byte> buffer)
        {
            var read = tar.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            _position += read;
            return read;
        }

        private void ReadAll(Span<byte> buffer)
        {
            if (ReadUpTo(buffer) < buffer.Length) throw Damaged.EndsTooEarly();
        }

        /// <summary>Returns null if the tar ends right here.</summary>
        private byte[]? ReadBlock()
        {
            var block = new byte[BlockSize];
            var read = ReadUpTo(block);
            return read == BlockSize ? block : read == 0 ? null : throw Damaged.EndsTooEarly();
        }

        /// <summary>Goes past what is left of the current file.</summary>
        private void Skip()
        {
            var buffer = _skipped ??= new byte[64 * 1024];
            if (_data > buffer.Length && _ahead is null && tar.CanSeek)
            {
                // Reading all of a large tar only to list it would take long.
                if (tar.Length - tar.Position < _data) throw Damaged.EndsTooEarly();
                tar.Position += _data;
                _position += _data;
                _data = 0;
            }
            while (_data > 0) Read(buffer);
            // The last file may lack the zeros after it.
            if (_padding > 0 && ReadUpTo(buffer.AsSpan(0, _padding)) is > 0 and var read && read < _padding) throw Damaged.EndsTooEarly();
            _padding = 0;
        }
    }
}
