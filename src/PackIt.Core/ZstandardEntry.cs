using System.Buffers.Binary;
using System.Text;
using ICSharpCode.SharpZipLib.Zip;
using SharpCompress.Compressors.ZStandard;

namespace PackIt.Core;

/// <summary>Reads zip entries that are compressed with Zstandard. The zip libraries cannot, or not with every encryption.</summary>
internal static class ZstandardEntry
{
    public static bool Is(ZipEntry entry) => (int)entry.CompressionMethod is 93 or 20;

    public static Stream Open(string path, ZipEntry entry, string? password)
    {
        var file = File.OpenRead(path);
        try
        {
            Span<byte> header = stackalloc byte[30];
            file.Position = entry.Offset;
            file.ReadExactly(header);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x04034B50) throw new ArchiveException("The archive is damaged.");
            file.Position += BinaryPrimitives.ReadUInt16LittleEndian(header[26..]) + BinaryPrimitives.ReadUInt16LittleEndian(header[28..]);
            return new DecompressionStream(new Data(file, entry.CompressedSize, Cipher(file, entry, password)), leaveOpen: false);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static EntryCipher? Cipher(FileStream file, ZipEntry entry, string? password)
    {
        if (!entry.IsCrypted) return null;
        if (string.IsNullOrEmpty(password)) throw new ArchivePasswordException("This archive is password protected.");
        if (entry.AESKeySize > 0)
        {
            var salt = new byte[entry.AESKeySize / 16];
            var check = new byte[2];
            file.ReadExactly(salt);
            file.ReadExactly(check);
            var aes = new AesCipher(Encoding.UTF8.GetBytes(password), salt);
            if (aes.Check.SequenceEqual(check)) return aes;
            aes.Dispose();
        }
        else
        {
            var start = new byte[12];
            file.ReadExactly(start);
            // When the checksum follows the data, the time takes its place.
            var check = (byte)((entry.Flags & 8) != 0 ? entry.DosTime >> 8 : entry.Crc >> 24);
            var old = new ZipCryptoCipher(ZipSource.Codec.ZipCryptoEncoding.GetBytes(password), check);
            if (old.Accepts(start)) return old;
        }
        throw Wrong();
    }

    private static ArchivePasswordException Wrong() => new("The password is wrong, or the archive is damaged.");

    /// <summary>The compressed data, without the encryption.</summary>
    private sealed class Data : Stream
    {
        private readonly FileStream _file;
        private readonly EntryCipher? _cipher;
        private readonly int _codeSize;
        private long _left;
        private bool _isChecked;

        public Data(FileStream file, long size, EntryCipher? cipher)
        {
            (_file, _cipher, _codeSize) = (file, cipher, cipher is AesCipher ? 10 : 0);
            var start = cipher switch { null => 0, AesCipher aes => aes.Start().Length, _ => 12 };
            _left = size - start - _codeSize;
            if (_left < 0) throw new ArchiveException("The archive is damaged.");
        }

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0) return 0;
            if (_left == 0)
            {
                CheckCode();
                return 0;
            }
            var read = _file.Read(buffer[..(int)Math.Min(buffer.Length, _left)]);
            if (read == 0) throw new ArchiveException("The archive is damaged: it ends too early.");
            _cipher?.Decrypt(buffer[..read]);
            _left -= read;
            // The reader may stop as soon as it has everything, so do not wait for it to ask for more.
            if (_left == 0) CheckCode();
            return read;
        }

        private void CheckCode()
        {
            if (_isChecked || _codeSize == 0) return;
            _isChecked = true;
            var code = new byte[_codeSize];
            _file.ReadExactly(code);
            if (!_cipher!.End().SequenceEqual(code)) throw Wrong();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _cipher?.Dispose();
                _file.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
