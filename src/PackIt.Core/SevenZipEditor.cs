namespace PackIt.Core;

/// <summary>
/// Changes a .7z file. Data is copied as it is, without unpacking, unless a file is taken out of data that is compressed as one. What is
/// left of that is compressed again.
/// </summary>
internal static class SevenZipEditor
{
    public static void Edit(Stream file, ArchiveSource source, Changes changes, ZipOptions options, string? password, Stream output, ProgressTracker tracker)
    {
        var contents = new SevenZipContents(file, password);
        if (contents.Folders.Any(f => f.IsEncrypted))
        {
            if (password is null) throw new ArchivePasswordException(T("This archive is password protected."));
            // The header was no proof. Files with another password than the rest would be a trap.
            if (!contents.IsHeaderEncrypted && changes.Added.Any(a => !a.IsDirectory)) CheckPassword(source, password);
        }
        else if (!string.IsNullOrEmpty(options.Password)) throw new ArgumentException(T("A .7z file without a password cannot get one afterwards. Make a new archive instead."));
        else password = contents.IsHeaderEncrypted ? password : null;

        // The names are asked for once each, because whoever gives them may be counting.
        var (whole, rest) = (new List<SevenZipFolder>(), new List<SevenZipFile?>());
        List<SevenZipFile> empty = [];
        var unpacked = 0L;
        foreach (var folder in contents.Folders)
        {
            var kept = folder.Files.Select(f => Rename(f.File)).ToList();
            var count = kept.Count(k => k is not null);
            var isWhole = count == kept.Count && count > 0;
            for (var i = 0; i < kept.Count; i++)
            {
                if (isWhole) folder.Files[i] = folder.Files[i] with { File = kept[i]! };
                else if (kept[i] is { } nothing && folder.Files[i].Size == 0)
                {
                    empty.Add(nothing with { HasData = false });
                    kept[i] = null;
                }
                else if (kept[i] is not null) unpacked += folder.Files[i].Size;
                rest.Add(isWhole ? null : kept[i]);
            }
            if (isWhole) whole.Add(folder);
        }
        empty.AddRange(contents.Empty.Select(Rename).OfType<SevenZipFile>());

        tracker.Expect(whole.Sum(f => f.PackedSizes.Sum()) + unpacked + changes.Added.Sum(a => a.Size));
        SevenZipWriter.Write(output, changes.Added, options.Level, password, tracker,
            new SevenZipWriter.Kept(file, whole, empty, take => Unpack(source, contents, rest, take), unpacked, contents.IsHeaderEncrypted));

        SevenZipFile? Rename(SevenZipFile old)
        {
            var path = SafePath.Normalize(old.Name);
            return changes.NewPath(path) is not { } wanted ? null : wanted == path ? old : old with { Name = wanted };
        }
    }

    /// <summary>Hands over the files that have to be compressed again.</summary>
    private static void Unpack(ArchiveSource source, SevenZipContents contents, List<SevenZipFile?> rest, Action<SevenZipFile, long, Stream> take)
    {
        var files = contents.Folders.SelectMany(f => f.Files).ToList();
        var (next, left) = (0, rest.Count(r => r is not null));
        if (left == 0) return;
        source.Visit((item, open) =>
        {
            if (item.IsDirectory || item.Size == 0) return true;
            while (next < files.Count && files[next].Size == 0) next++;
            // The library that unpacks has to see the same files.
            if (next >= files.Count || files[next].Size != item.Size) throw Damaged.Archive();
            var ((_, size, crc), file) = (files[next], rest[next]);
            next++;
            if (file is null) return true;
            try
            {
                using var data = new CheckedStream(open(), crc);
                take(file, size, data);
                data.Check();
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { throw ArchiveSource.Translate(ex, item.IsEncrypted && !contents.IsHeaderEncrypted, "?"); }
            return --left > 0;
        });
        if (left > 0) throw Damaged.Archive();
    }

    private static void CheckPassword(ArchiveSource source, string password) => source.Visit((item, open) =>
    {
        if (!item.IsEncrypted || item.Size == 0) return true;
        try
        {
            using var data = new CheckedStream(open(), item.Crc);
            data.CopyTo(Stream.Null);
            data.Check();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw ArchiveSource.Translate(ex, true, password); }
        return false;
    });

    /// <summary>Compares the checksum of what was read.</summary>
    private sealed class CheckedStream(Stream inner, uint? expected) : ReadOnlyStream
    {
        private readonly ICSharpCode.SharpZipLib.Checksum.Crc32 _crc = new();
        private readonly byte[] _buffer = new byte[64 * 1024];

        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(_buffer, 0, Math.Min(buffer.Length, _buffer.Length));
            _crc.Update(new ArraySegment<byte>(_buffer, 0, read));
            _buffer.AsSpan(0, read).CopyTo(buffer);
            return read;
        }

        public void Check()
        {
            if (expected is { } crc && crc != (uint)_crc.Value) throw Damaged.Checksum();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
