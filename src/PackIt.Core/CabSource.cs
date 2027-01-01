using System.Buffers.Binary;
using System.Text;

namespace PackIt.Core;

/// <summary>CAB files, which Windows uses for drivers and updates, and older programs for their setup.</summary>
internal sealed class CabSource : ArchiveSource
{
    private sealed record Folder(long Start, int Blocks, int Method);
    private sealed record Entry(string Name, int Folder, long Offset, long Size, DateTime? Modified);

    private const int HasPrevious = 1, HasNext = 2, HasReserve = 4;
    private const int ContinuesFrom = 0xFFFD; // and above: the file is partly in another cabinet

    private readonly Stream _file;
    private readonly List<Folder> _folders = [];
    private readonly List<Entry> _entries = [];
    private readonly int _reservedPerBlock;
    private FolderStream? _open;

    public static ArchiveSource? TryOpen(ArchiveFile file, string? password, CancellationToken token)
    {
        if (!file.Start(8).AsSpan().SequenceEqual("MSCF\0\0\0\0"u8)) return null;
        var stream = file.Open(token);
        try { return new CabSource(stream); }
        catch { stream.Dispose(); throw; }
    }

    private CabSource(Stream file)
    {
        _file = file;
        file.Position = 0;
        using var reader = new BinaryReader(file, Encoding.Latin1, leaveOpen: true);
        reader.ReadBytes(16);
        var entriesAt = reader.ReadUInt32();
        reader.ReadBytes(6);
        int folders = reader.ReadUInt16(), entries = reader.ReadUInt16(), flags = reader.ReadUInt16();
        reader.ReadBytes(4);
        var reservedPerFolder = 0;
        if ((flags & HasReserve) != 0)
        {
            int reserved = reader.ReadUInt16();
            reservedPerFolder = reader.ReadByte();
            _reservedPerBlock = reader.ReadByte();
            reader.ReadBytes(reserved);
        }
        for (var names = ((flags & HasPrevious) != 0 ? 2 : 0) + ((flags & HasNext) != 0 ? 2 : 0); names > 0; names--) ReadName(reader);
        for (; folders > 0; folders--)
        {
            _folders.Add(new(reader.ReadUInt32(), reader.ReadUInt16(), reader.ReadUInt16()));
            reader.ReadBytes(reservedPerFolder);
        }

        file.Position = entriesAt;
        for (; entries > 0; entries--)
        {
            long size = reader.ReadUInt32(), offset = reader.ReadUInt32();
            int folder = reader.ReadUInt16(), date = reader.ReadUInt16(), time = reader.ReadUInt16(), attributes = reader.ReadUInt16();
            var name = ReadName(reader);
            const int isUtf8 = 0x80;
            _entries.Add(new((attributes & isUtf8) != 0 ? Encoding.UTF8.GetString(name) : ZipNames.Guess(name), folder, offset, size, ReadTime(date, time)));
        }
    }

    private static byte[] ReadName(BinaryReader reader)
    {
        var name = new List<byte>();
        for (byte b; (b = reader.ReadByte()) != 0;) name.Add(b);
        return [.. name];
    }

    private static DateTime? ReadTime(int date, int time)
    {
        try { return new DateTime(1980 + (date >> 9), date >> 5 & 15, date & 31, time >> 11, time >> 5 & 63, Math.Min(59, (time & 31) * 2), DateTimeKind.Local); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    public override string Format => "CAB";

    public override void Visit(Func<ArchiveItem, Func<Stream>, bool> visitor)
    {
        foreach (var entry in _entries)
        {
            var name = SafePath.Normalize(entry.Name);
            if (name.Length == 0) continue;
            var method = entry.Folder < _folders.Count ? (_folders[entry.Folder].Method & 15) switch { 0 => "Stored", 1 => "MSZIP", 2 => "Quantum", 3 => "LZX", _ => "" } : "";
            if (!visitor(new ArchiveItem(name, false, entry.Size, 0, entry.Modified, false, method, null), () => Open(entry))) return;
        }
    }

    private Stream Open(Entry entry)
    {
        if (entry.Folder >= ContinuesFrom)
            throw new ArchiveException(T("This file is spread over several CAB files, which PackIt cannot put together."));
        if (entry.Folder >= _folders.Count) throw Damaged.Archive();
        if (entry.Size == 0) return Stream.Null;
        // The files in a folder are packed as one, so go on from the last one if possible.
        if (_open?.Number != entry.Folder || _open.Position > entry.Offset) _open = new(this, entry.Folder);
        ReadOnlyStream.Skip(_open, entry.Offset - _open.Position);
        return new PartStream(_open, entry.Size);
    }

    public override void Dispose() => _file.Dispose();

    /// <summary>All files of a folder behind each other, unpacked.</summary>
    private sealed class FolderStream : ReadOnlyStream
    {
        private readonly CabSource _cab;
        private readonly CabCodec _codec;
        private int _blocks;
        private long _next, _position;
        private byte[] _data = [];
        private int _used;
        private Exception? _failure;

        public FolderStream(CabSource cab, int number)
        {
            var folder = cab._folders[number];
            (_cab, Number, _blocks, _next) = (cab, number, folder.Blocks, folder.Start);
            _codec = (folder.Method & 15) switch
            {
                0 => new CabStored(),
                1 => new CabMsZip(),
                3 => new CabLzx(folder.Method >> 8 & 31),
                _ => throw new NotSupportedException("Quantum"),
            };
        }

        public int Number { get; }
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0) return 0;
            while (_used == _data.Length)
            {
                if (_blocks == 0) return 0;
                // Each block builds on the ones before, so after a damaged one the rest is lost too.
                if (_failure is not null) throw Damaged.Archive(_failure);
                _blocks--;
                try { ReadBlock(); }
                catch (Exception ex) { _failure = ex; throw; }
            }
            var count = Math.Min(buffer.Length, _data.Length - _used);
            _data.AsSpan(_used, count).CopyTo(buffer);
            _used += count;
            _position += count;
            return count;
        }

        private void ReadBlock()
        {
            var header = new byte[8 + _cab._reservedPerBlock];
            _cab._file.Position = _next;
            _cab._file.ReadExactly(header);
            var checksum = BinaryPrimitives.ReadUInt32LittleEndian(header);
            int packed = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4)), size = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6));
            if (size > CabCodec.LargestBlock) throw Damaged.Archive();
            var block = new byte[packed];
            _cab._file.ReadExactly(block);
            _next = _cab._file.Position;
            // The checksum may be left out. Some programs include the reserved bytes, others do not.
            if (checksum != 0 && checksum != Checksum(header.AsSpan(4, 4), Checksum(block, 0)) && checksum != Checksum(header.AsSpan(4), Checksum(block, 0)))
                throw Damaged.Checksum();
            var data = new byte[size];
            _codec.Unpack(block, data);
            (_data, _used) = (data, 0); // only now, because a damaged block must not be read
        }

        private static uint Checksum(ReadOnlySpan<byte> data, uint checksum)
        {
            for (; data.Length >= 4; data = data[4..]) checksum ^= BinaryPrimitives.ReadUInt32LittleEndian(data);
            uint rest = 0;
            foreach (var b in data) rest = rest << 8 | b;
            return checksum ^ rest;
        }
    }
}
