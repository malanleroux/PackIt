using System.IO.Enumeration;
using PackIt.Core;

namespace PackIt.Cli;

/// <summary>Finds what the user means by names with * and ?. The shells of Windows leave that to the programs.</summary>
internal static class Wildcards
{
    private static readonly char[] Characters = ['*', '?'];

    public static bool IsIn(string name) => name.AsSpan().ContainsAny(Characters);

    /// <summary>The files on disk that someone typed, and folders too unless only archives count.</summary>
    public static List<string> OnDisk(IEnumerable<string> typed, bool onlyFiles) => [.. typed.SelectMany(t => OnDisk(t, onlyFiles)).Distinct(StringComparer.OrdinalIgnoreCase)];

    private static IEnumerable<string> OnDisk(string typed, bool onlyFiles)
    {
        var full = Path.GetFullPath(typed);
        var root = Path.GetPathRoot(full)!.Length; // may hold a question mark, as in \\?\C:\
        if (!IsIn(full[root..]))
        {
            if (!(onlyFiles ? File.Exists(full) : Path.Exists(full))) throw new FileNotFoundException(T($"{full} does not exist."));
            return [full];
        }
        var folder = Path.GetDirectoryName(full)!;
        if (folder.Length > root && IsIn(folder[root..])) throw new UsageException(T($"Use * and ? only in the last part of a path: {typed}"));
        // Hidden files count too, or a backup would miss them without a word.
        var options = new EnumerationOptions { MatchType = MatchType.Win32, AttributesToSkip = 0, IgnoreInaccessible = false };
        var found = new DirectoryInfo(folder).EnumerateFileSystemInfos(Path.GetFileName(full), options)
            .Where(f => f is FileInfo || (!onlyFiles && f.LinkTarget is null)) // links to folders are left out, as they are inside a folder
            .Select(f => f.FullName).Order(StringComparer.OrdinalIgnoreCase).ToList();
        return found.Count > 0 ? found : throw new FileNotFoundException(T($"No file fits {typed}."));
    }

    /// <summary>
    /// The files and folders in an archive that someone typed. Capitals only matter if several names differ in nothing else. The
    /// characters * and ? stand for a part of one name, and ** for any number of folders.
    /// </summary>
    public static List<string> InArchive(IEnumerable<ArchiveItem> items, IEnumerable<string> typed)
    {
        // Many archives have no item for a folder, only for the files in it.
        var all = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
            for (var path = item.Path; path.Length > 0 && all.Add(path); path = path[..Math.Max(0, path.LastIndexOf('/'))]) { }
        var names = all.ToLookup(p => p, StringComparer.OrdinalIgnoreCase);

        var found = new List<string>();
        foreach (var name in typed)
        {
            string[] parts = [.. name.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != ".")];
            var path = string.Join('/', parts);
            string[] fitting = IsIn(path) ? [.. all.Where(p => Fits(parts, p.Split('/')))] : all.Contains(path) ? [path] : [.. names[path]];
            if (fitting.Length == 0) throw new ArchiveException(T($"{name} is not in the archive."));
            found.AddRange(fitting);
        }
        return found;
    }

    private static bool Fits(ReadOnlySpan<string> pattern, ReadOnlySpan<string> path) =>
        pattern.IsEmpty ? path.IsEmpty
        : pattern[0] == "**" ? Fits(pattern[1..], path) || (!path.IsEmpty && Fits(pattern, path[1..]))
        : !path.IsEmpty && FileSystemName.MatchesSimpleExpression(pattern[0], path[0]) && Fits(pattern[1..], path[1..]);
}
