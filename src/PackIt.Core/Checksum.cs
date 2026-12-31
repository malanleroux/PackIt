namespace PackIt.Core;

/// <summary>CRC-32, as used by zip, gzip and 7z.</summary>
internal static class Checksum
{
    private const uint Polynomial = 0xEDB88320;

    public static uint Of(byte[] data, int start, int length)
    {
        var crc = new ICSharpCode.SharpZipLib.Checksum.Crc32();
        crc.Update(new ArraySegment<byte>(data, start, length));
        return (uint)crc.Value;
    }

    /// <summary>The checksum of two parts together, from those of each part. This is the method that zlib uses.</summary>
    public static uint Join(uint first, uint second, long secondLength)
    {
        if (secondLength == 0) return first;
        // Adding zeros to the end of the first part is a linear operation on its bits, so it can be done as a matrix.
        Span<uint> even = stackalloc uint[32], odd = stackalloc uint[32];
        odd[0] = Polynomial; // one zero bit
        for (var i = 1; i < 32; i++) odd[i] = 1u << (i - 1);
        Square(even, odd); // two
        Square(odd, even); // four
        while (true)
        {
            Square(even, odd);
            if ((secondLength & 1) != 0) first = Times(even, first);
            if ((secondLength >>= 1) == 0) break;
            Square(odd, even);
            if ((secondLength & 1) != 0) first = Times(odd, first);
            if ((secondLength >>= 1) == 0) break;
        }
        return first ^ second;
    }

    private static uint Times(ReadOnlySpan<uint> matrix, uint vector)
    {
        uint sum = 0;
        for (var i = 0; vector != 0; i++, vector >>= 1)
            if ((vector & 1) != 0) sum ^= matrix[i];
        return sum;
    }

    private static void Square(Span<uint> result, ReadOnlySpan<uint> matrix)
    {
        for (var i = 0; i < 32; i++) result[i] = Times(matrix, matrix[i]);
    }
}
