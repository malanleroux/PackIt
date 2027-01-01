using System.Text.RegularExpressions;

namespace PackIt.Core;

/// <summary>
/// Archives that are cut into several files: "a.7z.001", "a.7z.002" and so on, as 7-Zip and PackIt make them, "a.z01" with "a.zip" last,
/// as WinZip makes them, and "a.part1.rar".
/// </summary>
public static partial class SplitFiles
{
    /// <summary>More would need a fourth digit, and not every program reads that.</summary>
    public const int MostParts = 999;

    /// <summary>Smaller parts are of no use to anyone.</summary>
    public const long SmallestPart = 64 * 1024;

    /// <summary>Turns "20 MB" or "4.5GB" into bytes. As everywhere in Windows, 1 KB is 1024 bytes. Returns null if it is not a size that can be used.</summary>
    public static long? ParseSize(string text)
    {
        var match = Size().Match(text.Trim().Replace(',', '.'));
        if (!match.Success || !double.TryParse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var number)) return null;
        var unit = match.Groups[2].Value.ToUpperInvariant() switch { "K" => 1 << 10, "M" => 1 << 20, "G" => 1 << 30, "T" => 1L << 40, _ => 1 };
        number *= unit;
        return number is >= SmallestPart and < long.MaxValue / 1024 ? (long)number : null;
    }

    [GeneratedRegex(@"^(\d+(?:\.\d+)?)\s*([kmgt]?)b?$", RegexOptions.IgnoreCase)]
    private static partial Regex Size();

    /// <summary>"a.7z" and 1 give "a.7z.001".</summary>
    public static string PartName(string archive, int number) => $"{archive}.{number:D3}";

    /// <summary>Whether this is a part of an archive that was simply cut: ".001", ".002" and so on.</summary>
    public static bool IsPart(string path) => Cut().IsMatch(path);

    /// <summary>Whether <paramref name="path"/> is one of the files that <paramref name="archive"/> is cut into.</summary>
    internal static bool IsPartOf(string path, string archive) => IsPart(path) && WithoutNumber(path).Equals(archive, StringComparison.OrdinalIgnoreCase);

    /// <summary>Removes the number of a part: "a.7z.001" gives "a.7z", "a.z01" gives "a.zip", and "a.part1.rar" gives "a.rar". Other names stay as they are.</summary>
    public static string WithoutNumber(string path) =>
        IsPart(path) ? path[..path.LastIndexOf('.')] : ZipPart().IsMatch(path) ? Path.ChangeExtension(path, ".zip") : RarPart().Replace(path, ".rar");

    /// <summary>The parts of an archive that are there, from the first one. None if the first is missing.</summary>
    internal static List<string> PartsOf(string archive)
    {
        var parts = new List<string>();
        while (PartName(archive, parts.Count + 1) is var next && File.Exists(next)) parts.Add(next);
        return parts;
    }

    /// <summary>A part that is there although one before it is not.</summary>
    internal static string? PartAfterGap(string archive)
    {
        archive = Path.GetFullPath(archive);
        var count = PartsOf(archive).Count;
        return Directory.EnumerateFiles(Path.GetDirectoryName(archive)!, Path.GetFileName(archive) + ".*")
            .FirstOrDefault(f => IsPart(f) && f.Length <= archive.Length + 5 && int.Parse(Path.GetExtension(f)[1..]) > count);
    }

    /// <summary>The files that an archive consists of, in order. Any of the parts will do to find them. The result is null for a whole archive.</summary>
    internal static List<string>? Find(string path)
    {
        if (IsPart(path))
        {
            var archive = WithoutNumber(path);
            var parts = PartsOf(archive);
            return parts.Count == 0 || PartAfterGap(archive) is not null ? throw Missing(PartName(archive, parts.Count + 1)) : parts;
        }
        if (ZipPart().IsMatch(path)) path = Path.ChangeExtension(path, ".zip");
        if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return null;
        var zip = new List<string>();
        while (Path.ChangeExtension(path, $".z{zip.Count + 1:D2}") is var next && File.Exists(next)) zip.Add(next);
        if (!File.Exists(path)) throw Missing(path);
        // Files of an older archive can still be there, beside a zip that is whole or has fewer parts.
        if (zip.Count > 0 && SplitZip.CountFiles(path) is { } count && count <= zip.Count) zip = [.. zip.Take((int)Math.Max(count - 1, 0))];
        return zip.Count == 0 ? null : [.. zip, path];
    }

    /// <summary>The library finds the parts of a RAR archive by itself, but only from the first one.</summary>
    internal static string FirstOfRar(string path)
    {
        if (RarPart().Match(path) is not { Success: true } match || match.Groups[1].Value is var digits && int.Parse(digits) == 1) return path;
        var first = RarPart().Replace(path, $".part{1.ToString(new string('0', digits.Length))}.rar");
        return File.Exists(first) ? first : throw Missing(first);
    }

    internal static ArchiveException Missing(string part) =>
        new(T($"{Path.GetFileName(part)} is missing. All parts of this archive have to be in the same folder."));

    [GeneratedRegex(@"(?<=[^\\/])\.\d{3,4}$")]
    private static partial Regex Cut();

    [GeneratedRegex(@"\.z\d{2,3}$", RegexOptions.IgnoreCase)]
    private static partial Regex ZipPart();

    [GeneratedRegex(@"\.part(\d{1,5})\.rar$", RegexOptions.IgnoreCase)]
    private static partial Regex RarPart();
}

/// <summary>Reads several files as if they were one. One of them is open at a time.</summary>
internal sealed class JoinedStream : ReadOnlyStream
{
    private readonly IReadOnlyList<string> _parts;
    private readonly long[] _starts; // of each part, and then the end of the last one
    private readonly byte[] _more;
    private readonly CancellationToken _token;
    private FileStream? _file;
    private int _open = -1;
    private long _position;

    /// <param name="more">What comes after the last part.</param>
    public JoinedStream(IReadOnlyList<string> parts, byte[] more, CancellationToken token)
    {
        (_parts, _more, _token, _starts) = (parts, more, token, new long[parts.Count + 1]);
        for (var i = 0; i < parts.Count; i++) _starts[i + 1] = _starts[i] + new FileInfo(parts[i]).Length;
    }

    /// <summary>Where a part begins.</summary>
    public long StartOf(int part) => _starts[part];

    public override bool CanSeek => true;
    public override long Length => _starts[^1] + _more.Length;

    public override long Position
    {
        get => _position;
        set => _position = value >= 0 ? value : throw new IOException("Before the start of the file.");
    }

    public override int Read(Span<byte> buffer)
    {
        _token.ThrowIfCancellationRequested();
        if (buffer.Length == 0 || _position >= Length) return 0;
        if (_position >= _starts[^1])
        {
            var rest = _more.AsSpan((int)(_position - _starts[^1]));
            if (rest.Length > buffer.Length) rest = rest[..buffer.Length];
            rest.CopyTo(buffer);
            _position += rest.Length;
            return rest.Length;
        }
        var part = Array.BinarySearch(_starts, _position);
        if (part < 0) part = ~part - 1;
        while (_starts[part + 1] == _position) part++; // an empty one
        if (part != _open)
        {
            _file?.Dispose();
            (_file, _open) = (null, -1);
            _file = new FileStream(_parts[part], FileMode.Open, FileAccess.Read, FileShare.Read);
            _open = part;
        }
        var offset = _position - _starts[part];
        if (_file!.Position != offset) _file.Position = offset;
        var read = _file.Read(buffer[..(int)Math.Min(buffer.Length, _starts[part + 1] - _position)]);
        _position += read;
        return read;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _file?.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>Cuts what is written into files of a certain size. One of them is open at a time.</summary>
internal sealed class SplitStream(string path, long partSize) : Stream
{
    private FileStream? _file;
    private int _open = -1;
    private long _position, _length;

    /// <summary>The files so far.</summary>
    public List<string> Parts { get; } = [];

    public override bool CanRead => false;
    public override bool CanSeek => true;
    public override bool CanWrite => true;
    public override long Length => _length;
    public override long Position { get => _position; set => _position = value; }

    public override void Write(ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            var (part, offset) = ((int)Math.Min(_position / partSize, int.MaxValue), _position % partSize);
            if (part >= SplitFiles.MostParts) throw new ArchiveException(T($"That would give more than {SplitFiles.MostParts} files. Choose a larger size for the parts."));
            if (part != _open) Open(part);
            if (_file!.Position != offset) _file.Position = offset;
            var now = data[..(int)Math.Min(data.Length, partSize - offset)];
            _file.Write(now);
            _position += now.Length;
            _length = Math.Max(_length, _position);
            data = data[now.Length..];
        }
    }

    private void Open(int part)
    {
        _file?.Dispose();
        (_file, _open) = (null, -1);
        var name = SplitFiles.PartName(path, part + 1);
        if (part == Parts.Count) Parts.Add(name);
        _file = new FileStream(name, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 128 * 1024);
        _open = part;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Flush() => _file?.Flush();
    public override long Seek(long offset, SeekOrigin origin) =>
        _position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _position + offset, _ => _length + offset };
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _file?.Dispose();
        base.Dispose(disposing);
    }
}
