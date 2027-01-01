using System.Text;

namespace PackIt.Core;

/// <summary>A tar that is not compressed.</summary>
internal sealed class TarSource : ArchiveSource
{
    private readonly ArchiveFile _file;
    private readonly TarContents _contents;

    public static ArchiveSource? TryOpen(ArchiveFile file, string? password, CancellationToken token)
    {
        var start = file.Start(TarHeader.BlockSize);
        if (start.Length < TarHeader.BlockSize) return null;
        // A tar without files has nothing but zeros. So do the first blocks of some other types.
        var isTar = TarHeader.IsHeader(start) || (TarHeader.IsEmpty(start) && Path.GetExtension(SplitFiles.WithoutNumber(file.Path)).Equals(".tar", StringComparison.OrdinalIgnoreCase));
        return isTar ? new TarSource(file, token) : null;
    }

    private TarSource(ArchiveFile file, CancellationToken token) => (_file, _contents) = (file, new TarContents(() => file.Open(token), "", isPacked: false));

    public override string Format => "TAR";
    public override bool CanModify => !_file.IsSplit;
    public override bool IsCheckedAtEnd => true;
    public override void CheckEnd(bool isWhole) => _contents.CheckEnd(isWhole);
    public override void VisitList(Func<ArchiveItem, bool> visitor) => _contents.VisitList(visitor);
    public override void Visit(Func<ArchiveItem, Func<Stream>, bool> visitor) => _contents.Visit(visitor);

    public override void Edit(Changes changes, ZipOptions options, string target, ProgressTracker tracker)
    {
        ThrowIfPassword(options);
        using var file = _file.Open();
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 128 * 1024);
        tracker.Expect(file.Length + changes.Added.Sum(a => a.Size));
        TarEditor.Edit(new TrackedReadStream(file, tracker), changes, output, tracker);
    }

    public override void Dispose() => _contents.Dispose();
}

/// <summary>
/// The files in a tar. It has no list of them, so it is read from front to back. Damage ends that, and the files before it can still be
/// used.
/// </summary>
/// <param name="open">Opens the tar at its start, without the compression.</param>
/// <param name="method">How it is compressed, for showing.</param>
/// <param name="isPacked">Whether it is compressed. Then there is a checksum.</param>
internal sealed class TarContents(Func<Stream> open, string method, bool isPacked) : IDisposable
{
    private sealed record Link(ArchiveItem Item, int Number, string Target, string Shown, (int Number, long Size)? File);

    private Stream? _tar;
    private TarHeader.TarScanner? _scanner;
    private Exception? _damage;
    private bool _isAtEnd, _hasLostName;

    public void Visit(Func<ArchiveItem, Func<Stream>, bool> visitor)
    {
        _tar?.Dispose();
        (_tar, _damage, _isAtEnd, _hasLostName) = (open(), null, false, false);
        var scanner = _scanner = new TarHeader.TarScanner(_tar);
        var files = new Dictionary<string, (int Number, long Size)>(StringComparer.Ordinal);
        var last = new Dictionary<string, int>(StringComparer.Ordinal); // where each path is for the last time
        var links = new List<Link>();
        for (var number = 0; ; number++)
        {
            TarHeader? header;
            try { header = scanner.Next(); }
            catch (Exception ex) when (IsDamage(ex)) { _damage = ex; break; }
            if (header is null) break;
            if (header.IsGlobal) continue;
            var path = SafePath.Normalize(Encoding.UTF8.GetString(header.Name));
            _hasLostName |= header.HasLostName || (path.Length == 0 && !header.IsDirectory);
            if (path.Length == 0) continue; // such as "./", the folder that everything is in
            var item = new ArchiveItem(path, header.IsDirectory, header.Size, 0, header.Modified, false, header.IsDirectory ? "" : method, null);
            // A hard link can have the data with it. Then it is as good as a file.
            if (header.Type == '2' || (header.IsHardLink && header.Stored == 0))
            {
                var (target, shown) = (TargetOf(header, path), Encoding.UTF8.GetString(header.Link));
                // A hard link is to the file as it was at this point, even if another one takes its place later.
                (int, long)? file = header.IsHardLink && files.TryGetValue(target, out var there) ? there : null;
                if (file is not null && target == path) continue; // the same file was packed twice
                links.Add(new Link(item with { Size = 0 }, number, target, shown, file));
                last[path] = number;
                if (file is { } same) files[path] = same;
                else files.Remove(path);
                continue;
            }
            last[path] = number;
            // These cannot be made on Windows.
            if (header.Type is '3' or '4' or '6' || header.IsSparse) item = item with { Problem = T("PackIt cannot extract this special kind of file.") };
            else if (!header.IsDirectory) files[path] = (number, header.Size);
            if (!visitor(item, item.Problem is { } problem ? () => throw new ArchiveException(problem) : () => new FileData(this, scanner))) return;
            if (_damage is not null) break;
        }
        _isAtEnd = true;
        links.RemoveAll(l => last[l.Item.Path] > l.Number); // something else took its place
        VisitLinks(visitor, files, links);
    }

    /// <summary>A list that stops halfway would look complete, so here damage is an error.</summary>
    public void VisitList(Func<ArchiveItem, bool> visitor)
    {
        Visit((item, _) => visitor(item));
        if (_damage is not null) throw new ArchiveException(EndsTooEarly, _damage);
    }

    private static bool IsDamage(Exception ex) => ex is not (OperationCanceledException or UnauthorizedAccessException);

    /// <summary>
    /// A link is another name for a file that is in the tar once. Windows can hardly make such links, so each gets a copy of the contents.
    /// For that, the tar is read a second time.
    /// </summary>
    private void VisitLinks(Func<ArchiveItem, Func<Stream>, bool> visitor, Dictionary<string, (int Number, long Size)> files, List<Link> links)
    {
        if (links.Count == 0) return;
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var link in links) targets[link.Item.Path] = link.Target;
        var found = new List<(ArchiveItem Item, int Number)>();
        foreach (var link in links)
        {
            // A link can point to another one, and those could go round in a circle.
            if (link.File is { } known)
            {
                found.Add((link.Item with { Size = known.Size }, known.Number));
                continue;
            }
            var target = link.Target;
            for (var steps = 0; steps < 40 && !files.ContainsKey(target) && targets.TryGetValue(target, out var next); steps++) target = next;
            if (files.TryGetValue(target, out var file)) found.Add((link.Item with { Size = file.Size }, file.Number));
            else
            {
                var problem = T($"This is a link to {link.Shown}, which PackIt cannot make.");
                if (!visitor(link.Item with { Problem = problem }, () => throw new ArchiveException(problem))) return;
            }
        }
        using var copies = new Copies(open);
        foreach (var file in found.GroupBy(f => f.Number).OrderBy(g => g.Key))
            foreach (var (item, number) in file)
                if (!visitor(item, () => copies.Open(number))) return;
    }

    /// <summary>The path in the archive that a link points to, or nothing if that is outside it.</summary>
    private static string TargetOf(TarHeader header, string path)
    {
        var link = Encoding.UTF8.GetString(header.Link);
        if (header.IsHardLink) return SafePath.Normalize(link);
        if (link.StartsWith('/')) return "";
        // This kind is seen from the folder that the link is in.
        var folders = new List<string>(path.Split('/')[..^1]);
        foreach (var part in link.Split('/'))
        {
            if (part is "" or ".") continue;
            if (part != "..") folders.Add(part);
            else if (folders.Count == 0) return "";
            else folders.RemoveAt(folders.Count - 1);
        }
        return SafePath.Normalize(string.Join('/', folders));
    }

    /// <summary>After a visit, throws if it did not get to a proper end.</summary>
    /// <param name="isWhole">Whether everything was wanted, or all of a folder. Otherwise it does not matter if other files are missing.</param>
    public void CheckEnd(bool isWhole)
    {
        if (!_isAtEnd) return;
        if (_damage is not null) throw new ArchiveException(EndsTooEarly, _damage);
        bool isMore;
        try { isMore = _scanner!.FindNext(); } // for a compressed one this also gets to the checksum
        catch (Exception ex) when (IsDamage(ex) && isPacked) { throw new InvalidDataException(ex.Message, ex); }
        if (!isWhole) return;
        // Zeros in the place of a header look like the end.
        if (isMore || _scanner.HasPassedData || _hasLostName) throw Damaged.Archive();
        if (!_scanner.HasEnd) throw new ArchiveException(HasNoEnd);
    }

    public static string EndsTooEarly => T("The archive ends too early or cannot be read any further. Files that came after that are lost, and their names are not known.");

    /// <summary>A few programs leave out the mark.</summary>
    public static string HasNoEnd => T("The mark at the end of this archive is not there, so files may be missing.");

    public void Dispose() => _tar?.Dispose();

    /// <summary>The data of the file that the scanner is at.</summary>
    private sealed class FileData(TarContents? owner, TarHeader.TarScanner scanner) : ReadOnlyStream
    {
        public override int Read(Span<byte> buffer)
        {
            try { return scanner.Read(buffer); }
            catch (Exception ex) when (owner is not null && IsDamage(ex))
            {
                // What comes next cannot be found any more.
                owner._damage ??= ex;
                throw;
            }
        }
    }

    /// <summary>Goes through the tar again, for the contents of links.</summary>
    private sealed class Copies(Func<Stream> open) : IDisposable
    {
        private Stream? _tar;
        private TarHeader.TarScanner? _scanner;
        private FileStream? _copy;
        private int _number = -1;

        /// <param name="number">Not lower than the last time.</param>
        public Stream Open(int number)
        {
            _scanner ??= new TarHeader.TarScanner(_tar = open());
            if (number != _number)
            {
                // More than one link may need it, and it can only be read once.
                _copy?.Dispose();
                _copy = null;
                while (_number < number) { _ = _scanner.Next() ?? throw Damaged.Archive(); _number++; }
                var copy = new FileStream(Path.Combine(Path.GetTempPath(), $"packit-{Guid.NewGuid():N}.tmp"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 128 * 1024, FileOptions.DeleteOnClose);
                try { new FileData(null, _scanner).CopyTo(copy); }
                catch { copy.Dispose(); throw; }
                _copy = copy;
            }
            if (_copy is null) throw Damaged.Archive(); // it failed for the link before this one
            _copy.Position = 0;
            return new PartStream(_copy, _copy.Length);
        }

        public void Dispose()
        {
            _copy?.Dispose();
            _tar?.Dispose();
        }
    }
}
