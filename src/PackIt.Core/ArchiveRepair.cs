namespace PackIt.Core;

/// <param name="Saved">How many files are in the new archive.</param>
/// <param name="Lost">What could not be saved.</param>
/// <param name="Warning">Something to know about the files that were saved, if there is anything.</param>
public sealed record RepairResult(int Saved, IReadOnlyList<string> Lost, string? Warning);

/// <summary>Makes a new archive from what is still intact in a damaged one. The damaged one stays as it is.</summary>
public static class ArchiveRepair
{
    /// <summary>Whether this is a type that can be repaired. Files in other types can still be extracted, except for the damaged ones.</summary>
    public static bool IsPossible(string path)
    {
        try { return KindOf(new ArchiveFile(path)) is not null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArchiveException) { return false; }
    }

    /// <summary>A name for the new archive, beside the old one.</summary>
    public static string NameFor(string path)
    {
        path = SplitFiles.WithoutNumber(path);
        var (folder, name) = (Path.GetDirectoryName(path)!, Path.GetFileName(path));
        var extension = ArchiveNames.NewExtensionOf(name) is { } known && name.EndsWith(known, StringComparison.OrdinalIgnoreCase) ? name[^known.Length..] : Path.GetExtension(name);
        return SafePath.MakeUnique(Path.Combine(folder, T($"{name[..^extension.Length]} (repaired)") + extension), Path.Exists);
    }

    private static Func<ArchiveFile, Stream, ProgressTracker, RepairResult>? KindOf(ArchiveFile file)
    {
        var start = file.Start(TarHeader.BlockSize);
        var extension = Path.GetExtension(SplitFiles.WithoutNumber(file.Path)).ToLowerInvariant();
        if (start.Length == TarHeader.BlockSize && TarHeader.IsHeader(start)) return TarRepair.Repair; // also if the first name in it starts with PK
        if (start is [(byte)'P', (byte)'K', ..] || extension is ".zip" or ArchiveNames.PackItExtension or ".jar" or ".nupkg") return ZipRepair.Repair;
        if (start is [0x1F, 0x8B, ..]) return file.Name.Contains(".tar.", StringComparison.OrdinalIgnoreCase) || file.Name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ? TarRepair.RepairGz : null;
        return extension == ".tar" ? TarRepair.Repair : null;
    }

    /// <param name="newPath">Where the new archive comes. Nothing may be there.</param>
    public static RepairResult Repair(string path, string newPath, IProgress<ProgressInfo>? progress = null, CancellationToken token = default)
    {
        var file = new ArchiveFile(path);
        var repair = KindOf(file) ?? throw new ArchiveException(T("PackIt cannot repair this type of archive. You can still extract it: the files that are not damaged come out."));
        var tracker = new ProgressTracker(progress, file.Length, token);
        RepairResult? result = null;
        ZipBuilder.ReplaceSafely(newPath, false, temp =>
        {
            using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 128 * 1024);
            result = repair(file, output, tracker);
            if (result.Saved == 0) throw new ArchiveException(T("Nothing in this archive can be saved."));
            output.Dispose();
            ArchiveReader.CopyZoneIdentifier(path, temp);
        }, tracker);
        return result!;
    }
}
