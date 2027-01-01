namespace PackIt;

/// <summary>Folders with copies of files from archives, for other programs to open or take over. They go when PackIt closes.</summary>
internal static class TempFolders
{
    private const string Prefix = "PackIt-", DragPrefix = "PackIt-drag-", OldPrefix = "PackIt-old-";

    private sealed record Copy(string Path, long Size, DateTime Changed);

    private sealed record Mine(string Path, bool IsForDragging)
    {
        public List<Copy> Copies { get; } = [];
        public DateTime Filled { get; set; }
    }

    private static readonly List<Mine> Folders = [];

    /// <param name="forDragging">For files that are dropped or pasted elsewhere. Nobody saves something of their own in there.</param>
    public static string Make(bool forDragging = false)
    {
        var folder = Directory.CreateTempSubdirectory(forDragging ? DragPrefix : Prefix).FullName;
        Folders.Add(new Mine(folder, forDragging));
        return folder;
    }

    /// <summary>To be called when the copies are complete. Only these are deleted later, and only while they are unchanged.</summary>
    public static void Remember(string folder)
    {
        var mine = Folders.First(m => m.Path == folder);
        mine.Filled = DateTime.UtcNow;
        mine.Copies.Clear();
        mine.Copies.AddRange(new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Select(f => new Copy(f.FullName, f.Length, f.LastWriteTimeUtc)));
    }

    /// <summary>Deletes a folder at once, for when the work was stopped or failed. That can be to make space on a full disk.</summary>
    public static void Discard(string folder)
    {
        Folders.RemoveAll(m => m.Path == folder);
        DeleteAll(folder);
    }

    /// <summary>
    /// Deletes the copies. What the user saved beside them stays, because "Save as" in another program starts in the folder of the file.
    /// </summary>
    /// <param name="onClipboard">Files that can still be pasted. They stay, and <see cref="DeleteOld"/> gets them later.</param>
    /// <param name="copying">How long File Explorer may take to copy what was dropped or pasted. It does not tell when it is done.</param>
    public static void Delete(IReadOnlyCollection<string> onClipboard, TimeSpan copying)
    {
        foreach (var mine in Folders)
        {
            if (mine.IsForDragging && (DateTime.UtcNow - mine.Filled < copying || onClipboard.Any(f => f.StartsWith(mine.Path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))) continue;
            foreach (var copy in mine.Copies)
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
            DeleteIfEmpty(new DirectoryInfo(mine.Path));
        }
        Folders.Clear();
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

    private static void DeleteAll(string folder)
    {
        try { Directory.Delete(folder, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next time */ }
    }

    /// <summary>Where to move a program to that is in use, and so cannot be deleted yet. <see cref="DeleteOld"/> gets it later.</summary>
    public static string ForOldProgram(string extension) => Path.Combine(Path.GetTempPath(), $"{OldPrefix}{Guid.NewGuid():N}{extension}");

    public static void DeleteOldPrograms()
    {
        foreach (var program in Directory.EnumerateFiles(Path.GetTempPath(), OldPrefix + "*"))
        {
            try { File.Delete(program); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* still in use */ }
        }
    }

    /// <summary>
    /// Deletes what is left of dragging and copying, and of old programs. File Explorer may still be copying what is newer than a day.
    /// </summary>
    /// <param name="all">Also what is newer, for when there is no next time.</param>
    public static void DeleteOld(bool all = false)
    {
        try
        {
            DeleteOldPrograms();
            foreach (var folder in new DirectoryInfo(Path.GetTempPath()).EnumerateDirectories(DragPrefix + "*").Where(f => all || f.CreationTimeUtc < DateTime.UtcNow.AddDays(-1)))
                DeleteAll(folder.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next time */ }
    }
}
