using System.Text;

namespace PackIt.Core;

/// <summary>
/// Changes a tar. It has no list of its files, so all of it is read and written again. What does not change is copied as it is, with the
/// owners, permissions and links that matter on Linux and macOS.
/// </summary>
internal static class TarEditor
{
    /// <param name="tar">The old one, without the compression.</param>
    public static void Edit(Stream tar, Changes changes, Stream output, ProgressTracker tracker)
    {
        var scanner = new TarHeader.TarScanner(tar);
        var buffer = new byte[128 * 1024];
        // By the names as they are in the archive. Different ones can look the same in PackIt, if they are not in UTF-8.
        var gone = new HashSet<string>(StringComparer.Ordinal);
        var renamed = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        while (scanner.Next() is { } header)
        {
            if (header.ReplacesForAll) throw CannotChange();
            if (header.HasLostName) throw Damaged.Archive();
            if (header.IsGlobal)
            {
                output.Write(header.Blocks);
                continue;
            }
            var path = PathOf(header.Name);
            tracker.StartFile(path);
            var wanted = path.Length == 0 ? path : changes.NewPath(path); // such as "./", the folder that everything is in
            var raw = Raw(header.Name);
            // The user chose one of them, but there is no telling which. In a folder that goes as a whole it does not matter.
            if (wanted != path && !seen.TryAdd(path, raw) && seen[path] != raw && !(wanted is null ? changes.GoesWithFolder(path) : KeepsName(path, wanted)))
                throw CannotChange();
            if (wanted is null)
            {
                gone.Add(raw);
                continue;
            }
            byte[]? link = null;
            if (header.IsHardLink)
            {
                // Another name for a file that comes before it. The data is only there once.
                var target = Raw(header.Link);
                if (gone.Contains(target)) throw new ArchiveException(T($"{path} is a link to {PathOf(header.Link)}, and would be lost with it. Delete both, or neither."));
                link = renamed.GetValueOrDefault(target);
            }
            var name = wanted == path ? null : NewName(raw, path, wanted);
            if (name is not null) renamed[raw] = name;
            if (name is not null && header.Name is [.., (byte)'/']) name = [.. name, (byte)'/'];
            output.Write(name is null && link is null ? header.Blocks : header.With(name, link));
            for (var left = header.Stored; left > 0;)
            {
                var read = scanner.Read(buffer.AsSpan(0, (int)Math.Min(left, buffer.Length)));
                output.Write(buffer, 0, read);
                left -= read;
            }
            output.Write(new byte[(int)(-header.Stored & (TarHeader.BlockSize - 1))]);
        }
        // The end of the data, where a compressed file has its checksum. Reading it throws if that is wrong.
        for (int read; (read = tar.Read(buffer)) > 0;)
            if (buffer.AsSpan(0, read).ContainsAnyExcept((byte)0)) throw new ArchiveException(T("There is more behind the end of this .tar file, and that would be lost."));
        TarGzWriter.WriteFiles(output, changes.Added, tracker);
    }

    private static ArchiveException CannotChange() => new(T("This .tar file uses a feature that PackIt cannot change. You can extract it and make a new one."));

    /// <summary>The name without what does not matter in it, one character for each byte.</summary>
    private static string Raw(byte[] name) => string.Join('/', Encoding.Latin1.GetString(name).Split('/').Where(p => p is not ("" or "." or "..")));

    private static bool KeepsName(string path, string wanted) => path[(path.LastIndexOf('/') + 1)..] == wanted[(wanted.LastIndexOf('/') + 1)..];

    /// <summary>Only the part of the name that changes is written anew. What PackIt cannot show properly in the rest of it stays as it is.</summary>
    private static byte[] NewName(string raw, string path, string wanted)
    {
        string[] old = raw.Split('/'), shown = path.Split('/'), parts = wanted.Split('/');
        if (old.Length != shown.Length) return Encoding.UTF8.GetBytes(wanted); // it has a backslash, or a drive
        int same = 0, before = 0; // at the end, and at the start
        while (same < shown.Length && same < parts.Length && shown[^(same + 1)] == parts[^(same + 1)]) same++;
        while (before < shown.Length - same && before < parts.Length - same && shown[before] == parts[before]) before++;
        string[] all = [.. old[..before], .. parts[before..^same].Select(p => Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(p))), .. old[^same..]];
        return Encoding.Latin1.GetBytes(string.Join('/', all));
    }

    private static string PathOf(byte[] name) => SafePath.Normalize(Encoding.UTF8.GetString(name));
}
