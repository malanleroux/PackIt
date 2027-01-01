using System.IO.Compression;
using System.Text;
using PackIt.Core;

namespace PackIt.Tests;

/// <summary>
/// The samples were made by programs of Windows (CAB, ISO) and by Python. All hold "text.txt", and most also "empty.txt",
/// "deep\program.bin" and "deep\er\Größe.txt".
/// </summary>
public sealed class OtherFormatTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("packit-formats-").FullName;

    private static readonly byte[] Text = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(0, 3000).Select(n => $"This is line {n} of {n * n}.\n")));
    private static readonly byte[] Program = [.. Enumerable.Range(0, 100_000)
        .Select(i => (byte)(i % 61 == 0 ? 0xE8 : i < 50_000 ? (long)i * i >> 7 : i * 2654435761 >> 13))];

    public void Dispose() => Others.DeleteFolder(_root);

    private string Sample(string name)
    {
        using var zip = new ZipArchive(typeof(OtherFormatTests).Assembly.GetManifestResourceStream("Formats.zip")!);
        var path = Path.Combine(_root, name);
        zip.GetEntry(name)!.ExtractToFile(path);
        return path;
    }

    private string Extract(string archive)
    {
        var target = Path.Combine(_root, "out");
        var result = ArchiveReader.Extract(archive, target);
        Assert.Empty(result.Errors);
        return target;
    }

    [Theory]
    [InlineData("stored.cab", "CAB"), InlineData("mszip.cab", "CAB"), InlineData("lzx15.cab", "CAB"), InlineData("lzx21.cab", "CAB")]
    [InlineData("udf102.iso", "ISO"), InlineData("udf250.iso", "ISO"), InlineData("joliet.iso", "ISO"), InlineData("linux.iso", "ISO")]
    [InlineData("files.tar.bz2", "TAR"), InlineData("files.tar.xz", "TAR"), InlineData("files.tar.lz", "TAR"), InlineData("files.tar.Z", "TAR")]
    public void Several_files_come_out_the_same(string name, string format)
    {
        var archive = Sample(name);

        var listing = ArchiveReader.List(archive);
        Assert.Equal(format, listing.Format);
        Assert.False(listing.CanModify);
        Assert.All(listing.Items, i => Assert.InRange(i.Modified!.Value.Year, 2026, 2028));
        Assert.Equal(4, ArchiveReader.Test(archive).Processed);

        var files = Extract(archive);
        Assert.Equal(4, Directory.GetFiles(files, "*", SearchOption.AllDirectories).Length);
        Assert.Equal(Text, File.ReadAllBytes(Path.Combine(files, "text.txt")));
        Assert.Equal(Program, File.ReadAllBytes(Path.Combine(files, "deep", "program.bin")));
        Assert.Equal(Text[..5000], File.ReadAllBytes(Path.Combine(files, "deep", "er", "Größe.txt")));
        Assert.Empty(File.ReadAllBytes(Path.Combine(files, "empty.txt")));
    }

    [Theory]
    [InlineData("text.gz", "Grüße.txt", 87427)] // this type can hold a name
    [InlineData("text.txt.bz2", "text.txt", 0), InlineData("text.txt.xz", "text.txt", 0), InlineData("text.txt.lz", "text.txt", 0)] // in two parts, so the size is not known
    [InlineData("text.txt.Z", "text.txt", 0), InlineData("text.txt.lzma", "text.txt", 0)]
    public void One_compressed_file_comes_out_the_same(string name, string inside, long size)
    {
        var archive = Sample(name);

        var item = Assert.Single(ArchiveReader.List(archive).Items);
        Assert.Equal((inside, size, new FileInfo(archive).Length), (item.Path, item.Size, item.CompressedSize));
        Assert.Equal(1, ArchiveReader.Test(archive).Processed);
        Assert.Equal(Text, File.ReadAllBytes(Path.Combine(Extract(archive), inside)));
    }

    [Fact]
    public void Zstandard_files_open_too()
    {
        var file = Path.Combine(_root, "notes.txt.zst");
        using (var packed = File.Create(file))
            foreach (var part in new[] { Text[..1000], Text[1000..] }) // two in one file, as some programs write
                using (var stream = new SharpCompress.Compressors.ZStandard.CompressionStream(packed, leaveOpen: true)) stream.Write(part);

        Assert.Equal("notes.txt", Assert.Single(ArchiveReader.List(file).Items).Path);
        Assert.Equal(Text, File.ReadAllBytes(Path.Combine(Extract(file), "notes.txt")));
    }

    [Fact]
    public void A_gzip_in_two_parts_is_not_cut_short()
    {
        var file = Path.Combine(_root, "log.gz");
        using (var packed = File.Create(file))
            foreach (var part in new[] { Text[..50_000], Text[50_000..] })
                using (var stream = new GZipStream(packed, CompressionMode.Compress, leaveOpen: true)) stream.Write(part);

        Assert.Equal(Text, File.ReadAllBytes(Path.Combine(Extract(file), "log")));

        var data = File.ReadAllBytes(file);
        File.WriteAllBytes(file, [.. data, .. new byte[1000]]); // tapes have zeros at the end
        Assert.Empty(ErrorsOf(file));
        File.WriteAllBytes(file, data[..^5000]);
        Assert.NotEmpty(ErrorsOf(file));
    }

    [Theory]
    [InlineData("stored.cab"), InlineData("mszip.cab"), InlineData("lzx21.cab"), InlineData("text.gz"), InlineData("text.txt.bz2"), InlineData("text.txt.xz")]
    [InlineData("text.txt.lz"), InlineData("files.tar.bz2"), InlineData("files.tar.xz"), InlineData("files.tar.lz")]
    public void Damage_is_found(string name)
    {
        var archive = Sample(name);
        var data = File.ReadAllBytes(archive);
        foreach (var at in new[] { data.Length / 3, data.Length * 3 / 4 })
        {
            data[at] ^= 0x10;
            File.WriteAllBytes(archive, data);
            Assert.NotEmpty(ErrorsOf(archive));
            data[at] ^= 0x10;
        }
        foreach (var missing in new[] { 1, 9, 2000 }) // not completely downloaded
        {
            File.WriteAllBytes(archive, data[..^missing]);
            Assert.NotEmpty(ErrorsOf(archive));
        }
    }

    /// <summary>Whatever is in a file, the only thing that may happen is a message that makes sense.</summary>
    [Theory]
    [InlineData("mszip.cab"), InlineData("lzx15.cab"), InlineData("udf102.iso"), InlineData("udf250.iso"), InlineData("linux.iso"), InlineData("joliet.iso"), InlineData("files.tar.Z"), InlineData("text.txt.lz")]
    public void Wrong_files_do_no_harm(string name)
    {
        var archive = Sample(name);
        var data = File.ReadAllBytes(archive);
        var used = Enumerable.Range(0, data.Length).Where(i => data[i] != 0).ToArray(); // most of a disc image is empty
        var random = new Random(name.Length);
        for (var i = 0; i < 60; i++)
        {
            var wrong = data.ToArray();
            for (var n = 0; n < 4; n++) wrong[used[i % 2 == 0 ? random.Next(used.Length) : random.Next(Math.Min(500, used.Length))]] = (byte)random.Next(256);
            File.WriteAllBytes(archive, wrong);
            Assert.DoesNotContain(ErrorsOf(archive), e => e.Contains("Object reference"));
        }
    }

    private static IReadOnlyList<string> ErrorsOf(string archive)
    {
        try { return ArchiveReader.Test(archive).Errors; }
        catch (ArchiveException ex) { return [ex.Message]; }
    }

    [Theory]
    [InlineData("a.tar.zst", "a"), InlineData("a.tzst", "a"), InlineData("disc.ISO", "disc"), InlineData("driver.cab", "driver"), InlineData("log.txt.Z", "log.txt")]
    public void They_count_as_archives(string name, string folder)
    {
        Assert.True(ArchiveNames.IsArchive(name));
        Assert.Equal(Path.Combine(_root, folder), ArchiveNames.FolderFor(Path.Combine(_root, name)));
    }

    [Fact]
    public void A_cut_tar_Z_is_noticed()
    {
        var archive = Sample("files.tar.Z");
        File.WriteAllBytes(archive, File.ReadAllBytes(archive)[..47_746]);
        Assert.NotEmpty(ErrorsOf(archive));
    }

    [Fact]
    public void A_hostile_disc_does_not_fill_the_memory()
    {
        var archive = Sample("udf102.iso");
        var disc = File.ReadAllBytes(archive);
        var changed = 0;
        const int count = 268, length = 441; // of the partitions, and of the description of the first one
        for (var at = 0; at < disc.Length; at += 2048)
        {
            if (disc[at] != 6 || disc[at + 1] != 0 || disc[at + 212 + 1] != 8) continue; // the description of the disc
            changed++;
            disc.AsSpan(at + count, 4).Fill(0xFF);
            disc[at + length] = 0;
        }
        File.WriteAllBytes(archive, disc);
        Assert.True(changed > 0);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.NotEmpty(ArchiveReader.List(archive).Items); // from the other list on the disc
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 50 << 20);
    }
}
