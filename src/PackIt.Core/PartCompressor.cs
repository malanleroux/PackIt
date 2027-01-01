using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Compression;
using SharpCompress.Compressors.ZStandard;
using SharpCompress.Compressors.ZStandard.Unsafe;

namespace PackIt.Core;

/// <summary>A part of a file after compression. <paramref name="Crc"/> and <paramref name="Length"/> are those of the original data.</summary>
internal readonly record struct Part(ArraySegment<byte> Data, uint Crc, int Length);

/// <summary>Compresses parts of a file by themselves, on any thread. The results, one after another, are valid data for the whole file.</summary>
/// <param name="check">Throws after a cancel. Called often enough that nobody has to wait for a whole part, which can take seconds.</param>
/// <param name="asIs">With <see cref="ZipLevel.Store"/>, leaves the data as it is. Otherwise it still becomes valid Deflate data.</param>
internal sealed class PartCompressor(PackMethod method, ZipLevel level, Action check, bool asIs = true) : IDisposable
{
    private readonly ConcurrentBag<Compressor> _zstandard = [];

    /// <summary>Larger parts compress slightly better. Zstandard looks back much further than Deflate, so it needs them most.</summary>
    public int PartSize { get; } = method == PackMethod.Zstandard ? 4 << 20 : 1 << 20;

    public Part Compress(byte[] data, int length, bool isLast)
    {
        check();
        var crc = Checksum.Of(data, 0, length);
        if (level == ZipLevel.Store && asIs) return new Part(data.AsSpan(0, length).ToArray(), crc, length);
        return new Part(method == PackMethod.Zstandard ? Zstandard(data, length) : Deflate(data, length, isLast), crc, length);
    }

    private ArraySegment<byte> Deflate(byte[] data, int length, bool isLast)
    {
        if (length == 0) return isLast ? new byte[] { 3, 0 } : []; // only an end; .NET would write nothing at all
        var output = new MemoryStream(length / 2 + 64);
        using var deflate = new DeflateStream(output, level switch
        {
            ZipLevel.Store => CompressionLevel.NoCompression,
            ZipLevel.Fast => CompressionLevel.Fastest,
            ZipLevel.Maximum => CompressionLevel.SmallestSize,
            _ => CompressionLevel.Optimal,
        }, leaveOpen: true);
        deflate.Write(data, 0, length);
        // Flushing ends the part at a whole byte without ending the data. What closing adds after that is left out.
        deflate.Flush();
        if (isLast) deflate.Dispose();
        if (output.Length > length) return Stored(data, length, isLast);
        return new ArraySegment<byte>(output.GetBuffer(), 0, (int)output.Length);
    }

    /// <summary>Deflate data that holds everything as it is. Without this, photos and videos could grow by 5 percent.</summary>
    private static ArraySegment<byte> Stored(byte[] data, int length, bool isLast)
    {
        const int most = ushort.MaxValue;
        var result = new byte[length + 5 * ((length + most - 1) / most)];
        for (int from = 0, to = 0; from < length;)
        {
            var size = Math.Min(most, length - from);
            result[to] = (byte)(isLast && from + size == length ? 1 : 0);
            BitConverter.TryWriteBytes(result.AsSpan(to + 1), (ushort)size);
            BitConverter.TryWriteBytes(result.AsSpan(to + 3), (ushort)~size);
            data.AsSpan(from, size).CopyTo(result.AsSpan(to + 5));
            (from, to) = (from + size, to + 5 + size);
        }
        return result;
    }

    private ArraySegment<byte> Zstandard(byte[] data, int length)
    {
        if (!_zstandard.TryTake(out var compressor))
        {
            compressor = new Compressor(level switch { ZipLevel.Fast => 1, ZipLevel.Maximum => 19, _ => 5 });
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
        }
        ArraySegment<byte> result;
        try { result = level == ZipLevel.Maximum ? InSteps(compressor, data, length) : compressor.Wrap(data.AsSpan(0, length)).ToArray(); }
        catch { compressor.Dispose(); throw; } // it stopped halfway, so it cannot be used for another part
        _zstandard.Add(compressor);
        return result;
    }

    /// <summary>For the slowest level, where one part takes seconds. At the other levels, steps would make the result larger.</summary>
    private ArraySegment<byte> InSteps(Compressor compressor, byte[] data, int length)
    {
        var output = new MemoryStream(length / 2 + 64);
        var stream = new CompressionStream(output, compressor, bufferSize: 0, preserveCompressor: true, leaveOpen: true);
        stream.SetPledgedSrcSize((ulong)length);
        for (int from = 0, size; from < length; from += size)
        {
            check();
            stream.Write(data, from, size = Math.Min(128 * 1024, length - from));
        }
        stream.Dispose(); // writes the end, so not after a cancel
        return new ArraySegment<byte>(output.GetBuffer(), 0, (int)output.Length);
    }

    public static byte[] Rent(int size) => ArrayPool<byte>.Shared.Rent(size);
    public static void Return(byte[] buffer) => ArrayPool<byte>.Shared.Return(buffer);

    public void Dispose()
    {
        foreach (var compressor in _zstandard) compressor.Dispose();
    }
}
