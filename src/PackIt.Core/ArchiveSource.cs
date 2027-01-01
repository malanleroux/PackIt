using System.Text;
using ICSharpCode.SharpZipLib.Zip;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;
using ZipMethod = ICSharpCode.SharpZipLib.Zip.CompressionMethod;

namespace PackIt.Core;

/// <summary>A format-independent, forward-only view of an archive's entries.</summary>
internal abstract class ArchiveSource : IDisposable
{
    public abstract string Format { get; }
    public virtual bool CanModify => false;

    /// <summary>True if failures while moving between entries may be caused by a wrong password.</summary>
    public virtual bool IsEncrypted => false;

    /// <summary>
    /// Visits the entries in order, until the visitor returns false. The function that it gets opens the data of the entry, and is only
    /// valid during the visit.
    /// </summary>
    public abstract void Visit(Func<ArchiveItem, Func<Stream>, bool> visitor);

    /// <summary>Visits the entries only to see what there is. Nothing may be opened, which can make this much faster.</summary>
    public virtual void VisitList(Func<ArchiveItem, bool> visitor) => Visit((item, _) => visitor(item));

    /// <summary>Whether damage to a file may show up only after it. Then everything has to be read, up to the end.</summary>
    public virtual bool IsCheckedAtEnd => false;

    /// <summary>After a visit, reads what comes after the last entry. Throws if a checksum there shows damage.</summary>
    /// <param name="isWhole">Whether everything was wanted, or all of a folder, and not only some files that were all there.</param>
    public virtual void CheckEnd(bool isWhole) { }

    /// <summary>Writes a copy of the archive with the changes to <paramref name="target"/>, a new file. Only if <see cref="CanModify"/>.</summary>
    /// <param name="options">For the files that are added.</param>
    public virtual void Edit(Changes changes, ZipOptions options, string target, ProgressTracker tracker) =>
        throw new NotSupportedException();

    protected static void ThrowIfPassword(ZipOptions options)
    {
        if (!string.IsNullOrEmpty(options.Password)) throw new ArgumentException(T("This type of archive cannot have a password."));
    }

    public abstract void Dispose();

    static ArchiveSource()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        // The library stops at 64 MB, but 7-Zip uses more with its stronger settings. Only as much is taken as the file fills.
        DictionarySizeLimits.Lzma = DictionarySizeLimits.Lzma2 = DictionarySizeLimits.Rar5 = 1L << 30;
    }

    // Each returns null if the file is of another kind. The last one takes whatever is left.
    private static readonly Func<ArchiveFile, string?, CancellationToken, ArchiveSource?>[] Kinds =
        [ZipSource.TryOpen, CabSource.TryOpen, IsoSource.TryOpen, TarSource.TryOpen, CompressedSource.TryOpen, GenericSource.TryOpen];

    public static ArchiveSource Open(string path, string? password, CancellationToken token)
    {
        if (string.IsNullOrEmpty(password)) password = null;
        try
        {
            var file = new ArchiveFile(path);
            if (file.Start(4).Length < 4) throw new ArchiveException(T("This file is empty or too small to be an archive."));
            foreach (var open in Kinds)
                if (open(file, password, token) is { } source) return source;
            throw new ArchiveException(T("This is not an archive, or PackIt does not know its type."));
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token); // the library may report a cancel as damaged data
        }
        catch (Exception ex) when (ex is EndOfStreamException or not (IOException or UnauthorizedAccessException or OperationCanceledException))
        {
            throw Translate(ex, encrypted: false, password);
        }
    }

    /// <summary>The library needs the path to find the other parts of a RAR archive, which can also be a program. Others are opened here, so that they can be cancelled.</summary>
    protected static IArchive OpenWithLibrary(ArchiveFile file, string? password, CancellationToken token)
    {
        if (!file.IsSplit && file.Start(4) is [(byte)'R', (byte)'a', (byte)'r', (byte)'!'] or [(byte)'M', (byte)'Z', ..])
            return ArchiveFactory.OpenArchive(file.Path, ReaderOptions.ForFilePath with { Password = password });
        var stream = file.Open(token);
        try { return ArchiveFactory.OpenArchive(stream, new ReaderOptions { Password = password, LeaveStreamOpen = false }); }
        catch { stream.Dispose(); throw; }
    }

    // Archives store either local time or UTC, depending on the program that made them.
    protected static DateTime? ToLocal(DateTime? time) => time?.Kind == DateTimeKind.Utc ? time.Value.ToLocalTime() : time;

    /// <summary>Maps library-specific failures onto messages a user can act on.</summary>
    public static Exception Translate(Exception ex, bool encrypted, string? password)
    {
        if (ex is ArchiveException or OperationCanceledException or UnauthorizedAccessException) return ex;
        if (ex is EndOfStreamException) return Damaged.EndsTooEarly();
        if (ex is NotSupportedException or NotImplementedException)
            return new ArchiveException(T($"This compression or encryption method is not supported. ({ex.Message})"), ex);
        if (ex.Message.Contains("incomplete", StringComparison.OrdinalIgnoreCase))
            return new ArchiveException(T("The archive is not complete. If it consists of several files, all of them have to be in the same folder."), ex);
        var crypto = ex is SharpCompress.Common.CryptographicException
            || ex is System.Security.Cryptography.CryptographicException
            || ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase);
        if (crypto || (encrypted && ex is not IOException))
        {
            return new ArchivePasswordException(
                string.IsNullOrEmpty(password) ? T("This archive is password protected.") : T("The password is wrong, or the archive is damaged."), ex);
        }
        if (ex is IOException) return ex;
        return new ArchiveException(T("The archive is damaged or its format is not supported."), ex);
    }
}

internal sealed class ZipSource(ArchiveFile file, string? password, CancellationToken token) : ArchiveSource
{
    private readonly ZipFile _zip = OpenZip(file, password, token);
    private IArchive? _other;
    private List<IArchiveEntry>? _otherEntries;

    private static readonly StringCodec Codec = StringCodec.FromEncoding(ZipNames.AsBytes);

    public static ArchiveSource? TryOpen(ArchiveFile file, string? password, CancellationToken token)
    {
        if (!LooksLikeZip(file)) return null;
        var zip = new ZipSource(file, password, token);
        if (zip.CanReadAll) return zip;
        zip.Dispose();
        return null;
    }

    private static bool LooksLikeZip(ArchiveFile file)
    {
        // "PK" for ordinary zips, "MZ" for self-extracting ones.
        var start = file.Start(2);
        if (start.AsSpan().SequenceEqual("PK"u8)) return file.Start(TarHeader.BlockSize) is not { Length: TarHeader.BlockSize } block || !TarHeader.IsHeader(block); // a tar starts with a name
        if (!start.AsSpan().SequenceEqual("MZ"u8)) return false;
        try
        {
            OpenZip(file, null, default).Close();
            return true;
        }
        catch (ZipException) { return false; }
    }

    /// <summary>Opens a zip with the library that lists it, so that everything sees the same names.</summary>
    internal static ZipFile OpenZip(ArchiveFile file, string? password, CancellationToken token)
    {
        var stream = file.Open(token);
        try { return new ZipFile(stream, leaveOpen: false, Codec) { Password = password }; }
        catch { stream.Dispose(); throw; }
    }

    public override string Format => "ZIP";
    public override bool CanModify { get; } = !file.IsSplit && file.Start(1) is not [(byte)'M'];

    // SharpZipLib verifies AES authentication codes, so it is preferred. SharpCompress covers the rarer methods (Deflate64, LZMA,
    // PPMd...).
    private static bool IsUsual(ZipEntry e) => e.CompressionMethod is ZipMethod.Stored or ZipMethod.Deflated or ZipMethod.BZip2 || ZipEntryData.IsZstandard(e);

    /// <summary>Whether both libraries see the same files, in case both are needed.</summary>
    public bool CanReadAll
    {
        get
        {
            if (_zip.Cast<ZipEntry>().All(IsUsual)) return true;
            _other = OpenWithLibrary(file, password, token);
            _otherEntries = [.. _other.Entries];
            return _otherEntries.Count == _zip.Count && !_otherEntries.Where((e, i) => e.Size != _zip[i].Size).Any();
        }
    }

    private static string MethodName(ZipEntry e) => (int)e.CompressionMethod switch
    {
        9 => "Deflate64", 14 => "LZMA", 93 or 20 => "Zstandard", 95 => "XZ", 98 => "PPMd", _ => e.CompressionMethod.ToString(),
    };

    public override void Visit(Func<ArchiveItem, Func<Stream>, bool> visitor)
    {
        foreach (ZipEntry entry in _zip)
        {
            var original = ZipNames.NameOf(entry);
            var name = SafePath.Normalize(original);
            if (name.Length == 0) continue;
            // AES entries (AE-2) store no CRC; the library checks their authentication code instead.
            uint? crc = entry.HasCrc && !(entry.AESKeySize > 0 && entry.Crc == 0) ? (uint)entry.Crc : null;
            var isDirectory = entry.IsDirectory || original.EndsWith('\\');
            var item = new ArchiveItem(name, isDirectory, Math.Max(0, entry.Size), Math.Max(0, entry.CompressedSize),
                ToLocal(entry.DateTime), entry.IsCrypted,
                entry.AESKeySize > 0 ? $"{MethodName(entry)}, AES-{entry.AESKeySize}"
                    : entry.IsCrypted ? $"{MethodName(entry)}, ZipCrypto" : MethodName(entry),
                crc);
            if (!visitor(item, () => Open(entry))) return;
        }
    }

    private Stream Open(ZipEntry entry)
    {
        if (!IsUsual(entry)) return _otherEntries![(int)entry.ZipFileIndex].OpenEntryStream();
        return ZipEntryData.IsNeeded(entry, password) ? ZipEntryData.Open(file, entry, password) : _zip.GetInputStream(entry);
    }

    public override void Edit(Changes changes, ZipOptions options, string target, ProgressTracker tracker)
    {
        tracker.Expect(file.Length);
        if (changes.Added.Count == 0)
        {
            ZipMerger.Merge(file, null, changes.NewPath, target, tracker);
            return;
        }
        // The new files are compressed first and then copied. Nobody knows how large they will be, so the copying is not counted.
        tracker.Expect(changes.Added.Sum(i => i.Size));
        var added = target + "2";
        try
        {
            using (var output = new FileStream(added, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 128 * 1024)) ZipWriter.Write(output, changes.Added, options, tracker);
            ZipMerger.Merge(file, new ArchiveFile(added), changes.NewPath, target, tracker);
        }
        finally
        {
            BusyFile.DeleteTemporary(added);
        }
    }

    public override void Dispose()
    {
        _zip.Close();
        _other?.Dispose();
    }
}

/// <summary>7z, RAR and zips using uncommon compression methods.</summary>
internal sealed class GenericSource : ArchiveSource
{
    private readonly ArchiveFile _file;
    private readonly string? _password;
    private readonly IArchive _archive;
    private IReader? _reader;

    public static ArchiveSource TryOpen(ArchiveFile file, string? password, CancellationToken token) => new GenericSource(file, password, token);

    private GenericSource(ArchiveFile file, string? password, CancellationToken token)
    {
        (_file, _password) = (file, password);
        _archive = OpenWithLibrary(file, password, token);
    }

    private bool Is7z => _archive.Type == ArchiveType.SevenZip;

    public override string Format => Is7z ? "7z" : _archive.Type.ToString().ToUpperInvariant();
    // The list of files may be protected too, which only shows when reading it. A wrong password turns it into nonsense.
    public override bool IsEncrypted => Is7z && (_password is not null || _archive.IsEncrypted);
    public override bool CanModify => !_file.IsSplit && Is7z;

    public override void VisitList(Func<ArchiveItem, bool> visitor)
    {
        foreach (var entry in _archive.Entries)
            if (ToItem(entry) is { } item && !visitor(item)) return;
    }

    public override void Visit(Func<ArchiveItem, Func<Stream>, bool> visitor)
    {
        // Solid archives must be decoded front to back; opening entries one by one would re-decode everything.
        if (_archive.IsSolid || Is7z)
        {
            _reader?.Dispose();
            _reader = _archive.ExtractAllEntries();
            while (_reader.MoveToNextEntry())
                if (ToItem(_reader.Entry) is { } item && !visitor(item, item.Size == 0 && Is7z ? () => Stream.Null : _reader.OpenEntryStream)) return;
            return;
        }
        foreach (var entry in _archive.Entries)
            if (ToItem(entry) is { } item && !visitor(item, entry.OpenEntryStream)) return;
    }

    public override void Edit(Changes changes, ZipOptions options, string target, ProgressTracker tracker)
    {
        using var file = _file.Open();
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 128 * 1024);
        SevenZipEditor.Edit(file, this, changes, options, _password, output, tracker);
    }

    private ArchiveItem? ToItem(IEntry e)
    {
        var name = SafePath.Normalize(e.Key);
        if (name.Length == 0) return null;
        // Empty 7z entries have no compressed data, and asking for their method throws.
        var isEmpty = e.IsDirectory || (e.Size == 0 && Is7z);
        // RAR is checked by the library.
        var hasCrc = !e.IsDirectory && e.Crc != 0 && _archive.Type is ArchiveType.Zip or ArchiveType.SevenZip;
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
        _archive.Dispose();
    }
}
