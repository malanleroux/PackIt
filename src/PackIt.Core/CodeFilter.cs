using System.Buffers.Binary;

namespace PackIt.Core;

/// <summary>Undoes what xz does to programs before it compresses them: it turns the distance of each jump into an address, because the
/// same address often comes back.</summary>
internal sealed class CodeFilter : ReadOnlyStream
{
    /// <summary>Changes the start of the data, and says how much of it is finished. The rest waits for more data.</summary>
    private delegate int Undo(Span<byte> data, uint position);

    private readonly Stream _inner;
    private readonly Undo _undo;
    private readonly byte[] _buffer = new byte[64 * 1024];
    private int _next, _ready, _filled;
    private uint _position;
    private bool _isAtEnd;

    private CodeFilter(Stream inner, Undo undo, uint start) => (_inner, _undo, _position) = (inner, undo, start);

    /// <summary>Returns null if the filter is not a known one.</summary>
    public static Stream? Open(Stream inner, long id, byte[] properties)
    {
        if (id == 3) return properties.Length == 1 ? new CodeFilter(inner, new Difference(properties[0] + 1).Undo, 0) : null;
        if (properties.Length is not (0 or 4)) return null;
        var start = properties.Length == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(properties) : 0;
        Undo? undo = id switch { 4 => new X86().Undo, 5 => PowerPc, 7 => Arm, 8 => ArmThumb, 9 => Sparc, 10 => Arm64, _ => null };
        return undo is null ? null : new CodeFilter(inner, undo, start);
    }

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0) return 0;
        while (_next == _ready)
        {
            _buffer.AsSpan(_ready.._filled).CopyTo(_buffer);
            _filled -= _ready;
            (_next, _ready) = (0, 0);
            if (_isAtEnd && _filled == 0) return 0;
            while (!_isAtEnd && _filled < _buffer.Length)
            {
                var read = _inner.Read(_buffer, _filled, _buffer.Length - _filled);
                _filled += read;
                _isAtEnd = read == 0;
            }
            _ready = _undo(_buffer.AsSpan(0, _filled), _position);
            if (_isAtEnd && _ready == 0) _ready = _filled; // too short for another jump
            _position += (uint)_ready;
        }
        var count = Math.Min(buffer.Length, _ready - _next);
        _buffer.AsSpan(_next, count).CopyTo(buffer);
        _next += count;
        return count;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }

    private static int Arm(Span<byte> data, uint position)
    {
        var i = 0;
        for (; i + 4 <= data.Length; i += 4)
        {
            if (data[i + 3] != 0xEB) continue;
            var address = BinaryPrimitives.ReadUInt32LittleEndian(data[i..]) << 2;
            BinaryPrimitives.WriteUInt32LittleEndian(data[i..], (address - (position + (uint)i + 8)) >> 2 & 0xFFFFFF | 0xEB000000);
        }
        return i;
    }

    private static int ArmThumb(Span<byte> data, uint position)
    {
        var i = 0;
        for (; i + 4 <= data.Length; i += 2)
        {
            if ((data[i + 1] & 0xF8) != 0xF0 || (data[i + 3] & 0xF8) != 0xF8) continue;
            var address = (uint)((data[i + 1] & 7) << 19 | data[i] << 11 | (data[i + 3] & 7) << 8 | data[i + 2]) << 1;
            address = (address - (position + (uint)i + 4)) >> 1;
            data[i + 1] = (byte)(0xF0 | address >> 19 & 7);
            data[i] = (byte)(address >> 11);
            data[i + 3] = (byte)(0xF8 | address >> 8 & 7);
            data[i + 2] = (byte)address;
            i += 2;
        }
        return i;
    }

    private static int Arm64(Span<byte> data, uint position)
    {
        var i = 0;
        for (; i + 4 <= data.Length; i += 4)
        {
            var code = BinaryPrimitives.ReadUInt32LittleEndian(data[i..]);
            var at = position + (uint)i;
            if (code >> 26 == 0x25)
            {
                code = 0x94000000 | code - (at >> 2) & 0x03FFFFFF;
            }
            else if ((code & 0x9F000000) == 0x90000000)
            {
                var page = code >> 29 & 3 | code >> 3 & 0x1FFFFC;
                if ((page + 0x020000 & 0x1C0000) != 0) continue; // too far away to have been changed
                page -= at >> 12;
                code = code & 0x9000001F | (page & 3) << 29 | (page & 0x03FFFC) << 3 | 0 - (page & 0x020000) & 0xE00000;
            }
            else continue;
            BinaryPrimitives.WriteUInt32LittleEndian(data[i..], code);
        }
        return i;
    }

    private static int PowerPc(Span<byte> data, uint position)
    {
        var i = 0;
        for (; i + 4 <= data.Length; i += 4)
        {
            var code = BinaryPrimitives.ReadUInt32BigEndian(data[i..]);
            if ((code & 0xFC000003) == 0x48000001)
                BinaryPrimitives.WriteUInt32BigEndian(data[i..], 0x48000001 | (code & 0x03FFFFFC) - (position + (uint)i) & 0x03FFFFFC);
        }
        return i;
    }

    private static int Sparc(Span<byte> data, uint position)
    {
        var i = 0;
        for (; i + 4 <= data.Length; i += 4)
        {
            var code = BinaryPrimitives.ReadUInt32BigEndian(data[i..]);
            if (code >> 22 is not (0x100 or 0x1FF)) continue;
            var address = ((code << 2) - (position + (uint)i)) >> 2;
            BinaryPrimitives.WriteUInt32BigEndian(data[i..], 0 - (address >> 22 & 1) << 22 & 0x3FFFFFFF | 0x40000000 | address & 0x3FFFFF);
        }
        return i;
    }

    /// <summary>Each byte holds only the difference with an earlier one.</summary>
    private sealed class Difference(int distance)
    {
        private readonly byte[] _earlier = new byte[distance];
        private int _at;

        public int Undo(Span<byte> data, uint position)
        {
            foreach (ref var value in data)
            {
                _earlier[_at] = value += _earlier[_at];
                _at = (_at + 1) % distance;
            }
            return data.Length;
        }
    }

    /// <summary>As in the public domain code of xz. It also looks at the bytes before a jump, to guess whether it really is one.</summary>
    private sealed class X86
    {
        private static ReadOnlySpan<byte> BitNumbers => [0, 1, 2, 2, 3];
        private uint _mask, _last = unchecked((uint)-5);

        private static bool IsFar(uint value) => (byte)value is 0 or 0xFF;

        public int Undo(Span<byte> data, uint position)
        {
            if (data.Length < 5) return 0;
            if (position - _last > 5) _last = position - 5;
            var i = 0;
            while (i <= data.Length - 5)
            {
                if ((data[i] & 0xFE) != 0xE8)
                {
                    i++;
                    continue;
                }
                var at = position + (uint)i;
                var distance = at - _last;
                _last = at;
                if (distance > 5) _mask = 0;
                else for (; distance > 0; distance--) _mask = (_mask & 0x77) << 1;
                var high = data[i + 4];
                if (!IsFar(high) || _mask >> 1 is > 4 or 3)
                {
                    i++;
                    _mask |= IsFar(high) ? 0x11u : 1;
                    continue;
                }
                var address = BinaryPrimitives.ReadUInt32LittleEndian(data[(i + 1)..]);
                uint result;
                while (true)
                {
                    result = address - (at + 5);
                    if (_mask == 0) break;
                    var bits = BitNumbers[(int)(_mask >> 1)] * 8;
                    if (!IsFar(result >> (24 - bits))) break;
                    address = result ^ (1u << (32 - bits)) - 1;
                }
                BinaryPrimitives.WriteUInt32LittleEndian(data[(i + 1)..], result & 0xFFFFFF | 0 - (result >> 24 & 1) << 24);
                i += 5;
                _mask = 0;
            }
            return i;
        }
    }
}
