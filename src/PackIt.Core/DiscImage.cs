using System.Buffers.Binary;
using System.Text;

namespace PackIt.Core;

/// <summary>A file or folder on a disc image. Its data is in one or more pieces.</summary>
internal sealed record DiscEntry(string Name, bool IsFolder, long Size, DateTime? Modified, IReadOnlyList<(long Start, long Length)> Pieces)
{
    /// <summary>Instead of a place on the disc, for a piece that is not stored because it holds only zeros.</summary>
    public const long Empty = -1;
}

/// <summary>
/// ISO files: a copy of a CD, DVD or the like. One disc often has several lists of the same files, for different systems. The list of a
/// DVD (UDF) is preferred, because on large discs the others have only a note that says so.
/// </summary>
internal sealed class IsoSource : ArchiveSource
{
    private readonly Stream _file;
    private readonly IReadOnlyList<DiscEntry> _entries;

    public static ArchiveSource? TryOpen(ArchiveFile file, string? password, CancellationToken token)
    {
        if (file.Length < 17 * Disc.SectorSize) return null;
        var stream = file.Open(token);
        try
        {
            var disc = new Disc(stream);
            var mark = disc.Read(16 * Disc.SectorSize, 6);
            if (mark.AsSpan(1).SequenceEqual("CD001"u8) || mark.AsSpan(1).SequenceEqual("BEA01"u8))
                return new IsoSource(stream, UdfReader.TryRead(disc) ?? Iso9660Reader.Read(disc));
        }
        catch { stream.Dispose(); throw; }
        stream.Dispose();
        return null;
    }

    private IsoSource(Stream file, IReadOnlyList<DiscEntry> entries) => (_file, _entries) = (file, entries);

    public override string Format => "ISO";

    public override void Visit(Func<ArchiveItem, Func<Stream>, bool> visitor)
    {
        foreach (var entry in _entries)
        {
            var name = SafePath.Normalize(entry.Name);
            if (name.Length == 0) continue;
            if (!visitor(new ArchiveItem(name, entry.IsFolder, entry.Size, entry.Size, entry.Modified, false, entry.IsFolder ? "" : "Stored", null), () => new Contents(_file, entry))) return;
        }
    }

    public override void Dispose() => _file.Dispose();

    private sealed class Contents(Stream file, DiscEntry entry) : ReadOnlyStream
    {
        private int _piece;
        private long _inPiece, _left = entry.Size;

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0 || _left == 0) return 0;
            while (_piece < entry.Pieces.Count && _inPiece == entry.Pieces[_piece].Length) (_piece, _inPiece) = (_piece + 1, 0);
            if (_piece == entry.Pieces.Count) throw Damaged.EndsTooEarly();
            var (start, length) = entry.Pieces[_piece];
            var count = (int)Math.Min(buffer.Length, Math.Min(_left, length - _inPiece));
            if (start == DiscEntry.Empty) buffer[..count].Clear();
            else
            {
                if (file.Position != start + _inPiece) file.Position = start + _inPiece;
                count = file.Read(buffer[..count]);
                if (count == 0) throw Damaged.EndsTooEarly();
            }
            _inPiece += count;
            _left -= count;
            return count;
        }
    }
}

/// <summary>Reads pieces of a disc image, and sees to it that a wrong one cannot keep the program busy forever.</summary>
internal sealed class Disc(Stream file)
{
    public const int SectorSize = 2048;
    private const int MostFolderSize = 256 * 1024 * 1024, MostDepth = 200;
    private readonly HashSet<long> _folders = [];

    public byte[] Read(long position, long count)
    {
        if (position < 0 || count < 0 || position > file.Length - count) throw Damaged.EndsTooEarly();
        if (count > MostFolderSize) throw Damaged.Archive();
        var data = new byte[count];
        file.Position = position;
        file.ReadExactly(data);
        return data;
    }

    /// <summary>To be called for each folder. Throws if it is inside itself.</summary>
    public void Enter(long position, int depth)
    {
        if (!_folders.Add(position) || depth > MostDepth) throw Damaged.Archive();
    }
}

/// <summary>The lists of files that every CD has: plain with short names, and with long names for Windows (Joliet) or Linux (Rock Ridge).</summary>
internal sealed class Iso9660Reader
{
    private const int IsFolder = 2, IsContinued = 0x80;
    private readonly Disc _disc;
    private readonly bool _isJoliet;
    private readonly int _blockSize;
    private readonly List<DiscEntry> _entries = [];

    public static IReadOnlyList<DiscEntry> Read(Disc disc)
    {
        byte[]? plain = null, joliet = null;
        for (var sector = 16; sector < 16 + 64; sector++)
        {
            var descriptor = disc.Read((long)sector * Disc.SectorSize, Disc.SectorSize);
            if (!descriptor.AsSpan(1, 5).SequenceEqual("CD001"u8) || descriptor[0] == 255) break;
            if (descriptor[0] == 1) plain ??= descriptor;
            if (descriptor[0] == 2 && descriptor[88] == '%' && descriptor[89] == '/' && descriptor[90] is (byte)'@' or (byte)'C' or (byte)'E') joliet ??= descriptor;
        }
        if (plain is null && joliet is null) throw Damaged.Archive();
        if (plain is not null)
        {
            // Names for Linux can be longer than those for Windows, so they are better if they are there.
            var reader = new Iso9660Reader(disc, plain, isJoliet: false);
            if (joliet is null || reader.HasLongNames) return reader.ReadAll(plain);
        }
        return new Iso9660Reader(disc, joliet!, isJoliet: true).ReadAll(joliet!);
    }

    private Iso9660Reader(Disc disc, byte[] descriptor, bool isJoliet)
    {
        (_disc, _isJoliet, _blockSize) = (disc, isJoliet, BinaryPrimitives.ReadUInt16LittleEndian(descriptor.AsSpan(128)));
        if (_blockSize is not (512 or 1024 or 2048)) throw Damaged.Archive();
        if (isJoliet) return;
        // The first entry of the main folder, which is that folder itself, tells how many bytes come before the long names.
        var root = disc.Read(StartOf(descriptor.AsSpan(156)), Disc.SectorSize);
        var extra = root.AsSpan(34..Math.Max(34, (int)root[0]));
        HasLongNames = extra.Length >= 7 && extra.StartsWith("SP\x07\x01\xBE\xEF"u8[..4]) && extra[4] == 0xBE && extra[5] == 0xEF;
        if (HasLongNames) _skipped = extra[6];
    }

    private readonly int _skipped;
    private bool HasLongNames { get; }

    private long StartOf(ReadOnlySpan<byte> record) => (BinaryPrimitives.ReadUInt32LittleEndian(record[2..]) + (long)record[1]) * _blockSize;

    private List<DiscEntry> ReadAll(byte[] descriptor)
    {
        ReadFolder(StartOf(descriptor.AsSpan(156)), BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(166)), "", 0);
        return _entries;
    }

    private void ReadFolder(long position, long size, string path, int depth)
    {
        _disc.Enter(position, depth);
        var data = _disc.Read(position, size);
        List<(long, long)> pieces = [];
        for (var at = 0; at < data.Length;)
        {
            int length = data[at];
            if (length == 0)
            {
                at = (at / Disc.SectorSize + 1) * Disc.SectorSize; // a record is never in two sectors
                continue;
            }
            if (length < 34 || at + length > data.Length || 33 + data[at + 32] > length) throw Damaged.Archive();
            var record = data.AsSpan(at, length);
            at += length;
            var name = record.Slice(33, record[32]);
            if (name.Length == 1 && name[0] is 0 or 1) continue; // this folder, and the one around it

            var start = StartOf(record);
            long bytes = BinaryPrimitives.ReadUInt32LittleEndian(record[10..]);
            var longName = HasLongNames ? ReadLongName(record[(33 + name.Length + (name.Length + 1) % 2)..]) : default;
            if (longName.IsSkipped) continue;
            var isFolder = (record[25] & IsFolder) != 0;
            if (longName.MovedTo is { } moved)
            {
                // A folder that is deeper than the standard allows is elsewhere. Its first entry tells its size.
                start = moved * _blockSize;
                bytes = BinaryPrimitives.ReadUInt32LittleEndian(_disc.Read(start, 34).AsSpan(10));
                isFolder = true;
            }
            var full = path + (longName.Name ?? ShortName(name));
            if (isFolder)
            {
                _entries.Add(new(full, true, 0, TimeOf(record), []));
                ReadFolder(start, bytes, full + "/", depth + 1);
                continue;
            }
            // Files of 4 GB and more have several records.
            pieces.Add((start, bytes));
            if ((record[25] & IsContinued) != 0) continue;
            _entries.Add(new(full, false, pieces.Sum(p => p.Item2), TimeOf(record), pieces));
            pieces = [];
        }
    }

    private string ShortName(ReadOnlySpan<byte> name)
    {
        var text = (_isJoliet ? Encoding.BigEndianUnicode : Encoding.Latin1).GetString(name);
        var version = text.LastIndexOf(';');
        if (version > 0) text = text[..version];
        return text.Length > 1 ? text.TrimEnd('.') : text;
    }

    private (string? Name, long? MovedTo, bool IsSkipped) ReadLongName(ReadOnlySpan<byte> extra)
    {
        var name = new List<byte>();
        long? movedTo = null;
        var isSkipped = false;
        if (extra.Length > _skipped) extra = extra[_skipped..];
        for (var areas = 0; areas < 32; areas++)
        {
            byte[]? next = null;
            while (extra.Length >= 4 && extra[2] is >= 4 and var length && length <= extra.Length)
            {
                var field = extra[..length];
                extra = extra[length..];
                if (field is [(byte)'N', (byte)'M', >= 5, ..])
                {
                    if (name.Count > 1024) throw Damaged.Archive(); // made to fill the memory
                    name.AddRange(field[5..]);
                }
                else if (field is [(byte)'C', (byte)'L', >= 12, ..]) movedTo = BinaryPrimitives.ReadUInt32LittleEndian(field[4..]);
                // A folder that was moved shows up where it belongs. A link to another file has no contents.
                else if (field is [(byte)'R', (byte)'E', ..] or [(byte)'S', (byte)'L', ..]) isSkipped = true;
                else if (field is [(byte)'C', (byte)'E', >= 28, ..])
                    next = _disc.Read(BinaryPrimitives.ReadUInt32LittleEndian(field[4..]) * (long)_blockSize + BinaryPrimitives.ReadUInt32LittleEndian(field[12..]),
                        Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(field[20..]), 64 * 1024));
                else if (field is [(byte)'S', (byte)'T', ..]) break;
            }
            if (next is null) break;
            extra = next;
        }
        return (name.Count == 0 ? null : ZipNames.Guess([.. name]), movedTo, isSkipped);
    }

    private static DateTime? TimeOf(ReadOnlySpan<byte> record)
    {
        var t = record.Slice(18, 7);
        try { return new DateTimeOffset(1900 + t[0], t[1], t[2], t[3], t[4], Math.Min((int)t[5], 59), TimeSpan.FromMinutes((sbyte)t[6] * 15)).LocalDateTime; }
        catch (ArgumentException) { return null; }
    }
}

/// <summary>The list of files on DVDs and Blu-ray discs, which Windows also uses for its own setup discs.</summary>
internal sealed class UdfReader
{
    private readonly record struct Place(uint Block, int Partition);
    private sealed record FileRecord(bool IsFolder, bool IsFile, long Size, DateTime? Modified, List<(long, long)> Pieces);

    private const int AnchorTag = 2, PartitionTag = 5, VolumeTag = 6, EndTag = 8, FileSetTag = 256, NameTag = 257, MorePiecesTag = 258, FileTag = 261, LargeFileTag = 266;

    private readonly Disc _disc;
    private readonly List<Func<uint, long>> _partitions = [];
    private readonly List<DiscEntry> _entries = [];
    private int _pieces;

    /// <summary>Returns null if the disc has no such list, or one that PackIt cannot read.</summary>
    public static IReadOnlyList<DiscEntry>? TryRead(Disc disc)
    {
        try
        {
            var reader = new UdfReader(disc);
            return reader.ReadAll() ? reader._entries : null;
        }
        catch (Exception ex) when (ex is ArchiveException or ArgumentException or IndexOutOfRangeException or OverflowException) { return null; }
    }

    private UdfReader(Disc disc) => _disc = disc;

    private static ushort U16(byte[] data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at));
    private static uint U32(byte[] data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at));
    private static long U64(byte[] data, int at) => checked((long)BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(at)));
    private static Place PlaceAt(byte[] data, int at) => new(U32(data, at), U16(data, at + 4));

    private long Find(Place place) => place.Partition < _partitions.Count ? _partitions[place.Partition](place.Block) : throw Damaged.Archive();

    private byte[] ReadBlock(Place place, int tag)
    {
        var block = _disc.Read(Find(place), Disc.SectorSize);
        return U16(block, 0) == tag ? block : throw Damaged.Archive();
    }

    private bool ReadAll()
    {
        const long anchorAt = 256 * Disc.SectorSize;
        var anchor = _disc.Read(anchorAt, 512);
        if (U16(anchor, 0) != AnchorTag) return false;

        Dictionary<int, long> starts = [];
        byte[]? volume = null;
        long first = U32(anchor, 20), count = U32(anchor, 16) / Disc.SectorSize;
        for (var i = 0L; i < Math.Min(count, 256); i++)
        {
            var descriptor = _disc.Read((first + i) * Disc.SectorSize, Disc.SectorSize);
            var tag = U16(descriptor, 0);
            if (tag == EndTag) break;
            if (tag == PartitionTag) starts[U16(descriptor, 22)] = (long)U32(descriptor, 188) * Disc.SectorSize;
            if (tag == VolumeTag) volume = descriptor;
        }
        if (volume is null || U32(volume, 212) != Disc.SectorSize) return false;

        var at = 440;
        for (var maps = U32(volume, 268); maps > 0; maps--, at += volume[at + 1])
        {
            if (volume[at + 1] < 6) return false; // it would stay here forever
            if (volume[at] == 1)
            {
                var start = starts[U16(volume, at + 4)];
                _partitions.Add(block => start + (long)block * Disc.SectorSize);
                continue;
            }
            if (volume[at] != 2 || volume[at + 1] < 64 || !volume.AsSpan(at + 5).StartsWith("*UDF Metadata Partition"u8)) return false;
            // The folders are in a file of their own, and the blocks are numbered within it.
            var around = starts[U16(volume, at + 38)];
            var pieces = ReadFile(_disc.Read(around + (long)U32(volume, at + 40) * Disc.SectorSize, Disc.SectorSize), block => around + (long)block * Disc.SectorSize).Pieces;
            _partitions.Add(block =>
            {
                var offset = (long)block * Disc.SectorSize;
                foreach (var (start, length) in pieces)
                {
                    if (offset < length && start != DiscEntry.Empty) return start + offset;
                    offset -= length;
                }
                throw Damaged.Archive();
            });
        }

        var set = ReadBlock(PlaceAt(volume, 252), FileSetTag);
        ReadFolder(PlaceAt(set, 404), "", 0);
        return true;
    }

    private void ReadFolder(Place place, string path, int depth)
    {
        _disc.Enter(Find(place), depth);
        var folder = ReadFile(place);
        if (folder.Size > int.MaxValue) throw Damaged.Archive();
        var data = new byte[folder.Size];
        var filled = 0;
        foreach (var (start, length) in folder.Pieces)
        {
            var count = (int)Math.Min(length, data.Length - filled);
            if (start != DiscEntry.Empty) _disc.Read(start, count).CopyTo(data, filled);
            filled += count;
        }

        const int isDeleted = 4, isParent = 8;
        for (var at = 0; at + 38 <= data.Length;)
        {
            if (U16(data, at) != NameTag) throw Damaged.Archive();
            int flags = data[at + 18], nameLength = data[at + 19], extra = U16(data, at + 36);
            var name = ReadName(data.AsSpan(at + 38 + extra, nameLength));
            var target = PlaceAt(data, at + 24);
            at += 38 + extra + nameLength + 3 & ~3;
            if ((flags & (isDeleted | isParent)) != 0 || name.Length == 0) continue;

            var file = ReadFile(target);
            if (!file.IsFolder && !file.IsFile) continue; // a link or the like
            _entries.Add(new(path + name, file.IsFolder, file.IsFolder ? 0 : file.Size, file.Modified, file.Pieces));
            if (file.IsFolder) ReadFolder(target, path + name + "/", depth + 1);
        }
    }

    // A slash cannot be in a name on Windows, and would look like a folder.
    private static string ReadName(ReadOnlySpan<byte> name) => name.Length == 0 ? ""
        : (name[0] == 16 ? Encoding.BigEndianUnicode : Encoding.Latin1).GetString(name[1..]).Replace('/', '_');

    private FileRecord ReadFile(Place place) => ReadFile(_disc.Read(Find(place), Disc.SectorSize), block => Find(place with { Block = block }));

    /// <param name="near">Where a block is, if only its number is given.</param>
    private FileRecord ReadFile(byte[] block, Func<uint, long> near)
    {
        var tag = U16(block, 0);
        if (tag is not (FileTag or LargeFileTag)) throw Damaged.Archive();
        var isLarge = tag == LargeFileTag;
        int type = block[27], layout = U16(block, 34) & 7;
        var size = U64(block, 56);
        var lengths = isLarge ? 208 : 168;
        int at = checked((int)(lengths + 8 + U32(block, lengths))), end = checked((int)(at + U32(block, lengths + 4)));
        if (at > block.Length || end > block.Length) throw Damaged.Archive();

        List<(long, long)> pieces = [];
        if (layout == 3)
        {
            // So small that it fits in here. Where that is on the disc is known for the block as a whole.
            pieces.Add((near(U32(block, 12)) + at, end - at));
        }
        else
        {
            var step = layout switch { 0 => 8, 1 => 16, _ => throw Damaged.Archive() };
            for (var lists = 0; at + step <= end;)
            {
                var length = U32(block, at);
                long bytes = length & 0x3FFFFFFF;
                if (bytes == 0) break;
                const uint stored = 0, more = 3;
                var start = length >> 30 is not (stored or more) ? DiscEntry.Empty
                    : layout == 0 ? near(U32(block, at + 4)) : Find(PlaceAt(block, at + 4));
                at += step;
                if (length >> 30 == more)
                {
                    if (++lists > 100_000) throw Damaged.Archive();
                    block = _disc.Read(start, Disc.SectorSize);
                    if (U16(block, 0) != MorePiecesTag) throw Damaged.Archive();
                    (at, end) = (24, (int)Math.Min(block.Length, 24 + U32(block, 20)));
                    continue;
                }
                // For the whole disc, because many names can share one long list.
                if (++_pieces > 5_000_000) throw Damaged.Archive();
                pieces.Add((start, bytes));
            }
        }
        const int folderType = 4, fileType = 5;
        return new(type == folderType, type is fileType or 0 or 249, size, TimeOf(block.AsSpan(isLarge ? 92 : 84, 12)), pieces);
    }

    private static DateTime? TimeOf(ReadOnlySpan<byte> t)
    {
        int zone = BinaryPrimitives.ReadUInt16LittleEndian(t) & 0xFFF;
        if (zone >= 0x800) zone -= 0x1000;
        if (zone == -2047) zone = 0; // not given
        try { return new DateTimeOffset(BinaryPrimitives.ReadInt16LittleEndian(t[2..]), t[4], t[5], t[6], t[7], Math.Min((int)t[8], 59), TimeSpan.FromMinutes(zone)).LocalDateTime; }
        catch (ArgumentException) { return null; }
    }
}
