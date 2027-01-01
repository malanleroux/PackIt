namespace PackIt.Core;

/// <summary>An archive on disk, in one file or in several. Everything that reads one opens it through here.</summary>
internal sealed class ArchiveFile
{
    private readonly List<string>? _parts;
    private readonly byte[] _more = [];

    public ArchiveFile(string path)
    {
        Path = SplitFiles.FirstOfRar(path);
        _parts = SplitFiles.Find(path);
        // With a new list, it is read like one in several files. That also keeps it from being changed.
        if (_parts is null && SplitZip.HasMoreThanItSays(path)) _parts = [path];
        if (_parts is not null && !SplitFiles.IsPart(path)) _more = SplitZip.MakeDirectory(_parts);
    }

    /// <summary>The file that the user chose, or for a split RAR archive the first one.</summary>
    public string Path { get; }

    /// <summary>Whether it cannot be read as one ordinary file.</summary>
    public bool IsSplit => _parts is not null;

    public string Name => System.IO.Path.GetFileName(Path);

    public long Length => _parts?.Sum(p => new FileInfo(p).Length) ?? new FileInfo(Path).Length;

    /// <summary>Opens the archive at its start. After a cancel, reading throws.</summary>
    public Stream Open(CancellationToken token = default) => _parts is null ? new CancellableFile(Path, token) : new JoinedStream(_parts, _more, token);

    /// <summary>The first bytes, which tell most kinds of archives apart. There are fewer if the file is smaller.</summary>
    public byte[] Start(int count)
    {
        var start = new byte[count];
        using var file = Open();
        return start[..file.ReadAtLeast(start, count, throwOnEndOfStream: false)];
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
