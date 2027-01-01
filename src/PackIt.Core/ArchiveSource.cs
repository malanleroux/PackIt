using System.Globalization;
using System.Text;
using ICSharpCode.SharpZipLib.Zip;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;
using GZipStream = System.IO.Compression.GZipStream;
using ZipMethod = ICSharpCode.SharpZipLib.Zip.CompressionMethod;

namespace PackIt.Core;

/// <summary>A format-independent, forward-only view of an archive's entries.</summary>
internal abstract class ArchiveSource : IDisposable
{
    public abstract string Format { get; }
    public virtual bool CanModify => false;

    /// <summary>True if failures while moving between entries may be caused by a wrong password.</summary>
    public virtual bool IsEncrypted => false;

    /// <summary>Visits each entry in order. The function opens its data and is only valid during the visit.</summary>
    public abstract void Visit(Action<ArchiveItem, Func<Stream>> visitor);

    /// <summary>After a visit, reads what comes after the last entry. Throws if a checksum there shows damage.</summary>
    public virtual void CheckEnd() { }

    public abstract void Dispose();

    static ArchiveSource() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static ArchiveSource Open(string path, string? password, CancellationToken token)
    {
        if (string.IsNullOrEmpty(password)) password = null;
        try
        {
            if (LooksLikeZip(path))
            {
                var zip = new ZipSource(path, password);
                if (zip.CanReadAll) return zip;
                zip.Dispose();
            }
            return new GenericSource(path, password, token);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token); // the library may report a cancel as damaged data
        }
        catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException or OperationCanceledException))
        {
            throw Translate(ex, encrypted: false, password);
        }
    }

    private static bool LooksLikeZip(string path)
    {
        Span<byte> head = stackalloc byte[4];
        using var file = File.OpenRead(path);
        if (file.ReadAtLeast(head, 4, throwOnEndOfStream: false) < 4)
            throw new ArchiveException("This file is empty or too small to be an archive.");
        // "PK" for ordinary zips, "MZ" for self-extracting ones.
        if (head[0] == 'P' && head[1] == 'K') return true;
        if (head[0] != 'M' || head[1] != 'Z') return false;
        try
        {
            using var zip = new ZipFile(path);
            return true;
        }
        catch (ZipException) { return false; }
    }

    // Archives store either local time or UTC, depending on the program that made them.
    protected static DateTime? ToLocal(DateTime? time) => time?.Kind == DateTimeKind.Utc ? time.Value.ToLocalTime() : time;

    /// <summary>Maps library-specific failures onto messages a user can act on.</summary>
    public static Exception Translate(Exception ex, bool encrypted, string? password)
    {
        if (ex is ArchiveException or OperationCanceledException or UnauthorizedAccessException) return ex;
        if (ex is NotSupportedException or NotImplementedException)
            return new ArchiveException($"This compression or encryption method is not supported. ({ex.Message})", ex);
        var crypto = ex is SharpCompress.Common.CryptographicException
            || ex is System.Security.Cryptography.CryptographicException
            || ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase);
        if (crypto || (encrypted && ex is not IOException))
        {
            return new ArchivePasswordException(
                string.IsNullOrEmpty(password) ? "This archive is password protected." : "The password is wrong, or the archive is damaged.", ex);
        }
        if (ex is IOException) return ex;
        return new ArchiveException($"The archive is damaged or its format is not supported. ({ex.Message})", ex);
    }
}

internal sealed class ZipSource(string path, string? password) : ArchiveSource
{
    private readonly ZipFile _zip = OpenZip(path, password);
    private IArchive? _other;
    private List<IArchiveEntry>? _otherEntries;

    // Other Windows programs encode accented ZipCrypto passwords in the system's ANSI code page.
    internal static readonly StringCodec Codec = StringCodec.Default.WithZipCryptoEncoding(
        Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage));

    private static ZipFile OpenZip(string path, string? password) => new(path, Codec) { Password = password };

    public override string Format => "ZIP";
    public override bool CanModify { get; } = !IsSelfExtracting(path);

    private static bool IsSelfExtracting(string path)
    {
        using var file = File.OpenRead(path);
        return file.ReadByte() == 'M';
    }

    // SharpZipLib verifies AES authentication codes, so it is preferred. SharpCompress covers the rarer methods (Deflate64, LZMA,
    // PPMd...).
    private static bool IsUsual(ZipEntry e) => e.CompressionMethod is ZipMethod.Stored or ZipMethod.Deflated or ZipMethod.BZip2 || ZstandardEntry.Is(e);

    /// <summary>Whether both libraries see the same files, in case both are needed.</summary>
    public bool CanReadAll
    {
        get
        {
            if (_zip.Cast<ZipEntry>().All(IsUsual)) return true;
            _other = ArchiveFactory.OpenArchive(path, ReaderOptions.ForFilePath with { Password = password });
            _otherEntries = [.. _other.Entries];
            return _otherEntries.Count == _zip.Count && !_otherEntries.Where((e, i) => e.Size != _zip[i].Size).Any();
        }
    }

    private static string MethodName(ZipEntry e) => (int)e.CompressionMethod switch
    {
        9 => "Deflate64", 14 => "LZMA", 93 or 20 => "Zstandard", 95 => "XZ", 98 => "PPMd", _ => e.CompressionMethod.ToString(),
    };

    public override void Visit(Action<ArchiveItem, Func<Stream>> visitor)
    {
        foreach (ZipEntry entry in _zip)
        {
            var name = SafePath.Normalize(entry.Name);
            if (name.Length == 0) continue;
            // AES entries (AE-2) store no CRC; the library checks their authentication code instead.
            uint? crc = entry.HasCrc && !(entry.AESKeySize > 0 && entry.Crc == 0) ? (uint)entry.Crc : null;
            var isDirectory = entry.IsDirectory || entry.Name.EndsWith('\\');
            var item = new ArchiveItem(name, isDirectory, Math.Max(0, entry.Size), Math.Max(0, entry.CompressedSize),
                ToLocal(entry.DateTime), entry.IsCrypted,
                entry.AESKeySize > 0 ? $"{MethodName(entry)}, AES-{entry.AESKeySize}"
                    : entry.IsCrypted ? $"{MethodName(entry)}, ZipCrypto" : MethodName(entry),
                crc);
            visitor(item, () => ZstandardEntry.Is(entry) ? ZstandardEntry.Open(path, entry, password) : IsUsual(entry) ? _zip.GetInputStream(entry) : _otherEntries![(int)entry.ZipFileIndex].OpenEntryStream());
        }
    }

    public override void Dispose()
    {
        _zip.Close();
        _other?.Dispose();
    }
}

/// <summary>7z, RAR, TAR, compressed TAR, GZip and zips using uncommon compression methods.</summary>
internal sealed class GenericSource : ArchiveSource
{
    private readonly string _path;
    private readonly IArchive? _archive;
    private IReader? _reader;
    private GZipStream? _gzip;

    public GenericSource(string path, string? password, CancellationToken token)
    {
        _path = path;
        var options = ReaderOptions.ForFilePath with { Password = password };
        if (IsCompressedStream(path))
        {
            // The streaming reader looks through the compression, so a .tar.gz lists its actual files.
            // Finding the next file means decompressing everything before it, so stopping has to be possible in between.
            var file = new CancellableFile(path, token);
            try { _reader = ReaderFactory.OpenReader(file, options); }
            catch { file.Dispose(); throw; }
            if (_reader.Type == ArchiveType.Tar && IsGzip(path))
            {
                // The library stops at the end of the tar, and so never gets to the checksum. The one in .NET lets us read on.
                _reader.Dispose();
                _gzip = new GZipStream(new CancellableFile(path, token), System.IO.Compression.CompressionMode.Decompress);
                try { _reader = ReaderFactory.OpenReader(_gzip, options with { LeaveStreamOpen = true }); }
                catch { _gzip.Dispose(); throw; }
            }
            Format = _reader.Type.ToString().ToUpperInvariant();
        }
        else
        {
            _archive = ArchiveFactory.OpenArchive(path, options);
            Format = _archive.Type == ArchiveType.SevenZip ? "7z" : _archive.Type.ToString().ToUpperInvariant();
        }
    }

    public override string Format { get; }
    public override bool IsEncrypted => _archive is { Type: ArchiveType.SevenZip, IsEncrypted: true };

    public override void CheckEnd() => _gzip?.CopyTo(Stream.Null);

    private static bool IsGzip(string path)
    {
        using var file = File.OpenRead(path);
        return file.ReadByte() == 0x1F && file.ReadByte() == 0x8B;
    }

    private static bool IsCompressedStream(string path)
    {
        Span<byte> h = stackalloc byte[6];
        using var file = File.OpenRead(path);
        file.ReadAtLeast(h, 6, throwOnEndOfStream: false);
        return h.StartsWith((ReadOnlySpan<byte>)[0x1F, 0x8B])                          // gzip
            || h.StartsWith("BZh"u8)                                                   // bzip2
            || h.StartsWith((ReadOnlySpan<byte>)[0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00])  // xz
            || h.StartsWith((ReadOnlySpan<byte>)[0x28, 0xB5, 0x2F, 0xFD]);             // zstd
    }

    public override void Visit(Action<ArchiveItem, Func<Stream>> visitor)
    {
        // Solid archives must be decoded front to back; opening entries one by one would re-decode everything.
        if (_archive is not null && (_archive.IsSolid || _archive.Type == ArchiveType.SevenZip))
            _reader = _archive.ExtractAllEntries();

        if (_reader is not null)
        {
            while (_reader.MoveToNextEntry())
                if (ToItem(_reader.Entry) is { } item) visitor(item, IsEmpty7z(item) ? () => Stream.Null : _reader.OpenEntryStream);
            return;
        }
        foreach (var entry in _archive!.Entries)
            if (ToItem(entry) is { } item) visitor(item, entry.OpenEntryStream);
    }

    private bool IsEmpty7z(ArchiveItem item) => item.Size == 0 && _archive?.Type == ArchiveType.SevenZip;

    private ArchiveItem? ToItem(IEntry e)
    {
        var name = SafePath.Normalize(string.IsNullOrEmpty(e.Key) ? Path.GetFileNameWithoutExtension(_path) : e.Key);
        if (name.Length == 0) return null;
        // Empty 7z entries have no compressed data, and asking for their method throws.
        var isEmpty = e.IsDirectory || (e.Size == 0 && _archive?.Type == ArchiveType.SevenZip);
        // RAR and GZip are checked by the library; TAR has no checksum.
        var hasCrc = !e.IsDirectory && e.Crc != 0 && _archive?.Type is ArchiveType.Zip or ArchiveType.SevenZip;
        return new ArchiveItem(name, e.IsDirectory, Math.Max(0, e.Size), Math.Max(0, e.CompressedSize),
            ToLocal(e.LastModifiedTime), e.IsEncrypted, isEmpty ? "" : MethodName(e), hasCrc ? (uint)e.Crc : null);
    }

    private static string MethodName(IEntry e)
    {
        try { return e.CompressionType.ToString(); }
        catch (InvalidFormatException) { return ""; } // encrypted 7z entries do not reveal their method
    }

    public override void Dispose()
    {
        _reader?.Dispose();
        _gzip?.Dispose();
        _archive?.Dispose();
    }

    private sealed class CancellableFile(string path, CancellationToken token) : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            token.ThrowIfCancellationRequested();
            return base.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            return base.Read(buffer);
        }
    }
}
