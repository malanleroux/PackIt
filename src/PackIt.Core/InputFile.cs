namespace PackIt.Core;

/// <summary>A file or folder that goes into a new archive.</summary>
/// <param name="EntryName">The name in the archive. That of a folder ends with '/'.</param>
/// <param name="Size">The size when the list was made. The file may have changed since.</param>
internal sealed record InputFile(string EntryName, string SourcePath, bool IsDirectory, long Size, DateTime Modified)
{
    public FileStream Open() => new(SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);

    /// <summary>Reads exactly this much, which was there when the file was opened.</summary>
    public void Read(Stream file, byte[] buffer, int start, int length)
    {
        if (file.ReadAtLeast(buffer.AsSpan(start, length), length, throwOnEndOfStream: false) < length) throw BecameSmaller();
    }

    public ArchiveException BecameSmaller() =>
        new(T($"{SourcePath} became smaller while it was being compressed. Try again when no other program is changing it."));
}
