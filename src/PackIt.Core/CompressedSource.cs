using SharpCompress.Readers;

namespace PackIt.Core;

/// <summary>A compressed tar such as .tar.gz or .tar.xz, which shows its files, or one compressed file.</summary>
internal sealed class CompressedSource : ArchiveSource
{
    private readonly ArchiveFile _file;
    private readonly Unpacker _unpacker;
    private readonly CancellationToken _token;
    private readonly Stream? _contents;
    private readonly IReader? _tar; // null if there are no files in it
    private readonly bool _isTar;

    public static ArchiveSource? TryOpen(ArchiveFile file, string? password, CancellationToken token) =>
        Unpacker.For(file) is { } unpacker ? new CompressedSource(file, unpacker, token) : null;

    private CompressedSource(ArchiveFile file, Unpacker unpacker, CancellationToken token)
    {
        (_file, _unpacker, _token) = (file, unpacker, token);
        var start = new byte[TarHeader.BlockSize];
        using (var contents = Unpack())
        {
            try { contents.ReadAtLeast(start, start.Length, throwOnEndOfStream: false); }
            catch (Exception ex) when (ex is not (OperationCanceledException or UnauthorizedAccessException)) { start = []; } // extracting tells what is wrong
        }
        if (start.Length == 0) return;
        // A tar without files has nothing but zeros.
        _isTar = TarHeader.IsHeader(start) || (!start.AsSpan().ContainsAnyExcept((byte)0) && IsNamedTar);
        if (!TarHeader.IsHeader(start)) return;
        _contents = Unpack();
        try { _tar = ReaderFactory.OpenReader(_contents, new ReaderOptions { LeaveStreamOpen = true }); }
        catch { _contents.Dispose(); throw; }
    }

    private bool IsNamedTar => Path.GetFileNameWithoutExtension(_file.Path).EndsWith(".tar", StringComparison.OrdinalIgnoreCase)
        || Path.GetExtension(_file.Path).ToLowerInvariant() is ".tgz" or ".tbz2" or ".txz" or ".tzst" or ".tlz";

    private Stream Unpack()
    {
        var file = _file.Open(_token);
        try { return new Contents(_unpacker.Open(file, () => _file.Open(_token)), file); }
        catch { file.Dispose(); throw; }
    }

    public override string Format => _isTar ? "TAR" : _unpacker.Name.ToUpperInvariant();
    public override bool CanModify => _isTar && _unpacker.Name == "GZip" && !_file.IsSplit;
    public override bool IsCheckedAtEnd => _isTar;

    /// <summary>The library stops at the end of the tar, and so never gets to the checksum.</summary>
    public override void CheckEnd()
    {
        try { _contents?.CopyTo(Stream.Null); }
        catch (Exception ex) when (ex is not (OperationCanceledException or UnauthorizedAccessException or InvalidDataException)) { throw new InvalidDataException(ex.Message, ex); }
    }

    public override void Visit(Func<ArchiveItem, Func<Stream>, bool> visitor)
    {
        if (!_isTar)
        {
            var (stored, modified, size) = _unpacker.Describe(_file);
            var name = SafePath.Normalize(Path.GetFileName(stored ?? ""));
            if (name.Length == 0) name = Path.GetFileNameWithoutExtension(SplitFiles.WithoutNumber(_file.Path));
            visitor(new ArchiveItem(name, false, size, _file.Length, modified ?? File.GetLastWriteTime(_file.Path), false, _unpacker.Name, null), Unpack);
            return;
        }
        while (_tar?.MoveToNextEntry() == true)
        {
            var entry = _tar.Entry;
            var name = SafePath.Normalize(entry.Key);
            if (name.Length == 0) continue;
            var item = new ArchiveItem(name, entry.IsDirectory, Math.Max(0, entry.Size), 0, ToLocal(entry.LastModifiedTime), false, entry.IsDirectory ? "" : _unpacker.Name, null);
            if (!visitor(item, _tar.OpenEntryStream)) return;
        }
    }

    public override void Edit(Changes changes, ZipOptions options, string target, ProgressTracker tracker)
    {
        ThrowIfPassword(options);
        tracker.Expect(_file.Length + changes.Added.Sum(a => a.Size));
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024);
        using var tar = new GzipReader(new TrackedReadStream(_file.Open(), tracker), () => _file.Open());
        using var gzip = new ParallelGzipStream(output, options.Level, tracker);
        TarEditor.Edit(tar, changes, gzip, tracker);
        gzip.Complete();
    }

    public override void Dispose()
    {
        _tar?.Dispose();
        _contents?.Dispose();
    }

    /// <summary>Always closes the file, because some of the streams that unpack do not.</summary>
    private sealed class Contents(Stream unpacked, Stream file) : ReadOnlyStream
    {
        public override int Read(Span<byte> buffer) => unpacked.Read(buffer);
        public override int Read(byte[] buffer, int offset, int count) => unpacked.Read(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { unpacked.Dispose(); }
                finally { file.Dispose(); }
            }
            base.Dispose(disposing);
        }
    }
}
