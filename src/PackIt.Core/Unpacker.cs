using System.Buffers.Binary;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.LZMA;
using SharpCompress.Compressors.Lzw;
using SharpCompress.Compressors.ZStandard;

namespace PackIt.Core;

/// <summary>A way to compress one stream of data, without file names or folders. Linux and macOS programs first put files together in a tar.</summary>
/// <param name="Open">Gives the contents. It gets the file, and a way to open it once more. Reading them to the end finds damage, unless the type has no checksum.</param>
internal sealed record Unpacker(string Name, Func<Stream, Func<Stream>, Stream> Open)
{
    private static readonly Unpacker
        Gzip = new("GZip", (s, again) => new GzipReader(s, again)),
        BZip2 = new("BZip2", (s, _) => BZip2Stream.Create(s, SharpCompress.Compressors.CompressionMode.Decompress, decompressConcatenated: true)),
        Xz = new("XZ", (s, _) => new Members(s, NextXz)),
        Zstandard = new("Zstandard", (s, _) => new DecompressionStream(s)),
        Lzip = new("LZip", (s, _) => new Members(s, input => input.IsAtEnd || input.Peek() != 'L' ? null : new LzipStream(input))),
        Lzw = new("LZW", (s, _) => new LzwStream(s)),
        Lzma = new("LZMA", OpenLzma);

    /// <summary>Returns null if the file is not compressed in one of these ways.</summary>
    public static Unpacker? For(ArchiveFile file) => file.Start(6) switch
    {
        [0x1F, 0x8B, ..] => Gzip,
        [(byte)'B', (byte)'Z', (byte)'h', >= (byte)'1' and <= (byte)'9', ..] => BZip2,
        [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00] => Xz,
        [0x28, 0xB5, 0x2F, 0xFD, ..] or [>= 0x50 and <= 0x5F, 0x2A, 0x4D, 0x18, ..] => Zstandard, // the second one starts with something to skip
        [(byte)'L', (byte)'Z', (byte)'I', (byte)'P', 1, ..] => Lzip,
        [0x1F, 0x9D, ..] => Lzw,
        // This one has nothing to recognise it by but its name.
        [< 225, ..] when Path.GetExtension(SplitFiles.WithoutNumber(file.Path)).ToLowerInvariant() is ".lzma" or ".tlz" => Lzma,
        _ => null,
    };

    /// <summary>What the file says about its contents, without unpacking it. A size of zero means that it does not say.</summary>
    public (string? Name, DateTime? Modified, long Size) Describe(ArchiveFile file)
    {
        try
        {
            using var stream = file.Open();
            if (this == Xz) return (null, null, XzStream.FindSize(stream) ?? 0);
            var start = new byte[18];
            stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
            if (this == Lzma) return (null, null, Math.Max(0, BinaryPrimitives.ReadInt64LittleEndian(start.AsSpan(5))));
            if (this == Zstandard) return (null, null, SizeInZstandard(start));
            if (this == Lzip)
            {
                var end = ReadEnd(16);
                return (null, null, BinaryPrimitives.ReadInt64LittleEndian(end.AsSpan(8)) == stream.Length ? BinaryPrimitives.ReadInt64LittleEndian(end) : 0);
            }
            if (this != Gzip) return default;

            var time = BinaryPrimitives.ReadUInt32LittleEndian(start.AsSpan(4));
            long size = BinaryPrimitives.ReadUInt32LittleEndian(ReadEnd(4)); // only the last part of it, so for a large file it is wrong
            return (ReadName(), time == 0 ? null : DateTime.UnixEpoch.AddSeconds(time).ToLocalTime(), size > stream.Length / 2 ? size : 0);

            byte[] ReadEnd(int count)
            {
                var end = new byte[count];
                stream.Position = Math.Max(0, stream.Length - count);
                stream.ReadExactly(end);
                return end;
            }

            string? ReadName()
            {
                const int hasExtra = 4, hasName = 8;
                if ((start[3] & hasName) == 0) return null;
                stream.Position = (start[3] & hasExtra) != 0 ? 12 + BinaryPrimitives.ReadUInt16LittleEndian(start.AsSpan(10)) : 10;
                var bytes = new List<byte>();
                for (int b; bytes.Count < 1024 && (b = stream.ReadByte()) > 0;) bytes.Add((byte)b);
                return ZipNames.Guess([.. bytes]);
            }
        }
        catch (IOException) { return default; } // too short, which unpacking will tell
    }

    private static long SizeInZstandard(byte[] start)
    {
        if (start[0] != 0x28) return 0;
        var flags = start[4];
        var isWhole = (flags & 0x20) != 0;
        var at = 5 + (isWhole ? 0 : 1) + (flags & 3) switch { 3 => 4, var bytes => bytes };
        var size = (flags >> 6) switch
        {
            0 => isWhole ? start[at] : 0UL,
            1 => BinaryPrimitives.ReadUInt16LittleEndian(start.AsSpan(at)) + 256UL,
            2 => BinaryPrimitives.ReadUInt32LittleEndian(start.AsSpan(at)),
            _ => BinaryPrimitives.ReadUInt64LittleEndian(start.AsSpan(at)),
        };
        return size > long.MaxValue ? 0 : (long)size;
    }

    private static Stream? NextXz(ByteInput input)
    {
        // Zeros are allowed between the streams, and at the end.
        while (!input.IsAtEnd && input.Peek() == 0) input.ReadByte();
        return input.IsAtEnd ? null : new XzStream(input);
    }

    private static Stream OpenLzma(Stream file, Func<Stream> again)
    {
        var start = new byte[13];
        file.ReadExactly(start);
        return LzmaStream.Create(start[..5], file, -1, BinaryPrimitives.ReadInt64LittleEndian(start.AsSpan(5)));
    }

    /// <summary>Reads several compressed streams behind each other as one. Programs that work on all processor cores write them like that.</summary>
    private sealed class Members(Stream file, Func<ByteInput, Stream?> next) : ReadOnlyStream
    {
        private readonly ByteInput _input = new(file);
        private Stream? _current;
        private bool _isDone;

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0) return 0;
            while (!_isDone)
            {
                _current ??= next(_input);
                if (_current is null) break;
                var read = _current.Read(buffer);
                if (read > 0) return read;
                _current.Dispose();
                _current = null;
            }
            _isDone = true;
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _current?.Dispose();
                _input.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private sealed class LzipStream : ReadOnlyStream
    {
        private readonly ByteInput _input;
        private readonly Stream _data;
        private readonly long _start;
        private readonly ICSharpCode.SharpZipLib.Checksum.Crc32 _crc = new();
        private readonly byte[] _copy = new byte[64 * 1024];
        private long _size;
        private bool _isDone;

        public LzipStream(ByteInput input)
        {
            (_input, _start) = (input, input.Position);
            var header = input.ReadBytes(6);
            if (!header.AsSpan().StartsWith("LZIP\x1"u8)) throw Damaged.Archive();
            var size = 1u << (header[5] & 31);
            size -= size / 16 * (uint)(header[5] >> 5);
            _data = LzmaStream.Create([93, .. BitConverter.GetBytes(size)], input, leaveOpen: true); // it always has these settings
        }

        public override int Read(Span<byte> buffer)
        {
            if (_isDone || buffer.Length == 0) return 0;
            var read = _data.Read(_copy, 0, Math.Min(buffer.Length, _copy.Length));
            _crc.Update(new ArraySegment<byte>(_copy, 0, read));
            _copy.AsSpan(0, read).CopyTo(buffer);
            _size += read;
            if (read > 0) return read;
            _isDone = true;
            var end = _input.ReadBytes(20);
            if (BinaryPrimitives.ReadUInt32LittleEndian(end) != (uint)_crc.Value || BinaryPrimitives.ReadInt64LittleEndian(end.AsSpan(4)) != _size
                || BinaryPrimitives.ReadInt64LittleEndian(end.AsSpan(12)) != _input.Position - _start) throw Damaged.Checksum();
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _data.Dispose();
            base.Dispose(disposing);
        }
    }
}
