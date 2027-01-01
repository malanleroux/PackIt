namespace PackIt.Core;

/// <summary>Saves the files of a damaged tar. Each has a header with a checksum, so those after the damage can be found again.</summary>
internal static class TarRepair
{
    /// <summary>Gzip has a checksum for everything together, so there is no telling which file a wrong one is about.</summary>
    public static RepairResult RepairGz(ArchiveFile file, Stream output, ProgressTracker tracker)
    {
        // What is written has to be taken back if a file turns out to be incomplete, which cannot be done once it is compressed.
        var temp = Path.Combine(Path.GetTempPath(), $"packit-{Guid.NewGuid():N}.tar");
        using var tar = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 128 * 1024, FileOptions.DeleteOnClose);
        using var gzip = new GzipReader(new TrackedReadStream(file.Open(), tracker), () => file.Open());
        var result = Repair(gzip, tar, tracker);
        tar.Position = 0;
        using var packed = new ParallelGzipStream(output, ZipLevel.Normal, tracker);
        tar.CopyTo(packed);
        packed.Complete();
        return result;
    }

    public static RepairResult Repair(ArchiveFile file, Stream output, ProgressTracker tracker)
    {
        using var tar = new TrackedReadStream(file.Open(), tracker);
        return Repair(tar, output, tracker);
    }

    private static RepairResult Repair(Stream tar, Stream output, ProgressTracker tracker)
    {
        var scanner = new TarHeader.TarScanner(tar);
        var (saved, lost, buffer, isCut) = (0, new List<string>(), new byte[128 * 1024], false);
        string? warning = null;
        while (true)
        {
            var (start, name) = (output.Position, "");
            try
            {
                if (scanner.Next() is not { } header) break;
                name = header.IsGlobal ? "" : SafePath.Normalize(System.Text.Encoding.UTF8.GetString(header.Name));
                tracker.StartFile(name);
                output.Write(header.Blocks);
                if (header.IsGlobal) continue;
                for (var left = header.Stored; left > 0;)
                {
                    var read = scanner.Read(buffer.AsSpan(0, (int)Math.Min(left, buffer.Length)));
                    output.Write(buffer, 0, read);
                    left -= read;
                }
                output.Write(new byte[(int)(-header.Stored & (TarHeader.BlockSize - 1))]);
                if (!header.IsDirectory) saved++;
            }
            catch (Exception ex) when (ex is ArchiveException or InvalidDataException)
            {
                output.SetLength(start);
                if (name.Length > 0) lost.Add(name);
                // Nothing can be read after damage in compressed data, or after the end.
                if (ex is not ArchiveException || !scanner.FindNext()) { isCut = true; break; }
            }
        }
        if (isCut) warning = T("The archive ends too early or cannot be read any further. Files that came after that are lost, and their names are not known.");
        else
        {
            try { while (tar.Read(buffer, 0, buffer.Length) > 0) tracker.Check(); }
            catch (Exception ex) when (ex is ArchiveException or InvalidDataException) { warning = T("At least one of the saved files is damaged, but this type of archive does not tell which."); }
        }
        output.Write(new byte[2 * TarHeader.BlockSize]);
        return new RepairResult(saved, lost, warning);
    }
}
