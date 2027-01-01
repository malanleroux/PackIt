using System.Formats.Tar;

namespace PackIt.Core;

/// <summary>Writes a .tar.gz, the usual archive on Linux and macOS.</summary>
internal static class TarGzWriter
{
    public static void Write(Stream output, IReadOnlyList<InputFile> inputs, ZipLevel level, ProgressTracker tracker)
    {
        using var gzip = new ParallelGzipStream(output, level, tracker);
        WriteFiles(gzip, inputs, tracker);
        gzip.Complete();
    }

    /// <summary>Writes a tar without compression, or the rest of one.</summary>
    public static void WriteFiles(Stream output, IReadOnlyList<InputFile> inputs, ProgressTracker tracker)
    {
        if (inputs.Count == 0)
        {
            output.Write(new byte[2 * TarHeader.BlockSize]); // the mark for the end, which the library leaves out then
            return;
        }
        using var tar = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true);
        foreach (var input in inputs)
        {
            tracker.StartFile(input.EntryName);
            var entry = new PaxTarEntry(input.IsDirectory ? TarEntryType.Directory : TarEntryType.RegularFile, input.EntryName)
            {
                ModificationTime = input.Modified,
                Mode = (UnixFileMode)Convert.ToInt32(input.IsDirectory ? "755" : "644", 8),
            };
            if (input.IsDirectory)
            {
                tar.WriteEntry(entry);
                continue;
            }
            using var file = new FixedSizeStream(input, tracker);
            entry.DataStream = file;
            tar.WriteEntry(entry);
        }
    }

    /// <summary>A file as large as it is now, even while another program adds to it. The size comes before the data in a tar.</summary>
    private sealed class FixedSizeStream(InputFile input, ProgressTracker tracker) : Stream
    {
        private readonly FileStream _file = input.Open();
        private long? _length;
        private long _position;

        public override long Length => _length ??= _file.Length;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var wanted = (int)Math.Min(buffer.Length, Length - _position);
            if (wanted == 0) return 0;
            var read = _file.Read(buffer[..wanted]);
            if (read == 0) throw input.BecameSmaller();
            _position += read;
            tracker.Add(read);
            return read;
        }

        public override long Position { get => _position; set => Seek(value, SeekOrigin.Begin); }

        public override long Seek(long offset, SeekOrigin origin) => _position = _file.Seek(origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => Length + offset,
        }, SeekOrigin.Begin);

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _file.Dispose();
            base.Dispose(disposing);
        }
    }
}

/// <summary>Writes gzip, compressing on all processor cores.</summary>
internal sealed class ParallelGzipStream : Stream
{
    private readonly Stream _output;
    private readonly PartCompressor _compressor;
    private readonly OrderedJobs<Part> _jobs;
    private byte[] _buffer;
    private int _used;
    private uint _crc;
    private long _length;

    public ParallelGzipStream(Stream output, ZipLevel level, ProgressTracker tracker)
    {
        _output = output;
        _compressor = new PartCompressor(PackMethod.Deflate, level, tracker.Check, asIs: false);
        _buffer = PartCompressor.Rent(_compressor.PartSize);
        _jobs = new OrderedJobs<Part>(OrderedJobs<Part>.AllCores * 2, part =>
        {
            _output.Write(part.Data);
            _crc = Checksum.Join(_crc, part.Crc, part.Length);
            _length += part.Length;
        });
        _output.Write([0x1F, 0x8B, 8, 0, 0, 0, 0, 0, 0, 0xFF]); // no name, no time, unknown system
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            if (_used == _compressor.PartSize) Send(isLast: false);
            var n = Math.Min(data.Length, _compressor.PartSize - _used);
            data[..n].CopyTo(_buffer.AsSpan(_used));
            _used += n;
            data = data[n..];
        }
    }

    private void Send(bool isLast)
    {
        var (buffer, used) = (_buffer, _used);
        _buffer = PartCompressor.Rent(_compressor.PartSize);
        _used = 0;
        _jobs.Add(() =>
        {
            var part = _compressor.Compress(buffer, used, isLast);
            PartCompressor.Return(buffer);
            return part;
        });
    }

    /// <summary>Writes the end. Without it, the file is not complete.</summary>
    public void Complete()
    {
        Send(isLast: true);
        _jobs.Complete();
        _output.Write(BitConverter.GetBytes(_crc));
        _output.Write(BitConverter.GetBytes((uint)_length));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _jobs.Dispose();
            _compressor.Dispose();
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override void Flush() { }
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
