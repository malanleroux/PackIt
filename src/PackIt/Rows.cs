using System.Globalization;
using System.IO.Enumeration;
using PackIt.Core;

namespace PackIt;

/// <summary>A line in the list of the main window: a file or folder in the archive.</summary>
internal sealed record Row(string Path, bool IsFolder, long Size, long Packed, DateTime? Modified, string Method)
{
    public static readonly Row None = new("", false, 0, 0, null, "");

    public string Name => Path[(Path.LastIndexOf('/') + 1)..];

    /// <summary>The folder that it is in. At the top of the archive this is empty.</summary>
    public string Folder => Path[..Math.Max(0, Path.LastIndexOf('/'))];
}

/// <summary>Works out which lines the list shows.</summary>
internal static class Rows
{
    /// <summary>The columns in the order that <see cref="Sort"/> knows them by.</summary>
    public const int Name = 0, Size = 1, Packed = 2, Modified = 3, Type = 4, Method = 5, Folder = 6;

    /// <param name="folder">Where to look: "" for the top, or "a/b/".</param>
    public static IReadOnlyCollection<Row> InFolder(IEnumerable<ArchiveItem> items, string folder)
    {
        var rows = new Dictionary<string, Row>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (!item.Path.StartsWith(folder, StringComparison.Ordinal) || item.Path.Length == folder.Length) continue;
            var slash = item.Path.IndexOf('/', folder.Length);
            if (slash < 0 && !item.IsDirectory)
            {
                rows[item.Path] = File(item);
                continue;
            }
            // Many archives list only files, so folders are worked out from the paths.
            var path = slash < 0 ? item.Path : item.Path[..slash];
            rows[path] = new Row(path, true, 0, 0, slash < 0 ? item.Modified : rows.GetValueOrDefault(path)?.Modified, "");
        }
        return rows.Values;
    }

    /// <summary>
    /// Finds files and folders in the whole archive. Each word has to be in the name; capitals and accents do not matter. A text with
    /// * or ? has to fit the whole name, and one with a slash is looked for in the whole path.
    /// </summary>
    public static IReadOnlyCollection<Row> Matching(IEnumerable<ArchiveItem> items, string text)
    {
        var fits = Filter(text);
        var rows = new Dictionary<string, Row>(StringComparer.Ordinal);
        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            for (var slash = item.Path.IndexOf('/'); slash > 0; slash = item.Path.IndexOf('/', slash + 1)) AddFolder(item.Path[..slash]);
            if (item.IsDirectory)
            {
                AddFolder(item.Path);
                if (rows.TryGetValue(item.Path, out var row)) rows[item.Path] = row with { Modified = item.Modified };
            }
            else if (fits(item.Path)) rows[item.Path] = File(item);
        }
        return rows.Values;

        void AddFolder(string path)
        {
            if (folders.Add(path) && fits(path)) rows[path] = new Row(path, true, 0, 0, null, "");
        }
    }

    private static Func<string, bool> Filter(string text)
    {
        text = text.Trim().Replace('\\', '/');
        Func<string, string> part = text.Contains('/') ? path => path : path => path[(path.LastIndexOf('/') + 1)..];
        if (text.AsSpan().ContainsAny('*', '?')) return path => FileSystemName.MatchesSimpleExpression(text, part(path));
        var (words, compare) = (text.Split(' ', StringSplitOptions.RemoveEmptyEntries), CultureInfo.CurrentCulture.CompareInfo);
        return path => words.All(word => compare.IndexOf(part(path), word, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0);
    }

    private static Row File(ArchiveItem item) => new(item.Path, false, item.Size, item.CompressedSize, item.Modified, item.Method);

    /// <summary>Puts folders first, as File Explorer does.</summary>
    public static List<Row> Sort(IEnumerable<Row> rows, int column, bool descending)
    {
        Comparison<Row> compare = column switch
        {
            Size => (a, b) => a.Size.CompareTo(b.Size),
            Packed => (a, b) => a.Packed.CompareTo(b.Packed),
            Modified => (a, b) => Nullable.Compare(a.Modified, b.Modified),
            Type => (a, b) => string.Compare(Path.GetExtension(a.Name), Path.GetExtension(b.Name), StringComparison.CurrentCultureIgnoreCase),
            Method => (a, b) => string.CompareOrdinal(a.Method, b.Method),
            Folder => (a, b) => string.Compare(a.Folder, b.Folder, StringComparison.CurrentCultureIgnoreCase),
            _ => (_, _) => 0,
        };
        var sorted = rows.ToList();
        sorted.Sort((a, b) =>
        {
            if (a.IsFolder != b.IsFolder) return a.IsFolder ? -1 : 1;
            var order = compare(a, b);
            if (order == 0) order = string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
            if (order == 0) order = string.CompareOrdinal(a.Path, b.Path);
            return descending ? -order : order;
        });
        return sorted;
    }
}
