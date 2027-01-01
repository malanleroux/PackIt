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
        var gone = new HashSet<string>(StringComparer.Ordinal);
        var renamed = new Dictionary<string, string>(StringComparer.Ordinal);
        while (scanner.Next() is { } header)
        {
            if (header.ReplacesForAll) throw new ArchiveException(T("This .tar file uses a feature that PackIt cannot change. You can extract it and make a new one."));
            if (header.IsGlobal)
            {
                output.Write(header.Blocks);
                continue;
            }
            var path = PathOf(header.Name);
            tracker.StartFile(path);
            var wanted = path.Length == 0 ? path : changes.NewPath(path); // such as "./", the folder that everything is in
            if (wanted is null)
            {
                gone.Add(path);
                continue;
            }
            byte[]? link = null;
            if (header.IsHardLink)
            {
                // Another name for a file that comes before it. The data is only there once.
                var target = PathOf(header.Link);
                if (gone.Contains(target)) throw new ArchiveException(T($"{path} is a link to {target}, and would be lost with it. Delete both, or neither."));
                if (renamed.TryGetValue(target, out var moved) && moved != target) link = Encoding.UTF8.GetBytes(moved);
            }
            var name = wanted == path ? null : Encoding.UTF8.GetBytes(header.Name is [.., (byte)'/'] ? wanted + "/" : wanted);
            output.Write(name is null && link is null ? header.Blocks : header.With(name, link));
            renamed[path] = wanted;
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

    private static string PathOf(byte[] name) => SafePath.Normalize(Encoding.UTF8.GetString(name));
}
