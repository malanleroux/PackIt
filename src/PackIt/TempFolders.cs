namespace PackIt;

/// <summary>Folders with copies of files from archives, for other programs to open or take over. They go when PackIt closes.</summary>
internal static class TempFolders
{
    private const string Prefix = "PackIt-", DragPrefix = "PackIt-drag-";

    private sealed record Copy(string Path, long Size, DateTime Changed);

    private static readonly List<(string Folder, List<Copy> Copies)> Mine = [];

    /// <param name="forDragging">For files that are dropped or pasted elsewhere. Nobody saves something of their own in there.</param>
    public static string Make(bool forDragging = false)
    {
        var folder = Directory.CreateTempSubdirectory(forDragging ? DragPrefix : Prefix).FullName;
        Mine.Add((folder, []));
        return folder;
    }

    /// <summary>To be called when the copies are complete. Only these are deleted later, and only while they are unchanged.</summary>
    public static void Remember(string folder)
    {
        var copies = Mine.First(m => m.Folder == folder).Copies;
        copies.Clear();
        copies.AddRange(new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Select(f => new Copy(f.FullName, f.Length, f.LastWriteTimeUtc)));
    }

    /// <summary>
    /// Deletes the copies. What the user saved beside them stays, because "Save as" in another program starts in the folder of the file.
    /// </summary>
    public static void Delete()
    {
        foreach (var (folder, copies) in Mine)
        {
            foreach (var copy in copies)
            {
                try
                {
                    var file = new FileInfo(copy.Path);
                    if (!file.Exists || file.Length != copy.Size || file.LastWriteTimeUtc != copy.Changed) continue;
                    file.Attributes = FileAttributes.Normal;
                    file.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* still open in another program */ }
            }
            DeleteIfEmpty(new DirectoryInfo(folder));
        }
        Mine.Clear();
    }

    private static void DeleteIfEmpty(DirectoryInfo folder)
    {
        try
        {
            foreach (var inner in folder.EnumerateDirectories()) DeleteIfEmpty(inner);
            if (!folder.EnumerateFileSystemInfos().Any()) folder.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* as above */ }
    }

    /// <summary>Deletes what is left of dragging, for example after a crash. File Explorer may still be copying what is newer than a day.</summary>
    public static void DeleteOld()
    {
        try
        {
            foreach (var folder in new DirectoryInfo(Path.GetTempPath()).EnumerateDirectories(DragPrefix + "*").Where(f => f.CreationTimeUtc < DateTime.UtcNow.AddDays(-1)))
            {
                try { folder.Delete(true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next time */ }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next time */ }
    }
}
