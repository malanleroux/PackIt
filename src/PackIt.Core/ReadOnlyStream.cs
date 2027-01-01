namespace PackIt.Core;

/// <summary>A stream that can only be read. Unless <see cref="CanSeek"/> says otherwise, only from the start to the end.</summary>
internal abstract class ReadOnlyStream : Stream
{
    public abstract override int Read(Span<byte> buffer);
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) =>
        Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => Position + offset, _ => Length + offset };
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <summary>Reads and forgets this many bytes. Throws if there are fewer.</summary>
    public static void Skip(Stream stream, long count)
    {
        var buffer = new byte[(int)Math.Min(count, 64 * 1024)];
        while (count > 0)
        {
            var read = stream.Read(buffer, 0, (int)Math.Min(count, buffer.Length));
            if (read == 0) throw Damaged.EndsTooEarly();
            count -= read;
        }
    }
}

/// <summary>Reads quickly byte by byte, and knows how far it is. Reading beyond the end throws, because some decoders would go on forever.</summary>
internal sealed class ByteInput(Stream inner) : ReadOnlyStream
{
    private readonly byte[] _buffer = new byte[64 * 1024];
    private int _next, _filled;
    private long _before; // the position of the buffer

    public override long Position { get => _before + _next; set => throw new NotSupportedException(); }

    public bool IsAtEnd => _next == _filled && !Fill();

    private bool Fill()
    {
        _before += _filled;
        _next = 0;
        _filled = inner.Read(_buffer, 0, _buffer.Length);
        return _filled > 0;
    }

    /// <summary>The next byte, which stays the next one. There has to be one.</summary>
    public byte Peek() => IsAtEnd ? throw Damaged.EndsTooEarly() : _buffer[_next];

    public override int ReadByte()
    {
        var value = Peek();
        _next++;
        return value;
    }

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0) return 0;
        Peek();
        var count = Math.Min(buffer.Length, _filled - _next);
        _buffer.AsSpan(_next, count).CopyTo(buffer);
        _next += count;
        return count;
    }

    /// <summary>Like Read, but what turns out not to be needed can be given back with <see cref="GiveBack"/>.</summary>
    public int Take(Span<byte> buffer) => Read(buffer);

    /// <summary>Goes back over some of what the last <see cref="Take"/> returned.</summary>
    public void GiveBack(int count) => _next -= count;

    public byte[] ReadBytes(int count)
    {
        var bytes = new byte[count];
        ReadExactly(bytes);
        return bytes;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>A part of another stream. Skips what is left of it only when <see cref="SkipRest"/> is called.</summary>
internal sealed class PartStream(Stream inner, long size) : ReadOnlyStream
{
    private long _left = size;

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0 || _left == 0) return 0;
        var read = inner.Read(buffer[..(int)Math.Min(buffer.Length, _left)]);
        if (read == 0) throw Damaged.EndsTooEarly();
        _left -= read;
        return read;
    }

    public void SkipRest()
    {
        Skip(inner, _left);
        _left = 0;
    }
}

internal static class Damaged
{
    public static ArchiveException Archive(Exception? inner = null) => new(T("The archive is damaged."), inner);
    public static ArchiveException EndsTooEarly() => new(T("The archive is damaged: it ends too early."));
    public static ArchiveException Checksum() => new(T("Checksum mismatch: the data is damaged."));
}
