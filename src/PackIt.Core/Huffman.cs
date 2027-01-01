namespace PackIt.Core;

/// <summary>Turns codes of up to 16 bits back into the values they stand for. Common values have short codes.</summary>
internal sealed class Huffman
{
    private const int Longest = 16, Quick = 10;
    private readonly int[] _quick = new int[1 << Quick]; // value * 32 + length
    private readonly int[] _ends = new int[Longest + 1], _starts = new int[Longest + 1], _offsets = new int[Longest + 1];
    private readonly int[] _values;

    /// <param name="lengths">How long the code of each value is; zero for a value that does not occur.</param>
    public Huffman(ReadOnlySpan<byte> lengths)
    {
        Span<int> counts = stackalloc int[Longest + 1];
        foreach (var length in lengths) counts[length]++;
        counts[0] = 0;
        int code = 0, offset = 0;
        for (var length = 1; length <= Longest; length++)
        {
            (_starts[length], _offsets[length]) = (code, offset);
            code += counts[length] << (Longest - length);
            offset += counts[length];
            _ends[length] = code;
        }
        if (code > 1 << Longest) throw Damaged.Archive();

        _values = new int[offset];
        Span<int> next = stackalloc int[Longest + 1];
        _offsets.CopyTo(next);
        for (var value = 0; value < lengths.Length; value++)
        {
            int length = lengths[value];
            if (length == 0) continue;
            var index = next[length]++;
            _values[index] = value;
            if (length > Quick) continue;
            var first = _starts[length] + ((index - _offsets[length]) << (Longest - length)) >> (Longest - Quick);
            _quick.AsSpan(first, 1 << (Quick - length)).Fill(value << 5 | length);
        }
    }

    /// <param name="bits">The next 16 bits, of which the code is the start.</param>
    public (int Value, int Length) Find(int bits)
    {
        var quick = _quick[bits >> (Longest - Quick)];
        if (quick != 0) return (quick >> 5, quick & 31);
        for (var length = Quick + 1; length <= Longest; length++)
            if (bits < _ends[length]) return (_values[_offsets[length] + ((bits - _starts[length]) >> (Longest - length))], length);
        throw Damaged.Archive();
    }
}
