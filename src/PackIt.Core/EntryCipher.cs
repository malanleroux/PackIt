using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PackIt.Core;

/// <summary>Encrypts or decrypts the data of one zip entry.</summary>
internal abstract class EntryCipher : IDisposable
{
    /// <summary>What comes before the data.</summary>
    public abstract byte[] Start();
    public abstract void Encrypt(Span<byte> data);
    public abstract void Decrypt(Span<byte> data);
    /// <summary>What comes after the data.</summary>
    public virtual byte[] End() => [];
    public virtual void Dispose() { }
}

/// <summary>AES as in WinZip: counter mode, with an authentication code that shows damage.</summary>
internal sealed class AesCipher : EntryCipher
{
    private const int BlockSize = 16, Batch = 4096 * BlockSize;

    private readonly byte[] _salt, _check;
    private readonly byte[] _counters = new byte[Batch], _stream = new byte[Batch];
    private readonly Aes _aes = Aes.Create();
    private readonly IncrementalHash _code;
    private ulong _counter = 1;
    private int _used = Batch;

    /// <summary>Encrypts with a key of 256 bits.</summary>
    public AesCipher(string password) : this(Encoding.ASCII.GetBytes(password), RandomNumberGenerator.GetBytes(16)) { }

    /// <param name="salt">Half as long as the key.</param>
    public AesCipher(byte[] password, byte[] salt)
    {
        _salt = salt;
        var keySize = 2 * salt.Length;
        var keys = Rfc2898DeriveBytes.Pbkdf2(password, salt, 1000, HashAlgorithmName.SHA1, 2 * keySize + 2);
        _aes.Key = keys[..keySize];
        _code = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA1, keys.AsSpan(keySize, keySize));
        _check = keys[(2 * keySize)..];
    }

    /// <summary>Lets a reader notice a wrong password.</summary>
    public ReadOnlySpan<byte> Check => _check;

    public override byte[] Start() => [.. _salt, .. _check];

    public override void Encrypt(Span<byte> data)
    {
        Convert(data);
        _code.AppendData(data);
    }

    public override void Decrypt(Span<byte> data)
    {
        _code.AppendData(data);
        Convert(data);
    }

    private void Convert(Span<byte> data)
    {
        for (var rest = data; rest.Length > 0;)
        {
            if (_used == Batch) MakeStream();
            var n = Math.Min(rest.Length, Batch - _used);
            Mix(rest[..n], _stream.AsSpan(_used, n));
            _used += n;
            rest = rest[n..];
        }
    }

    private void MakeStream()
    {
        for (var i = 0; i < Batch; i += BlockSize) BinaryPrimitives.WriteUInt64LittleEndian(_counters.AsSpan(i), _counter++);
        _aes.EncryptEcb(_counters, _stream, PaddingMode.None);
        _used = 0;
    }

    private static void Mix(Span<byte> data, ReadOnlySpan<byte> stream)
    {
        var words = MemoryMarshal.Cast<byte, ulong>(data);
        var more = MemoryMarshal.Cast<byte, ulong>(stream);
        for (var i = 0; i < words.Length; i++) words[i] ^= more[i];
        for (var i = words.Length * sizeof(ulong); i < data.Length; i++) data[i] ^= stream[i];
    }

    public override byte[] End() => _code.GetHashAndReset()[..10];

    public override void Dispose()
    {
        _aes.Dispose();
        _code.Dispose();
    }
}

/// <summary>The old and weak encryption that every zip program knows.</summary>
/// <param name="check">Lets a reader notice a wrong password.</param>
internal sealed class ZipCryptoCipher(byte[] password, byte check) : EntryCipher
{
    private static readonly uint[] Table = SevenZip.CRC.Table;
    private uint _key0 = 0x12345678, _key1 = 0x23456789, _key2 = 0x34567890;

    public override byte[] Start()
    {
        foreach (var b in password) Update(b);
        byte[] start = [.. RandomNumberGenerator.GetBytes(11), check];
        Encrypt(start);
        return start;
    }

    /// <summary>Takes in what comes before the data, and tells whether the password can be right.</summary>
    public bool Accepts(byte[] start)
    {
        foreach (var b in password) Update(b);
        Decrypt(start);
        return start[^1] == check;
    }

    public override void Decrypt(Span<byte> data)
    {
        foreach (ref var b in data)
        {
            var mix = (_key2 | 2) & 0xFFFF;
            b ^= (byte)(mix * (mix ^ 1) >> 8);
            Update(b);
        }
    }

    public override void Encrypt(Span<byte> data)
    {
        foreach (ref var b in data)
        {
            var mix = (_key2 | 2) & 0xFFFF;
            var plain = b;
            b ^= (byte)(mix * (mix ^ 1) >> 8);
            Update(plain);
        }
    }

    private void Update(byte b)
    {
        _key0 = Table[(byte)(_key0 ^ b)] ^ _key0 >> 8;
        _key1 = (_key1 + (byte)_key0) * 134775813 + 1;
        _key2 = Table[(byte)(_key2 ^ _key1 >> 24)] ^ _key2 >> 8;
    }
}
