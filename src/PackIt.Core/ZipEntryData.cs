using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using ICSharpCode.SharpZipLib.BZip2;
using ICSharpCode.SharpZipLib.Zip;
using SharpCompress.Compressors.ZStandard;

namespace PackIt.Core;

/// <summary>
/// Reads zip entries that the zip libraries cannot: those that are compressed with Zstandard, and those with a password that is more
/// than plain letters, digits and symbols.
/// </summary>
internal static class ZipEntryData
{
    public static bool IsZstandard(ZipEntry entry) => (int)entry.CompressionMethod is 93 or 20;

    public static bool IsNeeded(ZipEntry entry, string? password) => IsZstandard(entry) || (entry.IsCrypted && password is not null && !Ascii.IsValid(password));

    public static Stream Open(ArchiveFile archive, ZipEntry entry, string? password)
    {
        var file = archive.Open();
        try
        {
            Span<byte> header = stackalloc byte[30];
            file.Position = entry.Offset;
            file.ReadExactly(header);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x04034B50) throw new ArchiveException(T("The archive is damaged."));
            file.Position += BinaryPrimitives.ReadUInt16LittleEndian(header[26..]) + BinaryPrimitives.ReadUInt16LittleEndian(header[28..]);
            var start = file.Position;
            if (!entry.IsCrypted) return Unpack(new Data(file, entry.CompressedSize, null), entry);
            if (string.IsNullOrEmpty(password)) throw new ArchivePasswordException(T("This archive is password protected."));

            List<byte[]> possible = [];
            foreach (var key in ZipPassword.ForReading(password))
            {
                file.Position = start;
                if (Cipher(file, entry, key) is not { } cipher) continue;
                cipher.Dispose();
                possible.Add(key);
            }
            // One byte has to tell whether a password in the old encryption is right, so a wrong one can pass. Then the contents decide.
            var right = possible.Count > 1 ? possible.Find(key => IsIntact(archive, entry, start, key)) ?? possible[0] : possible.FirstOrDefault();
            if (right is null) throw Wrong();
            file.Position = start;
            return Unpack(new Data(file, entry.CompressedSize, Cipher(file, entry, right)), entry);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static Stream Unpack(Data data, ZipEntry entry) => Unpack(data, (int)entry.CompressionMethod);

    /// <param name="method">0 (stored), 8 (Deflate), 12 (BZip2), 20 or 93 (Zstandard).</param>
    public static Stream Unpack(Stream data, int method) => method switch
    {
        0 => data,
        8 => new DeflateStream(data, CompressionMode.Decompress),
        12 => new BZip2InputStream(data),
        _ => new DecompressionStream(data, leaveOpen: false),
    };

    private static bool IsIntact(ArchiveFile archive, ZipEntry entry, long start, byte[] key)
    {
        using var file = archive.Open();
        try
        {
            file.Position = start;
            using var contents = Unpack(new Data(file, entry.CompressedSize, Cipher(file, entry, key)), entry);
            var crc = new ICSharpCode.SharpZipLib.Checksum.Crc32();
            var buffer = new byte[64 * 1024];
            for (int read; (read = contents.Read(buffer, 0, buffer.Length)) > 0;) crc.Update(new ArraySegment<byte>(buffer, 0, read));
            return (uint)crc.Value == (uint)entry.Crc || entry.AESKeySize > 0; // newer AES entries have a code of their own instead
        }
        catch (Exception ex) when (ex is not (UnauthorizedAccessException or OperationCanceledException)) { return false; } // whatever nonsense decompresses to
    }

    /// <summary>Reads what comes before the data. Returns null if this is certainly not the password.</summary>
    private static EntryCipher? Cipher(Stream file, ZipEntry entry, byte[] password)
    {
        if (entry.AESKeySize > 0)
        {
            var salt = new byte[entry.AESKeySize / 16];
            var check = new byte[2];
            file.ReadExactly(salt);
            file.ReadExactly(check);
            var aes = new AesCipher(password, salt);
            if (aes.Check.SequenceEqual(check)) return aes;
            aes.Dispose();
        }
        else
        {
            var start = new byte[12];
            file.ReadExactly(start);
            // When the checksum follows the data, the time takes its place.
            var check = (byte)((entry.Flags & 8) != 0 ? entry.DosTime >> 8 : entry.Crc >> 24);
            var old = new ZipCryptoCipher(password, check);
            if (old.Accepts(start)) return old;
        }
        return null;
    }

    private static ArchivePasswordException Wrong() => new(T("The password is wrong, or the archive is damaged."));

    /// <summary>The compressed data, without the encryption.</summary>
    private sealed class Data : Stream
    {
        private readonly Stream _file;
        private readonly EntryCipher? _cipher;
        private readonly int _codeSize;
        private long _left;
        private bool _isChecked;

        public Data(Stream file, long size, EntryCipher? cipher)
        {
            (_file, _cipher, _codeSize) = (file, cipher, cipher is AesCipher ? 10 : 0);
            var start = cipher switch { null => 0, AesCipher aes => aes.Start().Length, _ => 12 };
            _left = size - start - _codeSize;
            if (_left < 0) throw new ArchiveException(T("The archive is damaged."));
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
            if (read == 0) throw new ArchiveException(T("The archive is damaged: it ends too early."));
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
