using System.Buffers;
using ICSharpCode.SharpZipLib.Checksum;

namespace PackIt.Core;

/// <summary>Lists, extracts and tests archives of any supported format.</summary>
public static class ArchiveReader
{
    private const int DiskFull = unchecked((int)0x80070070);

    public static ArchiveListing List(string archivePath, string? password = null, CancellationToken token = default)
    {
        using var source = ArchiveSource.Open(archivePath, password, token);
        var items = new List<ArchiveItem>();
        Guard(source, password, () => source.VisitList(item =>
        {
            token.ThrowIfCancellationRequested();
            items.Add(item);
            return true;
        }), token);
        token.ThrowIfCancellationRequested();
        return new ArchiveListing(source.Format, source.CanModify, items);
    }

    /// <summary>Reads the start of one file into memory, for a preview.</summary>
    /// <param name="most">How many bytes are enough. There are fewer if the file is smaller.</param>
    public static byte[] ReadStart(string archivePath, string path, int most, string? password = null, CancellationToken token = default)
    {
        using var source = ArchiveSource.Open(archivePath, password, token);
        byte[]? result = null;
        Guard(source, password, () => source.Visit((item, open) =>
        {
            token.ThrowIfCancellationRequested();
            if (item.IsDirectory || item.Path != path) return true;
            if (item.IsEncrypted && string.IsNullOrEmpty(password)) throw new ArchivePasswordException(T("This archive is password protected."));
            try
            {
                using var input = open();
                var start = new MemoryStream();
                var buffer = new byte[64 * 1024];
                for (int read; start.Length < most && (read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, most - start.Length))) > 0;)
                {
                    token.ThrowIfCancellationRequested();
                    start.Write(buffer, 0, read);
                }
                result = start.ToArray();
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { throw ArchiveSource.Translate(ex, item.IsEncrypted, password); }
            return false;
        }), token);
        return result ?? throw NotThere(path);
    }

    public static ArchiveException NotThere(string path) => new(T($"{path} is not in the archive."));

    /// <summary>Extracts everything, or only the items in <paramref name="paths"/> and anything beneath them.</summary>
    /// <param name="stripPrefix">Leading folder (for example "docs/") removed from extracted paths.</param>
    /// <param name="mergeSameFolder">If the archive holds a single folder that is called the same as the destination, extracts
    /// its contents straight into the destination. Otherwise "docs.zip" would often end up in "docs\docs".</param>
    /// <param name="ask">Asked once, about the first file that already exists. The answer replaces <paramref name="existing"/>.</param>
    /// <param name="withoutFolders">Puts each of the <paramref name="paths"/> straight into the destination, without the folders that it is
    /// in. What is beneath it keeps its place. <paramref name="stripPrefix"/> is not used then.</param>
    public static OperationResult Extract(string archivePath, string destination, string? password = null,
        IReadOnlyCollection<string>? paths = null, ExistingFilePolicy existing = ExistingFilePolicy.KeepBoth,
        string stripPrefix = "", IProgress<ProgressInfo>? progress = null, CancellationToken token = default,
        bool mergeSameFolder = false, Func<string, ExistingFilePolicy>? ask = null, bool withoutFolders = false)
    {
        var chosen = withoutFolders ? new HashSet<string>(paths ?? [], StringComparer.Ordinal) : null;
        var written = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // file on the disk, and its path in the archive
        var zone = ReadZoneIdentifier(archivePath);
        var skipped = 0;
        var added = new List<string>();
        try
        {
            return Process(archivePath, password, paths, progress, token, Begin, ExtractItem) with { Skipped = skipped };
        }
        catch (ArchivePasswordException)
        {
            // The caller asks for the password and starts again. These files would then count as already there.
            foreach (var file in added) DeleteIfPossible(file);
            throw;
        }

        void Begin(IReadOnlyList<ArchiveItem> items)
        {
            Directory.CreateDirectory(destination);
            if (mergeSameFolder && OnlyFolder(items) is { } folder
                && folder.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(destination)), StringComparison.OrdinalIgnoreCase))
                stripPrefix = folder + "/";
        }

        bool ExtractItem(ArchiveItem item, Func<Stream> open, ProgressTracker tracker)
        {
            if (item.IsDirectory && item.Path.Length == stripPrefix.Length - 1 && stripPrefix.StartsWith(item.Path, StringComparison.Ordinal))
                return false; // the destination itself
            var relative = item.Path.StartsWith(stripPrefix, StringComparison.Ordinal) ? item.Path[stripPrefix.Length..] : item.Path;
            if (chosen is not null) relative = item.Path[(ChosenPart(item.Path, chosen).LastIndexOf('/') + 1)..];
            if (relative.Length == 0) return false;
            var target = SafePath.Combine(destination, relative);
            if (item.IsDirectory)
            {
                Directory.CreateDirectory(target);
                return false;
            }
            // Two files of the archive can end up with the same name here. Neither may take the place of the other.
            if (written.TryGetValue(target, out var other) && other != item.Path) target = SafePath.MakeUnique(target, Path.Exists);
            else if (File.Exists(target))
            {
                if (ask is not null)
                {
                    existing = ask(target);
                    ask = null;
                }
                if (existing == ExistingFilePolicy.Skip)
                {
                    skipped++;
                    return false;
                }
                if (existing == ExistingFilePolicy.KeepBoth) target = SafePath.MakeUnique(target, Path.Exists);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // Write beside the target first, so a bad password or damaged data never destroys an existing file.
            var temp = Path.Combine(Path.GetDirectoryName(target)!, $".packit-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    CopyVerified(item, open, output, tracker);
                if (item.Modified is { Year: > 1601 } modified) File.SetLastWriteTime(temp, modified);
                if (zone is not null) WriteZoneIdentifier(temp, zone);
                var isNew = !File.Exists(target);
                File.Move(temp, target, overwrite: existing == ExistingFilePolicy.Overwrite);
                if (isNew) added.Add(target);
                written[target] = item.Path;
            }
            finally
            {
                BusyFile.DeleteTemporary(temp);
            }
            return true;
        }
    }

    /// <summary>The chosen item that this path is, or that it is beneath. A file that is chosen together with its folder stays in that folder.</summary>
    private static string ChosenPart(string path, HashSet<string> chosen)
    {
        for (var slash = path.IndexOf('/'); slash > 0; slash = path.IndexOf('/', slash + 1))
            if (chosen.Contains(path[..slash])) return path[..slash];
        return path;
    }

    /// <summary>The folder that holds everything in the archive, if there is one with nothing beside it.</summary>
    private static string? OnlyFolder(IReadOnlyList<ArchiveItem> items)
    {
        if (items.Count == 0) return null;
        var folder = items[0].Path.Split('/')[0];
        return items.All(i => i.Path.StartsWith(folder + "/", StringComparison.Ordinal) || (i.IsDirectory && i.Path == folder)) ? folder : null;
    }

    private static void DeleteIfPossible(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* opened by another program meanwhile */ }
    }

    /// <summary>Decompresses everything without writing it, checking integrity.</summary>
    public static OperationResult Test(string archivePath, string? password = null,
        IProgress<ProgressInfo>? progress = null, CancellationToken token = default) =>
        Process(archivePath, password, null, progress, token, null, (item, open, tracker) =>
        {
            if (item.IsDirectory) return false;
            if (item.Problem is not null) return true; // it cannot be extracted, but that is no damage
            CopyVerified(item, open, Stream.Null, tracker);
            return true;
        });

    private static OperationResult Process(string archivePath, string? password, IReadOnlyCollection<string>? paths,
        IProgress<ProgressInfo>? progress, CancellationToken token, Action<IReadOnlyList<ArchiveItem>>? begin,
        Func<ArchiveItem, Func<Stream>, ProgressTracker, bool> action)
    {
        var selection = paths is null ? null : new HashSet<string>(paths, StringComparer.Ordinal);
        var items = List(archivePath, password, token).Items.Where(i => IsSelected(i.Path, selection)).ToList();
        // Find this out before anything is written, not halfway.
        if (string.IsNullOrEmpty(password) && items.Any(i => i.IsEncrypted && !i.IsDirectory))
            throw new ArchivePasswordException(T("This archive is password protected."));
        begin?.Invoke(items);
        var tracker = new ProgressTracker(progress, ArchiveItem.TotalSize(items), token);
        var errors = new List<string>();
        var (count, left) = (0, items.Count);
        var passwordIsRight = false; // known as soon as one encrypted file turned out to be intact

        using var source = ArchiveSource.Open(archivePath, password, token);
        try
        {
            // What comes after the last item that is wanted is only worth reading if it can show damage.
            if (left > 0 || (selection is null && source.IsCheckedAtEnd)) Guard(source, password, () => source.Visit((item, open) => { Handle(item, open); return left > 0 || source.IsCheckedAtEnd; }), token);
        }
        catch (ArchivePasswordException ex) when (passwordIsRight)
        {
            throw new ArchiveException(T("The archive is damaged."), ex);
        }
        try
        {
            // A chosen folder may have had more in it than what the list shows.
            source.CheckEnd(isWhole: selection is null || left > 0 || items.Any(i => i.IsDirectory || !selection.Contains(i.Path)));
        }
        catch (InvalidDataException)
        {
            errors.Add(T($"{Path.GetFileName(archivePath)}: The checksum does not match, so at least one of the files in it is damaged."));
        }
        catch (ArchiveException ex)
        {
            errors.Add($"{Path.GetFileName(archivePath)}: {ex.Message}");
        }
        return new OperationResult(count, 0, errors);

        void Handle(ArchiveItem item, Func<Stream> open)
        {
            if (!IsSelected(item.Path, selection)) return;
            left--;
            tracker.StartFile(item.Path);
            try
            {
                if (!action(item, open, tracker)) return;
                count++;
                if (item.IsEncrypted && item.Size > 0) passwordIsRight = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex.HResult != DiskFull)
            {
                token.ThrowIfCancellationRequested(); // the library may report a cancel as damaged data
                var translated = ArchiveSource.Translate(ex, item.IsEncrypted, password);
                // A wrong password affects everything, so stop. Other failures only cost that one file.
                if (translated is ArchivePasswordException)
                {
                    if (!passwordIsRight) throw translated;
                    translated = new ArchiveException(T("The file is damaged, or it has another password."));
                }
                errors.Add($"{item.Path}: {translated.Message}");
            }
        }
    }

    private static void Guard(ArchiveSource source, string? password, Action visit, CancellationToken token)
    {
        try
        {
            visit();
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token); // the library may report a cancel as damaged data
        }
        catch (Exception ex) when (ex is not (IOException or OperationCanceledException or ArchiveException))
        {
            throw ArchiveSource.Translate(ex, source.IsEncrypted, password);
        }
    }

    /// <summary>Whether this is one of the selected items, or anything beneath one. Without a selection, everything is.</summary>
    public static bool IsSelected(string path, HashSet<string>? selection)
    {
        if (selection is null || selection.Contains(path)) return true;
        for (var i = path.LastIndexOf('/'); i > 0; i = path.LastIndexOf('/', i - 1))
            if (selection.Contains(path[..i])) return true;
        return false;
    }

    private static void CopyVerified(ArchiveItem item, Func<Stream> open, Stream output, ProgressTracker tracker)
    {
        var crc = new Crc32();
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024); // a new one for each of many small files takes longer than the files
        try
        {
            using var input = open();
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, read);
                if (item.Crc is not null) crc.Update(new ArraySegment<byte>(buffer, 0, read));
                tracker.Add(read);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        if (item.Crc is { } expected && (uint)crc.Value != expected)
        {
            throw item.IsEncrypted
                ? new ArchivePasswordException(T("The password is wrong, or the archive is damaged."))
                : new ArchiveException(T("Checksum mismatch: the data is damaged."));
        }
    }

    // Windows marks downloaded files with a "Zone.Identifier" stream. Passing it on keeps SmartScreen
    // and Office Protected View working for files that came out of a downloaded archive.
    private static byte[]? ReadZoneIdentifier(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return File.ReadAllBytes(path + ":Zone.Identifier"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    /// <summary>For an archive that takes the place of another one.</summary>
    internal static void CopyZoneIdentifier(string from, string to)
    {
        if (ReadZoneIdentifier(from) is { } zone) WriteZoneIdentifier(to, zone);
    }

    private static void WriteZoneIdentifier(string path, byte[] zone)
    {
        try { File.WriteAllBytes(path + ":Zone.Identifier", zone); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { /* e.g. FAT32 */ }
    }
}
