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
        var result = Repair(gzip, tar, isPacked: true, tracker);
        tar.Position = 0;
        using var packed = new ParallelGzipStream(output, ZipLevel.Normal, tracker);
        tar.CopyTo(packed);
        packed.Complete();
        return result;
    }

    public static RepairResult Repair(ArchiveFile file, Stream output, ProgressTracker tracker)
    {
        using var tar = new TrackedReadStream(file.Open(), tracker);
        return Repair(tar, output, isPacked: false, tracker);
    }

    private static RepairResult Repair(Stream tar, Stream output, bool isPacked, ProgressTracker tracker)
    {
        var scanner = new TarHeader.TarScanner(tar);
        var (saved, lost, buffer) = (0, new List<string>(), new byte[128 * 1024]);
        var (isCut, hasGap, hasNoEnd, isWrong) = (false, false, false, false);
        while (true)
        {
            var (start, name) = (output.Position, "");
            var wasDamaged = false;
            try
            {
                if (scanner.Next() is { } header)
                {
                    name = header.IsGlobal ? "" : SafePath.Normalize(System.Text.Encoding.UTF8.GetString(header.Name));
                    tracker.StartFile(name);
                    output.Write(header.HasLostName ? header.With(null, null) : header.Blocks);
                    if (header.IsGlobal) continue;
                    for (var left = header.Stored; left > 0;)
                    {
                        var read = scanner.Read(buffer.AsSpan(0, (int)Math.Min(left, buffer.Length)));
                        output.Write(buffer, 0, read);
                        left -= read;
                    }
                    output.Write(new byte[(int)(-header.Stored & (TarHeader.BlockSize - 1))]);
                    if (header.HasLostName || (name.Length == 0 && !header.IsDirectory)) hasGap = true;
                    if (!header.IsDirectory && name.Length > 0) saved++;
                    continue;
                }
                hasNoEnd = !scanner.HasEnd;
            }
            catch (Exception ex) when (ex is ArchiveException or InvalidDataException)
            {
                output.SetLength(start);
                if (name.Length > 0) lost.Add(name);
                if (ex is InvalidDataException) // nothing can be read after damage in compressed data
                {
                    isCut = true;
                    break;
                }
                wasDamaged = true;
                if (name.Length == 0) hasGap = true;
            }
            try
            {
                // Also after the end, because a header that is overwritten with zeros looks the same.
                if (scanner.FindNext())
                {
                    if (!wasDamaged) hasGap = true;
                    continue;
                }
                if (wasDamaged) isCut = true;
                else if (scanner.HasPassedData) hasGap = true;
            }
            catch (Exception ex) when (ex is ArchiveException or InvalidDataException)
            {
                if (wasDamaged) isCut = true;
                else isWrong = true;
            }
            break;
        }
        List<string> warnings = [];
        if (isCut) warnings.Add(TarContents.EndsTooEarly);
        if (isCut && isPacked) warnings.Add(T("One of the saved files may be damaged, but this type of archive does not tell which.")); // it is often unpacked wrongly for a while before that is noticed
        if (hasGap && !isCut) warnings.Add(T("A part of this archive is damaged so badly that the names in it cannot be read. Files may be missing, and a saved file beside that part may be damaged."));
        if (hasNoEnd) warnings.Add(TarContents.HasNoEnd);
        if (isWrong) warnings.Add(T("At least one of the saved files is damaged, but this type of archive does not tell which."));
        output.Write(new byte[2 * TarHeader.BlockSize]);
        return new RepairResult(saved, lost, warnings.Count == 0 ? null : string.Join(' ', warnings));
    }
}
