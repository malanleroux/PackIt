using System.Buffers.Binary;
using System.Security.Cryptography;
using SharpCompress.Compressors.LZMA;

namespace PackIt.Core;

/// <summary>Unpacks one .xz stream and checks everything that can be checked. The library stops too early in some files, and does not
/// compare the index.</summary>
internal sealed class XzStream : ReadOnlyStream
{
    private static ReadOnlySpan<byte> Magic => [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00];

    private readonly ByteInput _input;
    private readonly byte[] _flags;
    private readonly BlockCheck? _check;
    private readonly int _checkSize;
    // What the index at the end has to repeat. It can hold millions of blocks, so only a hash is kept.
    private readonly IncrementalHash _blocks = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long _blockCount;
    private Block? _block;
    private bool _isDone;

    public XzStream(ByteInput input)
    {
        _input = input;
        if (!input.ReadBytes(6).AsSpan().SequenceEqual(Magic)) throw Damaged.Archive();
        _flags = input.ReadBytes(2);
        CheckCrc(_flags);
        if (_flags[0] != 0 || _flags[1] > 15) throw Unknown();
        _checkSize = _flags[1] == 0 ? 0 : 4 << (_flags[1] - 1) / 3;
        _check = _flags[1] switch { 0 => null, 1 => new Crc32Check(), 4 => new Crc64Check(), 10 => new Sha256Check(), _ => throw Unknown() };
    }

    private static ArchiveException Unknown() => new(T("This .xz file uses a feature that PackIt does not know."));

    private sealed record Block(Stream Data, long Start, long? PackedSize, long? Size)
    {
        public long Unpacked { get; set; }
    }

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0) return 0;
        while (!_isDone)
        {
            if (_block is null)
            {
                var start = _input.Position;
                if (_input.Peek() == 0) ReadEnd();
                else _block = OpenBlock(start);
                continue;
            }
            var read = _block.Data.Read(buffer);
            if (read == 0)
            {
                EndBlock(_block);
                _block = null;
                continue;
            }
            _check?.Add(buffer[..read]);
            _block.Unpacked += read;
            return read;
        }
        return 0;
    }

    private Block OpenBlock(long start)
    {
        var header = _input.ReadBytes((_input.Peek() + 1) * 4 - 4);
        CheckCrc(header);
        var flags = header[1];
        if ((flags & 0x3C) != 0) throw Unknown();
        var at = 2;
        long? packed = (flags & 0x40) != 0 ? ReadNumber(() => Next()) : null, size = (flags & 0x80) != 0 ? ReadNumber(() => Next()) : null;
        var filters = new List<(long Id, byte[] Properties)>();
        for (var i = 0; i <= (flags & 3); i++)
        {
            var (id, length) = (ReadNumber(() => Next()), ReadNumber(() => Next()));
            if (length > header.Length - at) throw Damaged.Archive();
            filters.Add((id, header[at..(at += (int)length)]));
        }
        if (filters[^1] is not (0x21, [<= 40 and var dictionary])) throw Unknown();
        var body = _input.Position;
        Stream data = LzmaStream.Create([dictionary], _input, leaveOpen: true);
        for (var i = filters.Count - 2; i >= 0; i--) data = CodeFilter.Open(data, filters[i].Id, filters[i].Properties) ?? throw Unknown();
        return new Block(data, start, packed + (body - start), size);

        byte Next() => at < header.Length ? header[at++] : throw Damaged.Archive();
    }

    private void EndBlock(Block block)
    {
        block.Data.Dispose();
        var packed = _input.Position - block.Start;
        if (block.PackedSize is { } p && p != packed || block.Size is { } s && s != block.Unpacked) throw Damaged.Archive();
        SkipPadding(packed);
        var stored = _input.ReadBytes(_checkSize);
        if (_check is not null && !_check.End().AsSpan().SequenceEqual(stored)) throw Damaged.Checksum();
        AddBlock(_blocks, packed + _checkSize, block.Unpacked);
        _blockCount++;
    }

    private static void AddBlock(IncrementalHash hash, long packed, long size)
    {
        Span<byte> both = stackalloc byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(both, packed);
        BinaryPrimitives.WriteInt64LittleEndian(both[8..], size);
        hash.AppendData(both);
    }

    /// <summary>Reads the index and the last bytes, which repeat the sizes of all blocks.</summary>
    private void ReadEnd()
    {
        var start = _input.Position;
        using var listed = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var crc = new ICSharpCode.SharpZipLib.Checksum.Crc32();
        Next();
        if (ReadNumber(Next) != _blockCount) throw Damaged.Archive();
        for (var i = 0L; i < _blockCount; i++) AddBlock(listed, ReadNumber(Next), ReadNumber(Next));
        while ((_input.Position - start) % 4 != 0) if (Next() != 0) throw Damaged.Archive();
        if (ReadUInt32() != (uint)crc.Value || !listed.GetHashAndReset().AsSpan().SequenceEqual(_blocks.GetHashAndReset())) throw Damaged.Archive();

        var size = _input.Position - start;
        var footerCrc = ReadUInt32();
        var footer = _input.ReadBytes(6);
        if (Checksum.Of(footer, 0, 6) != footerCrc || (BinaryPrimitives.ReadUInt32LittleEndian(footer) + 1L) * 4 != size
            || !footer.AsSpan(4).SequenceEqual(_flags) || !_input.ReadBytes(2).AsSpan().SequenceEqual("YZ"u8)) throw Damaged.Archive();
        _isDone = true;

        byte Next()
        {
            var value = (byte)_input.ReadByte();
            crc.Update(value);
            return value;
        }
    }

    private void SkipPadding(long size)
    {
        for (; size % 4 != 0; size++) if (_input.ReadByte() != 0) throw Damaged.Archive();
    }

    private uint ReadUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(_input.ReadBytes(4));

    private void CheckCrc(byte[] data)
    {
        if (ReadUInt32() != Checksum.Of(data, 0, data.Length)) throw Damaged.Archive();
    }

    private static long ReadNumber(Func<byte> next)
    {
        var result = 0L;
        for (var shift = 0; shift < 63; shift += 7)
        {
            var value = next();
            result |= (long)(value & 0x7F) << shift;
            if (value < 0x80) return value == 0 && shift > 0 ? throw Damaged.Archive() : result;
        }
        throw Damaged.Archive();
    }

    /// <summary>How large the unpacked file is, from the index at the end of each stream. Null if that is not clear.</summary>
    public static long? FindSize(Stream file)
    {
        try
        {
            var (total, end) = (0L, file.Length);
            var footer = new byte[12];
            while (end > 0)
            {
                file.Position = end - 12;
                file.ReadExactly(footer);
                if (footer.All(b => b == 0)) { end -= 4; continue; } // padding
                var indexSize = (BinaryPrimitives.ReadUInt32LittleEndian(footer.AsSpan(4)) + 1L) * 4;
                file.Position = end - 12 - indexSize;
                var index = new ByteInput(new PartStream(file, indexSize));
                if (index.ReadByte() != 0) return null;
                var packed = 0L;
                for (var left = ReadNumber(() => (byte)index.ReadByte()); left > 0; left--)
                {
                    packed = checked(packed + (ReadNumber(() => (byte)index.ReadByte()) + 3) / 4 * 4);
                    total = checked(total + ReadNumber(() => (byte)index.ReadByte()));
                }
                end = end - 24 - indexSize - packed;
            }
            return end == 0 ? total : null;
        }
        catch (Exception ex) when (ex is ArchiveException or ArgumentException or EndOfStreamException or OverflowException or IOException) { return null; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _block?.Data.Dispose();
            _blocks.Dispose();
            (_check as IDisposable)?.Dispose();
        }
        base.Dispose(disposing);
    }

    private abstract class BlockCheck
    {
        public abstract void Add(ReadOnlySpan<byte> data);

        /// <summary>The checksum as the file holds it. Starts a new one.</summary>
        public abstract byte[] End();
    }

    private sealed class Crc32Check : BlockCheck
    {
        private readonly ICSharpCode.SharpZipLib.Checksum.Crc32 _crc = new();
        private readonly byte[] _copy = new byte[64 * 1024];

        public override void Add(ReadOnlySpan<byte> data)
        {
            for (; data.Length > 0; data = data[Math.Min(data.Length, _copy.Length)..])
            {
                var count = Math.Min(data.Length, _copy.Length);
                data[..count].CopyTo(_copy);
                _crc.Update(new ArraySegment<byte>(_copy, 0, count));
            }
        }

        public override byte[] End()
        {
            var result = (uint)_crc.Value;
            _crc.Reset();
            return BitConverter.GetBytes(result);
        }
    }

    private sealed class Crc64Check : BlockCheck
    {
        private static readonly ulong[] Table = MakeTable();
        private ulong _crc = ulong.MaxValue;

        private static ulong[] MakeTable()
        {
            var table = new ulong[256];
            for (var i = 0; i < 256; i++)
            {
                var value = (ulong)i;
                for (var bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? value >> 1 ^ 0xC96C5795D7870F42 : value >> 1;
                table[i] = value;
            }
            return table;
        }

        public override void Add(ReadOnlySpan<byte> data)
        {
            var crc = _crc;
            foreach (var b in data) crc = Table[(byte)(crc ^ b)] ^ crc >> 8;
            _crc = crc;
        }

        public override byte[] End()
        {
            var result = ~_crc;
            _crc = ulong.MaxValue;
            return BitConverter.GetBytes(result);
        }
    }

    private sealed class Sha256Check : BlockCheck, IDisposable
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public override void Add(ReadOnlySpan<byte> data) => _hash.AppendData(data);
        public override byte[] End() => _hash.GetHashAndReset();
        public void Dispose() => _hash.Dispose();
    }
}
