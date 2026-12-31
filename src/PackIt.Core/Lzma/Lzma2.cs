namespace SevenZip.Compression.LZMA;

/// <summary>PackIt's addition to the encoder: LZMA2, which is LZMA cut into chunks. Blocks can be compressed side by side and joined.</summary>
internal partial class Encoder
{
    /// <summary>The number that LZMA2 has in a .7z file for a dictionary of 2^bits bytes.</summary>
    public static byte Lzma2Property(int dictionaryBits) => (byte)((dictionaryBits - 12) * 2);

    public void Set(int dictionaryBits, int fastBytes)
    {
        _dictionarySize = 1u << dictionaryBits;
        _distTableSize = (uint)dictionaryBits * 2;
        _numFastBytes = (uint)fastBytes;
    }

    /// <summary>
    /// Compresses one block. The result does not refer to any other block. The stream still needs a zero after the last block.
    /// </summary>
    /// <param name="progress">Called with the number of bytes done since the last time. It can throw to stop.</param>
    public void WriteLzma2(byte[] data, int length, Stream output, Action<int> progress)
    {
        const int maxPacked = 1 << 16, maxUnpacked = 1 << 21;
        // The encoder can stop only every few kilobytes, so a chunk ends well before it is full.
        const int packedLimit = maxPacked - 10 * 1024, unpackedLimit = maxUnpacked - 16 * 1024;
        if (length == 0) return;

        using var chunk = new MemoryStream(maxPacked);
        var (isFirst, needsProperties, needsReset) = (true, true, true);
        _needReleaseMFStream = false;
        try
        {
            SetStreams(new MemoryStream(data, 0, length, writable: false), chunk, -1, -1);
            for (var finished = false; !finished;)
            {
                var start = (int)nowPos64;
                do CodeOneBlock(out _, out _, out finished);
                while (!finished && _rangeEncoder.GetProcessedSizeAdd() < packedLimit && nowPos64 - start < unpackedLimit);
                if (!finished) _rangeEncoder.FlushData();

                var (packed, unpacked) = ((int)chunk.Length, (int)nowPos64 - start);
                if (packed < unpacked)
                {
                    var reset = isFirst ? 3 : needsProperties ? 2 : needsReset ? 1 : 0;
                    output.WriteByte((byte)(0x80 | reset << 5 | (unpacked - 1) >> 16));
                    WriteSize(unpacked);
                    WriteSize(packed);
                    if (reset >= 2) output.WriteByte((byte)((_posStateBits * 5 + _numLiteralPosStateBits) * 9 + _numLiteralContextBits));
                    output.Write(chunk.GetBuffer(), 0, packed);
                    needsProperties = needsReset = false;
                }
                else
                {
                    // Does not get smaller, so it is stored. The reader does not see what the encoder learned from it.
                    output.WriteByte((byte)(isFirst ? 1 : 2));
                    WriteSize(unpacked);
                    output.Write(data, start, unpacked);
                    needsReset = true;
                }
                isFirst = false;
                chunk.SetLength(0);
                if (needsReset && !finished) StartAgain(data[nowPos64 - 1]);
                else _rangeEncoder.Init();
                progress(unpacked);
            }
        }
        finally { ReleaseStreams(); }

        // Sizes are saved as one less, highest byte first.
        void WriteSize(int size)
        {
            output.WriteByte((byte)((size - 1) >> 8));
            output.WriteByte((byte)(size - 1));
        }
    }

    private void StartAgain(byte previous)
    {
        Init();
        _previousByte = previous;
        FillDistancesPrices();
        FillAlignPrices();
        _lenEncoder.UpdateTables(1u << _posStateBits);
        _repMatchLenEncoder.UpdateTables(1u << _posStateBits);
    }
}
