namespace PackIt.Core;

/// <summary>Which files count as archives, and what to call the zips and folders made from them.</summary>
public static class ArchiveNames
{
    /// <summary>PackIt's own extension, which new files get unless the user chooses ".zip". Such a file is a normal zip with another name.</summary>
    public const string PackItExtension = ".packit";

    public const string SevenZipExtension = ".7z", TarGzExtension = ".tar.gz", ProgramExtension = ".exe";

    /// <summary>The extensions of the files PackIt makes. The first is the default.</summary>
    public static readonly string[] NewExtensions = [PackItExtension, ".zip", SevenZipExtension, TarGzExtension, ProgramExtension];

    /// <summary>The extensions of the files PackIt opens.</summary>
    public static readonly string[] Extensions =
        [".zip", PackItExtension, ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".tbz2", ".xz", ".txz", ".zst", ".tzst", ".lz", ".tlz", ".lzma", ".z",
            ".iso", ".cab", ".jar", ".nupkg", ".001"];

    public static bool IsArchive(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>The folder beside an archive that its contents go into: "C:\a\backup.tar.gz" gives "C:\a\backup".</summary>
    /// <param name="look">False leaves the disk alone, which may take long on a server. The name can then belong to an existing file.</param>
    public static string FolderFor(string archive, bool look = true)
    {
        var name = Path.GetFileNameWithoutExtension(SplitFiles.WithoutNumber(archive));
        if (name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.Length == 0) name = T("Archive");
        // Without an extension to remove, the folder would have the same name as the archive itself.
        return SafePath.MakeUnique(Path.Combine(Path.GetDirectoryName(archive)!, name), path => look && File.Exists(path));
    }

    /// <summary>A different folder for each archive, also for "a.zip" and "a.7z". The keys are the archives.</summary>
    /// <param name="inside">The folder to put them in; null for the one that each archive is in.</param>
    public static Dictionary<string, string> FoldersFor(IEnumerable<string> archives, string? inside = null)
    {
        var folders = new Dictionary<string, string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var archive in archives)
        {
            var folder = FolderFor(archive);
            if (inside is not null) folder = Path.Combine(inside, Path.GetFileName(folder));
            folders[archive] = SafePath.MakeUnique(folder, used.Contains);
            used.Add(folders[archive]);
        }
        return folders;
    }

    /// <summary>A zip beside the files, named after the only one of them or else after the folder they are in.</summary>
    /// <param name="look">False leaves the disk alone, and takes a folder for a file.</param>
    public static string ZipFor(IReadOnlyList<string> files, string extension = PackItExtension, bool look = true)
    {
        var first = Path.TrimEndingDirectorySeparator(files[0]);
        // A whole drive has no folder around it.
        var parent = Path.GetDirectoryName(first) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var name = files.Count > 1 ? Path.GetFileName(parent)
            : Path.GetFileNameWithoutExtension(first) is { Length: > 0 } stem && !(look && Directory.Exists(first)) ? stem
            : Path.GetFileName(first);
        return Path.Combine(parent, (name.Length == 0 ? T("Archive") : name) + extension);
    }

    /// <summary>Adds the extension to a typed name that lacks one, also after a date or version as in "Backup 2026.12.31".</summary>
    public static string WithZipExtension(string path, string extension = PackItExtension)
    {
        path = WithoutEnd(path);
        return Path.GetFileName(path).Length == 0 || NewExtensionOf(path) is not null || Path.GetExtension(path).ToLowerInvariant() is ".jar" or ".nupkg"
            ? path : path + extension;
    }

    /// <summary>Which of the <see cref="NewExtensions"/> a name has, or null. The short ".tgz" counts as ".tar.gz".</summary>
    public static string? NewExtensionOf(string path)
    {
        path = WithoutEnd(path);
        return path.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ? TarGzExtension
            : NewExtensions.FirstOrDefault(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Turns "a.zip" into "a.packit", "a.7z" and so on. The result always has the extension, also for "a.jar.packit".</summary>
    public static string ChangeZipExtension(string path, string extension)
    {
        path = WithoutEnd(path);
        if (Path.GetFileName(path).Length == 0) return path;
        if (NewExtensionOf(path) is { } old) path = WithoutEnd(path[..^(path.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ? 4 : old.Length)]);
        return path + extension;
    }

    /// <summary>Removes the dots and spaces at the end of a name, which Windows ignores.</summary>
    public static string WithoutEnd(string path) => path.TrimEnd('.', ' ');

    /// <summary>The same, for adding without asking first. The zip may exist already, but is never one of the files themselves.</summary>
    public static string ZipToAddTo(IReadOnlyList<string> files, string extension = PackItExtension, bool look = true) => SafePath.MakeUnique(ZipFor(files, extension, look),
        path => (look && Directory.Exists(path)) || files.Contains(path, StringComparer.OrdinalIgnoreCase));
}
