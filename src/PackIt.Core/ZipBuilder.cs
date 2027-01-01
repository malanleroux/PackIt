namespace PackIt.Core;

/// <summary>Creates .zip, .7z and .tar.gz files, and changes archives.</summary>
public static class ZipBuilder
{
    /// <summary>Creates an archive from files and folders. The extension decides which kind. An existing file is replaced only once the new one is complete.</summary>
    /// <param name="folder">Folder inside the archive to put them in; empty for the top level.</param>
    public static OperationResult Create(string zipPath, IEnumerable<string> sources, ZipOptions? options = null,
        IProgress<ProgressInfo>? progress = null, CancellationToken token = default, string folder = "")
    {
        zipPath = Path.GetFullPath(zipPath);
        sources = [.. sources];
        // A zip cannot contain itself, so the new one would replace this file without holding it.
        options ??= new ZipOptions();
        if (sources.Select(Path.GetFullPath).FirstOrDefault(s => s.Equals(zipPath, StringComparison.OrdinalIgnoreCase) || (options.PartSize > 0 && SplitFiles.IsPartOf(s, zipPath))) is { } itself)
            throw new ArchiveException(T($"{Path.GetFileName(itself)} is one of the files to compress. Choose another name for the new zip."));
        var first = options.PartSize > 0 ? SplitFiles.PartName(zipPath, 1) : zipPath;
        // Whoever called this knows about a zip that is there now, but not about one that appears later.
        var replace = File.Exists(first);
        using var turn = ZipTurn.Take(zipPath, progress, token);
        if (!replace && File.Exists(first)) throw AppearedMeanwhile(first);
        if (options.PartSize > 0 && SplitFiles.PartAfterGap(zipPath) is { } stray)
            throw new ArchiveException(T($"{Path.GetFileName(stray)} is there already, and belongs to another archive. Choose another name."));
        var inputs = Collect(sources, zipPath, PrefixFor(folder), token);
        // The parts of an older one that this replaces do not belong in it either.
        if (options.PartSize > 0) inputs.RemoveAll(i => SplitFiles.IsPartOf(i.SourcePath, zipPath));
        var tracker = new ProgressTracker(progress, inputs.Sum(i => i.Size), token);
        if (options.PartSize > 0) WriteParts(zipPath, options.PartSize, replace, output => Write(output, ArchiveNames.NewExtensionOf(zipPath), inputs, options, tracker), tracker);
        else ReplaceSafely(zipPath, replace, temp =>
        {
            using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 128 * 1024);
            Write(output, ArchiveNames.NewExtensionOf(zipPath), inputs, options, tracker);
        }, tracker);
        return new OperationResult(inputs.Count(i => !i.IsDirectory), 0, []);
    }

    /// <summary>Adds files and folders to an existing archive, replacing entries that have the same name.</summary>
    /// <param name="folder">Folder inside the archive to add to; empty for the top level.</param>
    /// <param name="options">For the files that are added. They can have a password of their own.</param>
    /// <param name="password">That of the archive, if it cannot be read without.</param>
    public static OperationResult Add(string zipPath, IEnumerable<string> sources, string folder = "", ZipOptions? options = null,
        IProgress<ProgressInfo>? progress = null, CancellationToken token = default, string? password = null)
    {
        zipPath = Path.GetFullPath(zipPath);
        using var turn = ZipTurn.Take(zipPath, progress, token);
        var inputs = Collect(sources, zipPath, PrefixFor(folder), token);
        var items = ArchiveReader.List(zipPath, password, token).Items;
        ThrowIfInTheWay(items, inputs);
        // An archive from Linux can hold both "Makefile" and "makefile". Then only the one with exactly the same name is replaced. A folder
        // has a slash at its end here, so it never takes the place of a file.
        var there = items.Select(EntryName).ToHashSet(StringComparer.Ordinal);
        var added = inputs.Select(i => i.EntryName).ToHashSet(StringComparer.Ordinal);
        var others = added.Where(a => !there.Contains(a)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var replaced = items.Where(i => EntryName(i) is var name && (added.Contains(name) || others.Contains(name))).Select(i => i.Path).ToHashSet(StringComparer.Ordinal);
        Edit(zipPath, new Changes(path => replaced.Contains(path) ? null : path, inputs), options, password, progress, token);
        return new OperationResult(inputs.Count(i => !i.IsDirectory), 0, []);
    }

    /// <summary>Deletes items, and everything beneath them, from an archive.</summary>
    public static OperationResult Delete(string zipPath, IReadOnlyCollection<string> paths,
        IProgress<ProgressInfo>? progress = null, CancellationToken token = default, string? password = null)
    {
        zipPath = Path.GetFullPath(zipPath);
        using var turn = ZipTurn.Take(zipPath, progress, token);
        var selection = new HashSet<string>(paths, StringComparer.Ordinal);
        var count = 0;
        Edit(zipPath, new Changes(path =>
        {
            if (!ArchiveReader.IsSelected(path, selection)) return path;
            count++;
            return null;
        }, []) { GoesWithFolder = path => path.LastIndexOf('/') is > 0 and var slash && ArchiveReader.IsSelected(path[..slash], selection) },
            null, password, progress, token, () => count > 0 || paths.Count == 0 ? null : ArchiveReader.NotThere(paths.First()));
        return new OperationResult(count, 0, []);
    }

    /// <summary>Gives a file or folder in an archive another name. With another folder before the name, that also moves it.</summary>
    public static OperationResult Rename(string zipPath, string path, string newPath,
        IProgress<ProgressInfo>? progress = null, CancellationToken token = default, string? password = null)
    {
        zipPath = Path.GetFullPath(zipPath);
        ThrowIfInvalid(newPath);
        using var turn = ZipTurn.Take(zipPath, progress, token);
        var items = ArchiveReader.List(zipPath, password, token).Items;
        if (!items.Any(i => IsMoved(i.Path))) throw ArchiveReader.NotThere(path);
        if (newPath == path) return new OperationResult(0, 0, []);
        if (newPath.StartsWith(path + "/", StringComparison.Ordinal)) throw new ArchiveException(T("A folder cannot be moved into itself."));
        ThrowIfTaken(items.Where(i => !IsMoved(i.Path)), newPath);
        var count = 0;
        Edit(zipPath, new Changes(old =>
        {
            if (!IsMoved(old)) return old;
            count++;
            return newPath + old[path.Length..];
        }, []), null, password, progress, token, () => count > 0 ? null : ArchiveReader.NotThere(path));
        return new OperationResult(count, 0, []);

        bool IsMoved(string old) => old == path || old.StartsWith(path + "/", StringComparison.Ordinal);
    }

    /// <summary>Makes an empty folder in an archive.</summary>
    public static OperationResult MakeFolder(string zipPath, string path,
        IProgress<ProgressInfo>? progress = null, CancellationToken token = default, string? password = null)
    {
        zipPath = Path.GetFullPath(zipPath);
        ThrowIfInvalid(path);
        using var turn = ZipTurn.Take(zipPath, progress, token);
        ThrowIfTaken(ArchiveReader.List(zipPath, password, token).Items, path);
        Edit(zipPath, new Changes(old => old, [new InputFile(path + "/", "", true, 0, DateTime.Now)]), null, password, progress, token);
        return new OperationResult(1, 0, []);
    }

    private static void ThrowIfInvalid(string path)
    {
        if (path.Length == 0 || SafePath.Normalize(path) != path) throw new ArchiveException(SafePath.InvalidName);
    }

    /// <summary>Names that differ only in capitals would be one file after extracting, so they count as the same.</summary>
    private static void ThrowIfTaken(IEnumerable<ArchiveItem> items, string path)
    {
        foreach (var item in items)
        {
            if ((item.Path + "/").StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)) throw NameIsTaken(path);
            if (!item.IsDirectory && path.StartsWith(item.Path + "/", StringComparison.OrdinalIgnoreCase)) throw new ArchiveException(T($"{item.Path} is a file, not a folder."));
        }
    }

    private static string EntryName(ArchiveItem item) => item.IsDirectory ? item.Path + "/" : item.Path;

    /// <summary>A file and a folder cannot have the same name after extracting. An archive from Linux can have such a pair already, such as BUILD and build.</summary>
    private static void ThrowIfInTheWay(IReadOnlyList<ArchiveItem> items, List<InputFile> inputs)
    {
        var (folders, newFolders) = (new HashSet<string>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var (files, exactFolders) = (items.Where(i => !i.IsDirectory).Select(i => i.Path).ToHashSet(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
        foreach (var item in items)
        {
            AddFolders(folders, EntryName(item));
            AddFolders(exactFolders, EntryName(item));
        }
        foreach (var input in inputs) AddFolders(newFolders, input.EntryName);
        newFolders.ExceptWith(newFolders.Where(exactFolders.Contains).ToList());
        if (items.FirstOrDefault(i => !i.IsDirectory && newFolders.Contains(i.Path)) is { } file) throw new ArchiveException(T($"{file.Path} is a file, not a folder."));
        if (inputs.FirstOrDefault(i => !i.IsDirectory && folders.Contains(i.EntryName) && !files.Contains(i.EntryName)) is { } input2) throw NameIsTaken(input2.EntryName);

        static void AddFolders(HashSet<string> all, string path)
        {
            for (var slash = path.LastIndexOf('/'); slash > 0 && all.Add(path[..slash]); slash = path.LastIndexOf('/', slash - 1)) { }
        }
    }

    private static ArchiveException NameIsTaken(string path) => new(T($"There is already an item with the name {path[(path.LastIndexOf('/') + 1)..]}."));

    /// <param name="findProblem">Called before the new archive takes the place of the old one.</param>
    private static void Edit(string path, Changes changes, ZipOptions? options, string? password, IProgress<ProgressInfo>? progress, CancellationToken token, Func<Exception?>? findProblem = null)
    {
        var tracker = new ProgressTracker(progress, 0, token);
        ReplaceSafely(path, true, temp =>
        {
            using var source = ArchiveSource.Open(path, password, token);
            if (!source.CanModify) throw new ArchiveException(T("This archive cannot be changed."));
            try { source.Edit(changes, options ?? new ZipOptions(), temp, tracker); }
            catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException or OperationCanceledException or ArgumentException)) { throw ArchiveSource.Translate(ex, source.IsEncrypted, password); }
            if (findProblem?.Invoke() is { } problem) throw problem;
            ArchiveReader.CopyZoneIdentifier(path, temp);
        }, tracker);
    }

    /// <summary>Lets <paramref name="write"/> fill a temporary file beside the target, then swaps it in.</summary>
    internal static void ReplaceSafely(string path, bool replace, Action<string> write, ProgressTracker tracker)
    {
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".packit-{Guid.NewGuid():N}.tmp");
        try
        {
            write(temp);
            tracker.Check(); // after this it is too late to change one's mind
            BusyFile.Retry(() => File.Move(temp, path, overwrite: replace));
        }
        catch (IOException) when (!replace && File.Exists(path)) { throw AppearedMeanwhile(path); }
        finally
        {
            BusyFile.DeleteTemporary(temp);
        }
    }

    /// <summary>The same for an archive in several files. If one of them cannot be put in its place, the old ones come back.</summary>
    private static void WriteParts(string path, long partSize, bool replace, Action<Stream> write, ProgressTracker tracker)
    {
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".packit-{Guid.NewGuid():N}.tmp");
        List<string> old = [];
        using var output = new SplitStream(temp, partSize);
        try
        {
            write(output);
            output.Dispose();
            tracker.Check();
            List<(string From, string To)> moved = [], moves = [.. replace ? SplitFiles.PartsOf(path).Select((part, i) => (part, $"{temp}.old{i}")) : [],
                .. output.Parts.Select((part, i) => (part, SplitFiles.PartName(path, i + 1)))];
            try
            {
                foreach (var move in moves)
                {
                    BusyFile.Retry(() => File.Move(move.From, move.To));
                    moved.Add(move);
                }
            }
            catch
            {
                string? stuck = null;
                foreach (var (from, to) in Enumerable.Reverse(moved))
                {
                    // One that fails must not stop the others. An old part then keeps its temporary name.
                    try { BusyFile.Retry(() => File.Move(to, from)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        if (to.StartsWith(temp, StringComparison.Ordinal)) stuck = T($"Another program is using the files, so {Path.GetFileName(from)} could not get its old name back. It is now called {Path.GetFileName(to)}.");
                    }
                }
                if (stuck is not null) throw new ArchiveException(stuck);
                throw;
            }
            old.AddRange(moved.Select(m => m.To).Where(f => f.StartsWith(temp, StringComparison.Ordinal)));
        }
        catch (IOException) when (!replace && File.Exists(SplitFiles.PartName(path, 1))) { throw AppearedMeanwhile(SplitFiles.PartName(path, 1)); }
        finally
        {
            output.Dispose();
            foreach (var part in output.Parts) BusyFile.DeleteTemporary(part);
            foreach (var part in old)
            {
                try { File.SetAttributes(part, FileAttributes.Normal); } // one that is read-only cannot be deleted
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* then it stays */ }
                BusyFile.DeleteTemporary(part);
            }
        }
    }

    private static ArchiveException AppearedMeanwhile(string path) =>
        new(T($"Another program made {Path.GetFileName(path)} in the meantime. That file was left as it is, and no new zip was made. Try again, or choose another name."));

    private static void Write(Stream output, string? extension, List<InputFile> inputs, ZipOptions options, ProgressTracker tracker)
    {
        var hasPassword = !string.IsNullOrEmpty(options.Password);
        if (extension == ArchiveNames.TarGzExtension && hasPassword)
            throw new ArgumentException(T("A .tar.gz file cannot have a password. Choose another file type."));
        if (extension == ArchiveNames.SevenZipExtension) SevenZipWriter.Write(output, inputs, options.Level, hasPassword ? options.Password : null, tracker);
        else if (extension == ArchiveNames.TarGzExtension) TarGzWriter.Write(output, inputs, options.Level, tracker);
        else if (extension == ArchiveNames.ProgramExtension)
        {
            if (options.PartSize > 0) throw new ArgumentException(T("A program that unpacks itself cannot be split."));
            using (var program = (options.Program ?? throw new ArgumentException("The program is missing."))()) SelfExtracting.WriteProgram(program, output);
            ZipWriter.Write(output, inputs, options, tracker);
            SelfExtracting.ThrowIfTooLarge(output.Length);
        }
        else ZipWriter.Write(output, inputs, options, tracker);
    }

    private static string PrefixFor(string folder) => folder.Length == 0 ? "" : folder.TrimEnd('/') + "/";

    private static List<InputFile> Collect(IEnumerable<string> sources, string zipPath, string prefix, CancellationToken token)
    {
        var inputs = new List<InputFile>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources.Select(s => Path.TrimEndingDirectorySeparator(Path.GetFullPath(s))).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // A drive root such as "D:\" has no name of its own.
            var name = Path.GetFileName(source);
            if (name.Length == 0) name = source[..1];
            // Two sources from different folders may share a name; keep both.
            name = SafePath.MakeUnique(name, names.Contains);
            names.Add(name);
            if (Directory.Exists(source)) AddFolder(new DirectoryInfo(source), prefix + name);
            else if (File.Exists(source)) AddFile(new FileInfo(source), prefix + name);
            else throw new FileNotFoundException(T($"File not found: {source}"), source);
        }
        return inputs;

        void AddFolder(DirectoryInfo dir, string entryName)
        {
            token.ThrowIfCancellationRequested();
            inputs.Add(new InputFile(entryName + "/", dir.FullName, true, 0, ClampTime(dir.LastWriteTime)));
            foreach (var child in dir.EnumerateFileSystemInfos())
            {
                if (child is DirectoryInfo sub)
                {
                    // Following junctions and directory links could loop forever.
                    if (sub.LinkTarget is null) AddFolder(sub, $"{entryName}/{sub.Name}");
                }
                else
                {
                    AddFile((FileInfo)child, $"{entryName}/{child.Name}");
                }
            }
        }

        void AddFile(FileInfo file, string entryName)
        {
            if (file.FullName.Equals(zipPath, StringComparison.OrdinalIgnoreCase)) return;
            file.Refresh(); // the list of a folder can tell an old size
            var size = file.Length;
            // That of a link is the size of the link, and not of the file.
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.ResolveLinkTarget(true) is FileInfo target) size = target.Length;
            inputs.Add(new InputFile(entryName, file.FullName, false, size, ClampTime(file.LastWriteTime)));
        }
    }

    // The zip format can only represent 1980 through 2107.
    private static DateTime ClampTime(DateTime t) =>
        t.Year < 1980 ? new DateTime(1980, 1, 1) : t.Year > 2107 ? new DateTime(2107, 12, 31) : t;
}
