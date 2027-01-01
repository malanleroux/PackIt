namespace PackIt.Core;

/// <summary>One file or folder inside an archive. <see cref="Path"/> is always '/'-separated and safe to extract.</summary>
public sealed record ArchiveItem(
    string Path,
    bool IsDirectory,
    long Size,
    long CompressedSize,
    DateTime? Modified,
    bool IsEncrypted,
    string Method,
    uint? Crc)
{
    public string Name => Path[(Path.LastIndexOf('/') + 1)..];

    /// <summary>Why PackIt cannot extract this, although nothing is wrong with the archive. Mostly null.</summary>
    public string? Problem { get; init; }

    /// <summary>The size of these together. A damaged or hostile archive can give sizes that are too large to add up.</summary>
    public static long TotalSize(IEnumerable<ArchiveItem> items) => items.Aggregate(0L, (sum, i) => i.Size > long.MaxValue - sum ? long.MaxValue : sum + i.Size);
}

public sealed record ArchiveListing(string Format, bool CanModify, IReadOnlyList<ArchiveItem> Items);

public readonly record struct ProgressInfo(string CurrentFile, long BytesDone, long BytesTotal);

public enum ExistingFilePolicy { Overwrite, Skip, KeepBoth }

public enum ZipLevel { Store, Fast, Normal, Maximum }

public enum ZipEncryptionMethod
{
    /// <summary>Strong. Opens in 7-Zip, WinZip, WinRAR and PackIt, but possibly not in Windows Explorer.</summary>
    Aes256,
    /// <summary>Weak legacy "ZipCrypto". Opens everywhere, including Windows Explorer.</summary>
    ZipCrypto,
}

/// <summary>How a zip is compressed. A .7z file always uses LZMA2, and a .tar.gz file Deflate.</summary>
public enum PackMethod
{
    /// <summary>Opens in every zip program.</summary>
    Deflate,
    /// <summary>Smaller and faster, but older programs and Windows Explorer cannot open it.</summary>
    Zstandard,
}

/// <param name="Encryption">Only for zips. A .7z file always uses AES-256.</param>
/// <param name="PartSize">If not zero, a new archive is cut into files of this many bytes. See <see cref="SplitFiles"/>.</param>
/// <param name="Program">Opens packit.exe, which an .exe file starts with. See <see cref="SelfExtracting"/>.</param>
public sealed record ZipOptions(
    ZipLevel Level = ZipLevel.Normal,
    string? Password = null,
    ZipEncryptionMethod Encryption = ZipEncryptionMethod.Aes256,
    PackMethod Method = PackMethod.Deflate,
    long PartSize = 0,
    Func<Stream>? Program = null);

public sealed record OperationResult(int Processed, int Skipped, IReadOnlyList<string> Errors);

/// <summary>An archive could not be read; the message is suitable for showing to the user.</summary>
public class ArchiveException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A password is missing or wrong.</summary>
public sealed class ArchivePasswordException(string message, Exception? inner = null) : ArchiveException(message, inner);
