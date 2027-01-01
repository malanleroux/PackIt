using System.Buffers.Binary;

namespace PackIt.Core;

/// <summary>Unpacks the blocks of a folder in a CAB file, which have to come in order.</summary>
internal abstract class CabCodec
{
    public const int LargestBlock = 32 * 1024;

    /// <param name="output">Exactly as large as the contents of the block.</param>
    public abstract void Unpack(byte[] block, Span<byte> output);
}

internal sealed class CabStored : CabCodec
{
    public override void Unpack(byte[] block, Span<byte> output)
    {
        if (block.Length != output.Length) throw Damaged.Archive();
        block.CopyTo(output);
    }
}

/// <summary>Deflate, except that each block can repeat data from earlier ones. The library of .NET cannot be told about those.</summary>
internal sealed class CabMsZip : CabCodec
{
    private static readonly Huffman FixedLiterals = MakeFixed(), FixedDistances = new([.. Enumerable.Repeat((byte)5, 30)]);
    private static ReadOnlySpan<byte> LengthOrder => [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];

    // The last block, and behind it the one being unpacked.
    private readonly byte[] _window = new byte[2 * LargestBlock];
    private byte[] _block = [];
    private int _next, _at;
    private uint _bits;
    private int _count;

    private static Huffman MakeFixed()
    {
        var lengths = new byte[288];
        lengths.AsSpan(0, 144).Fill(8);
        lengths.AsSpan(144, 112).Fill(9);
        lengths.AsSpan(256, 24).Fill(7);
        lengths.AsSpan(280, 8).Fill(8);
        return new(lengths);
    }

    public override void Unpack(byte[] block, Span<byte> output)
    {
        if (!block.AsSpan().StartsWith("CK"u8)) throw Damaged.Archive();
        (_block, _next, _at, _bits, _count) = (block, 2, LargestBlock, 0, 0);
        bool isLast;
        do
        {
            isLast = Take(1) == 1;
            switch (Take(2))
            {
                case 0: Copy(); break;
                case 1: Unpack(FixedLiterals, FixedDistances); break;
                case 2:
                    var (literals, distances) = ReadCodes();
                    Unpack(literals, distances);
                    break;
                default: throw Damaged.Archive();
            }
        }
        while (!isLast);
        var size = _at - LargestBlock;
        if (size != output.Length) throw Damaged.Archive();
        _window.AsSpan(LargestBlock, size).CopyTo(output);
        // Keep the last 32 KB. Only the last block of all is smaller, but a wrong file may have such a block earlier.
        Buffer.BlockCopy(_window, size, _window, 0, LargestBlock);
    }

    private void Fill(int count)
    {
        while (_count < count)
        {
            // Looking for a code may go beyond the end, using bits from there may not.
            if (_next < _block.Length) _bits |= (uint)_block[_next] << _count;
            else if (_next > _block.Length + 4) throw Damaged.EndsTooEarly();
            _next++;
            _count += 8;
        }
    }

    private int Take(int count)
    {
        if (count == 0) return 0;
        Fill(count);
        var value = (int)(_bits & (1u << count) - 1);
        _bits >>= count;
        _count -= count;
        return value;
    }

    private int Take(Huffman codes)
    {
        Fill(16);
        // The bits of a code come the other way round.
        var bits = _bits & 0xFFFF;
        bits = (bits & 0x5555) << 1 | bits >> 1 & 0x5555;
        bits = (bits & 0x3333) << 2 | bits >> 2 & 0x3333;
        bits = (bits & 0x0F0F) << 4 | bits >> 4 & 0x0F0F;
        bits = (bits & 0x00FF) << 8 | bits >> 8;
        var (value, length) = codes.Find((int)bits);
        _bits >>= length;
        _count -= length;
        return value;
    }

    private void Copy()
    {
        Take(_count & 7);
        int size = Take(16), check = Take(16);
        if ((size ^ check) != 0xFFFF) throw Damaged.Archive();
        for (; size > 0; size--) Write((byte)Take(8));
    }

    private void Write(byte value)
    {
        if (_at == _window.Length) throw Damaged.Archive();
        _window[_at++] = value;
    }

    private (Huffman Literals, Huffman Distances) ReadCodes()
    {
        int literals = Take(5) + 257, distances = Take(5) + 1, count = Take(4) + 4;
        var lengths = new byte[19];
        for (var i = 0; i < count; i++) lengths[LengthOrder[i]] = (byte)Take(3);
        var codes = new Huffman(lengths);
        lengths = new byte[literals + distances];
        for (var i = 0; i < lengths.Length;)
        {
            var value = Take(codes);
            if (value < 16)
            {
                lengths[i++] = (byte)value;
                continue;
            }
            if (value == 16 && i == 0) throw Damaged.Archive();
            var repeated = value == 16 ? lengths[i - 1] : (byte)0;
            var times = value switch { 16 => 3 + Take(2), 17 => 3 + Take(3), _ => 11 + Take(7) };
            if (i + times > lengths.Length) throw Damaged.Archive();
            for (; times > 0; times--) lengths[i++] = repeated;
        }
        return (new(lengths.AsSpan(0, literals)), new(lengths.AsSpan(literals)));
    }

    private void Unpack(Huffman literals, Huffman distances)
    {
        while (true)
        {
            var value = Take(literals);
            if (value < 256)
            {
                Write((byte)value);
                continue;
            }
            if (value == 256) return;
            value -= 257;
            if (value > 28) throw Damaged.Archive();
            var length = value < 8 ? value + 3 : value == 28 ? 258 : (4 + (value & 3) << (value >> 2) - 1) + 3 + Take((value >> 2) - 1);
            value = Take(distances);
            if (value > 29) throw Damaged.Archive();
            var distance = value < 4 ? value + 1 : (2 + (value & 1) << (value >> 1) - 1) + 1 + Take((value >> 1) - 1);
            if (distance > LargestBlock || _at + length > _window.Length) throw Damaged.Archive();
            for (; length > 0; length--, _at++) _window[_at] = _window[_at - distance];
        }
    }
}

/// <summary>LZX, which Windows uses for its updates and help files.</summary>
internal sealed class CabLzx : CabCodec
{
    private const int LengthCodes = 249;
    private enum BlockKind { None, Verbatim, Aligned, Stored }

    private static readonly int[] Starts = new int[51];
    private static readonly byte[] ExtraBits = new byte[51];

    private readonly byte[] _window;
    private readonly byte[] _mainLengths, _lengthLengths = new byte[LengthCodes];
    private Huffman? _main, _lengths, _aligned;
    private BlockKind _kind;
    private int _left; // of the current block, which may be larger or smaller than what CAB calls a block
    private bool _isOdd;
    private int _at;
    private int _r0 = 1, _r1 = 1, _r2 = 1;
    private long _total;
    private bool _isStarted, _hasPrograms;
    private int _programSize;

    private byte[] _block = [];
    private int _next;
    private uint _bits;
    private int _count;

    static CabLzx()
    {
        for (var slot = 0; slot < ExtraBits.Length; slot++)
        {
            ExtraBits[slot] = (byte)(slot < 4 ? 0 : Math.Min(17, slot / 2 - 1));
            if (slot > 0) Starts[slot] = Starts[slot - 1] + (1 << ExtraBits[slot - 1]);
        }
    }

    public CabLzx(int windowBits)
    {
        if (windowBits is < 15 or > 21) throw Damaged.Archive();
        _window = new byte[1 << windowBits];
        var slots = windowBits switch { 20 => 42, 21 => 50, _ => windowBits * 2 };
        _mainLengths = new byte[256 + 8 * slots];
    }

    public override void Unpack(byte[] block, Span<byte> output)
    {
        // What was left of the last block only filled it up to an even number of bytes.
        (_block, _next, _bits, _count) = (block, 0, 0, 0);
        if (!_isStarted)
        {
            _isStarted = true;
            if (Take(1) == 1) _programSize = Take(16) << 16 | Take(16);
        }
        var start = _at;
        for (var done = 0; done < output.Length;)
        {
            if (_left == 0) StartBlock();
            var count = Math.Min(_left, output.Length - done);
            if (_kind == BlockKind.Stored) for (var i = 0; i < count; i++) Write(TakeByte());
            else
            {
                var written = UnpackSome(count, output.Length - done);
                if (written > _left) throw Damaged.Archive();
                count = written;
            }
            done += count;
            _left -= count;
        }
        // A block never wraps around in the window, because its size is a multiple of it. A wrong file may have smaller ones.
        for (var i = 0; i < output.Length; i++) output[i] = _window[start + i & _window.Length - 1];
        if (_hasPrograms && _programSize != 0 && _total < 32768L * LargestBlock) RestorePrograms(output);
        _total += output.Length;
    }

    private void Fill(int count)
    {
        while (_count < count)
        {
            if (_next > _block.Length + 4) throw Damaged.EndsTooEarly();
            var low = _next < _block.Length ? _block[_next] : 0;
            var high = _next + 1 < _block.Length ? _block[_next + 1] : 0;
            _next += 2;
            _bits |= (uint)(high << 8 | low) << (16 - _count);
            _count += 16;
        }
    }

    private void Drop(int count)
    {
        _bits <<= count;
        _count -= count;
    }

    private int Take(int count)
    {
        if (count == 0) return 0;
        if (count > 16) return Take(count - 16) << 16 | Take(16);
        Fill(count);
        var value = (int)(_bits >> (32 - count));
        Drop(count);
        return value;
    }

    private int Take(Huffman codes)
    {
        Fill(16);
        var (value, length) = codes.Find((int)(_bits >> 16));
        Drop(length);
        return value;
    }

    private byte TakeByte()
    {
        if (_next >= _block.Length) throw Damaged.EndsTooEarly();
        return _block[_next++];
    }

    private void Write(byte value)
    {
        _window[_at] = value;
        _at = _at + 1 & _window.Length - 1;
    }

    private void StartBlock()
    {
        if (_isOdd && _next < _block.Length && _count == 0 && _next > 0) _next++; // the byte that makes it even
        _isOdd = false;
        _kind = (BlockKind)Take(3);
        _left = Take(16) << 8 | Take(8);
        if (_left == 0) throw Damaged.Archive();
        switch (_kind)
        {
            case BlockKind.Aligned:
            case BlockKind.Verbatim:
                if (_kind == BlockKind.Aligned)
                {
                    var aligned = new byte[8];
                    for (var i = 0; i < aligned.Length; i++) aligned[i] = (byte)Take(3);
                    _aligned = new(aligned);
                }
                ReadLengths(_mainLengths.AsSpan(0, 256));
                ReadLengths(_mainLengths.AsSpan(256));
                _main = new(_mainLengths);
                _hasPrograms |= _mainLengths[0xE8] != 0;
                ReadLengths(_lengthLengths);
                _lengths = new(_lengthLengths);
                break;
            case BlockKind.Stored:
                _hasPrograms = true;
                // On to the next 16 bits, and a whole 16 if already there. More may have been read than was used.
                Fill(1);
                Drop((_count - 1) % 16 + 1);
                _next -= _count / 8;
                (_bits, _count) = (0, 0);
                (_r0, _r1, _r2) = (TakeNumber(), TakeNumber(), TakeNumber());
                _isOdd = _left % 2 == 1;
                break;
            default: throw Damaged.Archive();
        }

        int TakeNumber() => TakeByte() | TakeByte() << 8 | TakeByte() << 16 | TakeByte() << 24;
    }

    /// <summary>The lengths are stored as the difference with those of the block before.</summary>
    private void ReadLengths(Span<byte> lengths)
    {
        var small = new byte[20];
        for (var i = 0; i < small.Length; i++) small[i] = (byte)Take(4);
        var codes = new Huffman(small);
        for (var i = 0; i < lengths.Length;)
        {
            var value = Take(codes);
            var times = value switch { 17 => 4 + Take(4), 18 => 20 + Take(5), 19 => 4 + Take(1), _ => 1 };
            if (i + times > lengths.Length) throw Damaged.Archive();
            if (value == 19) value = Take(codes);
            if (value > 18) throw Damaged.Archive();
            var length = value > 16 ? (byte)0 : (byte)((lengths[i] - value + 17) % 17);
            for (; times > 0; times--) lengths[i++] = length;
        }
    }

    /// <summary>Returns how much was unpacked: what was asked for, or a little more, but never more than <paramref name="most"/>.</summary>
    private int UnpackSome(int count, int most)
    {
        var done = 0;
        while (done < count)
        {
            var value = Take(_main!);
            if (value < 256)
            {
                Write((byte)value);
                done++;
                continue;
            }
            value -= 256;
            int length = value & 7, slot = value >> 3, distance;
            if (length == 7) length += Take(_lengths!);
            length += 2;
            switch (slot)
            {
                case 0: distance = _r0; break;
                case 1: (_r0, _r1) = (_r1, _r0); distance = _r0; break;
                case 2: (_r0, _r2) = (_r2, _r0); distance = _r0; break;
                default:
                    int extra = ExtraBits[slot];
                    distance = Starts[slot] - 2 + (_kind == BlockKind.Aligned && extra >= 3 ? (Take(extra - 3) << 3) + Take(_aligned!) : Take(extra));
                    (_r0, _r1, _r2) = (distance, _r0, _r1);
                    break;
            }
            done += length;
            if (done > most || distance <= 0 || distance > _window.Length) throw Damaged.Archive();
            for (; length > 0; length--) Write(_window[_at - distance & _window.Length - 1]);
        }
        return done;
    }

    /// <summary>In programs, the addresses of calls were changed to make them easier to compress.</summary>
    private void RestorePrograms(Span<byte> data)
    {
        for (var i = 0; i < data.Length - 10; i++)
        {
            if (data[i] != 0xE8) continue;
            var position = (int)_total + i;
            var address = BinaryPrimitives.ReadInt32LittleEndian(data[(i + 1)..]);
            if (address >= -position && address < _programSize)
                BinaryPrimitives.WriteInt32LittleEndian(data[(i + 1)..], address >= 0 ? address - position : address + _programSize);
            i += 4;
        }
    }
}
