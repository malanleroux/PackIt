namespace PackIt.Core;

/// <summary>Creates .zip, .7z and .tar.gz files, and modifies .zip files.</summary>
public static class ZipBuilder
{
    /// <summary>Creates an archive from files and folders. The extension decides which kind. An existing file is replaced only once the new one is complete.</summary>
    public static OperationResult Create(string zipPath, IEnumerable<string> sources, ZipOptions? options = null,
        IProgress<ProgressInfo>? progress = null, CancellationToken token = default)
    {
        zipPath = Path.GetFullPath(zipPath);
        sources = [.. sources];
        // A zip cannot contain itself, so the new one would replace this file without holding it.
        if (sources.Any(s => Path.GetFullPath(s).Equals(zipPath, StringComparison.OrdinalIgnoreCase)))
            throw new ArchiveException($"{Path.GetFileName(zipPath)} is one of the files to compress. Choose another name for the new zip.");
        // Whoever called this knows about a zip that is there now, but not about one that appears later.
        var replace = File.Exists(zipPath);
        using var turn = ZipTurn.Take(zipPath, progress, token);
        if (!replace && File.Exists(zipPath)) throw AppearedMeanwhile(zipPath);
        var inputs = Collect(sources, zipPath, "", token);
        var tracker = new ProgressTracker(progress, inputs.Sum(i => i.Size), token);
        ReplaceSafely(zipPath, replace, temp => Write(temp, ArchiveNames.NewExtensionOf(zipPath), inputs, options ?? new ZipOptions(), tracker));
        return new OperationResult(inputs.Count(i => !i.IsDirectory), 0, []);
    }

    /// <summary>Adds files and folders to an existing zip, replacing entries that have the same name.</summary>
    /// <param name="folder">Folder inside the zip to add to; empty for the top level.</param>
    public static OperationResult Add(string zipPath, IEnumerable<string> sources, string folder = "",
        ZipOptions? options = null, IProgress<ProgressInfo>? progress = null, CancellationToken token = default)
    {
        zipPath = Path.GetFullPath(zipPath);
        using var turn = ZipTurn.Take(zipPath, progress, token);
        var inputs = Collect(sources, zipPath, folder.Length == 0 ? "" : folder.TrimEnd('/') + "/", token);
        var total = inputs.Sum(i => i.Size);
        // The new data is compressed, then copied; its compressed size is unknown, so count only the known parts.
        var tracker = new ProgressTracker(progress, total + new FileInfo(zipPath).Length, token);
        var replaced = inputs.Select(i => i.EntryName.TrimEnd('/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ReplaceSafely(zipPath, true, temp =>
        {
            var added = temp + "2";
            try
            {
                Write(added, null, inputs, options ?? new ZipOptions(), tracker);
                ZipMerger.Merge(zipPath, added, name => !replaced.Contains(SafePath.Normalize(name)), temp, tracker);
            }
            finally
            {
                File.Delete(added);
            }
        });
        return new OperationResult(inputs.Count(i => !i.IsDirectory), 0, []);
    }

    /// <summary>Deletes items, and everything beneath them, from a zip.</summary>
    public static OperationResult Delete(string zipPath, IReadOnlyCollection<string> paths,
        IProgress<ProgressInfo>? progress = null, CancellationToken token = default)
    {
        zipPath = Path.GetFullPath(zipPath);
        using var turn = ZipTurn.Take(zipPath, progress, token);
        var tracker = new ProgressTracker(progress, new FileInfo(zipPath).Length, token);
        var count = 0;
        ReplaceSafely(zipPath, true, temp => ZipMerger.Merge(zipPath, null, original =>
        {
            var name = SafePath.Normalize(original);
            var doomed = paths.Any(p => name == p || name.StartsWith(p + "/", StringComparison.Ordinal));
            if (doomed) count++;
            return !doomed;
        }, temp, tracker));
        return new OperationResult(count, 0, []);
    }

    /// <summary>Lets <paramref name="write"/> fill a temporary file beside the target, then swaps it in.</summary>
    private static void ReplaceSafely(string path, bool replace, Action<string> write)
    {
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".packit-{Guid.NewGuid():N}.tmp");
        try
        {
            write(temp);
            BusyFile.Retry(() => File.Move(temp, path, overwrite: replace));
        }
        catch (IOException) when (!replace && File.Exists(path)) { throw AppearedMeanwhile(path); }
        finally
        {
            File.Delete(temp);
        }
    }

    private static ArchiveException AppearedMeanwhile(string path) =>
        new($"Another program made {Path.GetFileName(path)} in the meantime. That file was left as it is, and no new zip was made. Try again, or choose another name.");

    private static void Write(string path, string? extension, List<InputFile> inputs, ZipOptions options, ProgressTracker tracker)
    {
        var hasPassword = !string.IsNullOrEmpty(options.Password);
        if (extension == ArchiveNames.TarGzExtension && hasPassword)
            throw new ArgumentException("A .tar.gz file cannot have a password. Choose another file type.");
        if (extension != ArchiveNames.SevenZipExtension && options.Password?.Any(c => c is < ' ' or > '~') == true)
            throw new ArgumentException("Use only unaccented letters, digits and symbols in the password. "
                + "Programs disagree on how to encode other characters, so the zip might not open elsewhere.");
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 128 * 1024);
        if (extension == ArchiveNames.SevenZipExtension) SevenZipWriter.Write(output, inputs, options.Level, hasPassword ? options.Password : null, tracker);
        else if (extension == ArchiveNames.TarGzExtension) TarGzWriter.Write(output, inputs, options.Level, tracker);
        else ZipWriter.Write(output, inputs, options, tracker);
    }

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
            else throw new FileNotFoundException($"File not found: {source}", source);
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
            inputs.Add(new InputFile(entryName, file.FullName, false, file.Length, ClampTime(file.LastWriteTime)));
        }
    }

    // The zip format can only represent 1980 through 2107.
    private static DateTime ClampTime(DateTime t) =>
        t.Year < 1980 ? new DateTime(1980, 1, 1) : t.Year > 2107 ? new DateTime(2107, 12, 31) : t;
}
