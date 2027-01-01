using System.Buffers.Binary;
using System.IO.Compression;
using ICSharpCode.SharpZipLib.Zip.Compression;

namespace PackIt.Core;

/// <summary>
/// Unpacks gzip files. The library of .NET does it quickly and checks the contents, but takes a file that was cut short for a
/// complete one. This class notices that.
/// </summary>
/// <param name="file">The compressed file, which is closed at the end.</param>
/// <param name="again">Opens the file a second time, for the check.</param>
internal sealed class GzipReader(Stream file, Func<Stream> again) : ReadOnlyStream
{
    private readonly GZipStream _gzip = new(file, CompressionMode.Decompress);
    private long _size;
    private bool _isComplete;

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0) return 0;
        var read = _gzip.Read(buffer);
        _size += read;
        if (read > 0 || _isComplete) return read;
        _isComplete = IsComplete();
        return _isComplete ? 0 : throw Damaged.EndsTooEarly();
    }

    private bool IsComplete()
    {
        using var file = again();
        if (file.Length < 18) return false;
        // The file ends with the size. Only if it consists of several parts, or something was added, a closer look is needed.
        var end = new byte[4];
        file.Position = file.Length - 4;
        file.ReadExactly(end);
        if (BinaryPrimitives.ReadUInt32LittleEndian(end) == (uint)_size) return true;

        file.Position = 0;
        using var input = new ByteInput(file);
        try
        {
            for (var isFirst = true; ; isFirst = false)
            {
                if (input.IsAtEnd) return !isFirst;
                if (input.Peek() != 0x1F) return !isFirst; // something else was added, which everyone ignores
                SkipPart(input);
            }
        }
        catch (ArchiveException) { return false; }
    }

    private static void SkipPart(ByteInput input)
    {
        const int hasCheck = 2, hasExtra = 4, hasName = 8, hasComment = 16;
        int flags = input.ReadBytes(10)[3];
        if ((flags & hasExtra) != 0) input.ReadBytes(BinaryPrimitives.ReadUInt16LittleEndian(input.ReadBytes(2)));
        for (var texts = ((flags & hasName) != 0 ? 1 : 0) + ((flags & hasComment) != 0 ? 1 : 0); texts > 0; texts--)
            while (input.ReadByte() != 0) { }
        if ((flags & hasCheck) != 0) input.ReadBytes(2);

        var inflater = new Inflater(noHeader: true);
        byte[] next = new byte[4096], unpacked = new byte[64 * 1024];
        while (!inflater.IsFinished)
        {
            if (inflater.IsNeedingInput) inflater.SetInput(next, 0, input.Take(next));
            try { inflater.Inflate(unpacked); }
            catch (ICSharpCode.SharpZipLib.SharpZipBaseException ex) { throw Damaged.Archive(ex); }
        }
        input.GiveBack(inflater.RemainingInput);
        input.ReadBytes(8);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _gzip.Dispose();
        base.Dispose(disposing);
    }
}
