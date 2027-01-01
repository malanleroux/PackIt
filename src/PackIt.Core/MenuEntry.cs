using System.Runtime.InteropServices;

namespace PackIt.Core;

/// <summary>
/// An entry of PackIt's submenu in Explorer's right-click menu. The menu helper shows it. PackIt.exe carries it out, and is
/// started with <paramref name="Command"/> as its first argument.
/// </summary>
public sealed record MenuEntry(string Command, string Text)
{
    public const string Open = "--open", Extract = "--extract", ExtractHere = "--extract-here", ExtractToFolder = "--extract-to-folder",
        Test = "--test", Add = "--add", AddToNamedZip = "--add-to-named-zip", AddToNamedPackIt = "--add-to-named-packit";

    /// <summary>Extracts to the folder that comes before the archives.</summary>
    public const string UnPackIt = "--un-packit";

    /// <summary>The value beside the helper's registration that says where PackIt.exe is.</summary>
    public const string ProgramValue = "Program";

    /// <summary>The value that says which menu the helper is for: the one after dragging, or the normal one if it is missing.</summary>
    public const string DraggingValue = "Dragging";

    /// <param name="look">False goes by the names alone, for files on a server that does not answer.</param>
    public static IReadOnlyList<MenuEntry> For(IReadOnlyList<string> files, bool look = true)
    {
        var entries = new List<MenuEntry>();
        if (files.Count == 0) return entries;
        if (AreArchives(files, look))
        {
            var single = files.Count == 1;
            if (single) entries.Add(new(Open, T("Open archive")));
            entries.Add(new(Extract, T("Extract files...")));
            entries.Add(new(ExtractHere, T("Extract Here")));
            entries.Add(new(ExtractToFolder, single ? T($"Extract to \"{Shorten(Path.GetFileName(ArchiveNames.FolderFor(files[0], look)))}\\\"") : T("Extract each to its own folder")));
            entries.Add(new(Test, single ? T("Test archive") : T("Test archives")));
        }
        entries.Add(new(Add, T("Add to archive...")));
        entries.Add(new(AddToNamedPackIt, T($"Add to \"{Shorten(Path.GetFileName(ArchiveNames.ZipToAddTo(files, look: look)))}\"")));
        entries.Add(new(AddToNamedZip, T($"Add to \"{Shorten(Path.GetFileName(ArchiveNames.ZipToAddTo(files, ".zip", look)))}\"")));
        return entries;
    }

    /// <summary>The entry for files that were dragged to a folder with the right mouse button.</summary>
    public static IReadOnlyList<MenuEntry> ForDragged(IReadOnlyList<string> files, bool look = true) =>
        files.Count > 0 && AreArchives(files, look) ? [new(UnPackIt, "Un-PackIt")] : [];

    private static bool AreArchives(IReadOnlyList<string> files, bool look) => files.All(ArchiveNames.IsArchive) && !(look && Directory.Exists(files[0]));

    // Keeps the start and the end, which is where similar names differ.
    private static string Shorten(string name) => name.Length <= 64 ? name : $"{name[..30]} ... {name[^28..]}";
}

/// <summary>Hands the selected files from the menu helper to PackIt.exe. A command line could hold only a few hundred names.</summary>
public static class FileList
{
    /// <summary>The argument that comes before the path of a list.</summary>
    public const string Argument = "--list";

    private const string Prefix = "PackIt-", Extension = ".list";

    public static string Save(IEnumerable<string> files)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Prefix}{Guid.NewGuid():N}{Extension}");
        // Written as Windows stores names, unconverted, because a name may hold characters that no encoding accepts.
        File.WriteAllBytes(path, MemoryMarshal.AsBytes(string.Join('\0', files).AsSpan()));
        return path;
    }

    /// <summary>Reads a list and deletes it.</summary>
    public static string[] Take(string path)
    {
        var name = Path.GetFileName(path);
        if (!name.StartsWith(Prefix, StringComparison.Ordinal) || !name.EndsWith(Extension, StringComparison.Ordinal))
            throw new ArgumentException($"This is not a list of files made by PackIt: {path}");
        var files = new string(MemoryMarshal.Cast<byte, char>(File.ReadAllBytes(path))).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        File.Delete(path);
        return files;
    }
}
