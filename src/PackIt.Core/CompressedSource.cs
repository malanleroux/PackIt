namespace PackIt.Core;

/// <summary>A compressed tar such as .tar.gz or .tar.xz, which shows its files, or one compressed file.</summary>
internal sealed class CompressedSource : ArchiveSource
{
    private readonly ArchiveFile _file;
    private readonly Unpacker _unpacker;
    private readonly CancellationToken _token;
    private readonly TarContents? _tar; // null if it is one file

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
        if (TarHeader.IsHeader(start) || (TarHeader.IsEmpty(start) && IsNamedTar)) _tar = new TarContents(Unpack, unpacker.Name, isPacked: true);
    }

    private bool IsNamedTar => Path.GetFileNameWithoutExtension(_file.Path).EndsWith(".tar", StringComparison.OrdinalIgnoreCase)
        || Path.GetExtension(_file.Path).ToLowerInvariant() is ".tgz" or ".tbz2" or ".txz" or ".tzst" or ".tlz";

    private Stream Unpack()
    {
        var file = _file.Open(_token);
        try { return new Contents(_unpacker.Open(file, () => _file.Open(_token)), file); }
        catch { file.Dispose(); throw; }
    }

    public override string Format => _tar is not null ? "TAR" : _unpacker.Name.ToUpperInvariant();
    public override bool CanModify => _tar is not null && _unpacker.Name == "GZip" && !_file.IsSplit;
    public override bool IsCheckedAtEnd => _tar is not null;

    public override void CheckEnd(bool isWhole) => _tar?.CheckEnd(isWhole);

    public override void VisitList(Func<ArchiveItem, bool> visitor)
    {
        if (_tar is not null) _tar.VisitList(visitor);
        else base.VisitList(visitor);
    }

    public override void Visit(Func<ArchiveItem, Func<Stream>, bool> visitor)
    {
        if (_tar is not null)
        {
            _tar.Visit(visitor);
            return;
        }
        var (stored, modified, size) = _unpacker.Describe(_file);
        var name = SafePath.Normalize(Path.GetFileName(stored ?? ""));
        if (name.Length == 0) name = Path.GetFileNameWithoutExtension(SplitFiles.WithoutNumber(_file.Path));
        visitor(new ArchiveItem(name, false, size, _file.Length, modified ?? File.GetLastWriteTime(_file.Path), false, _unpacker.Name, null), Unpack);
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

    public override void Dispose() => _tar?.Dispose();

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
