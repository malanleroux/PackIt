using System.Formats.Tar;
using System.IO.Compression;
using PackIt.Core;

namespace PackIt.Tests;

/// <summary>Adding to, deleting from and renaming in TAR and TAR.GZ archives.</summary>
public sealed class ChangeTarTests : DifficultFiles
{
    private const UnixFileMode Program = (UnixFileMode)0b111_101_101;
    private static readonly string Long = string.Join('/', Enumerable.Repeat("a rather long name of a folder", 6));

    private static string At_(string path) => path.Replace('/', Path.DirectorySeparatorChar);

    /// <summary>What is in a tar, with everything that matters on Linux.</summary>
    private List<TarEntry> Read(string name)
    {
        using Stream file = File.OpenRead(At(name)), data = name.EndsWith("gz") ? new GZipStream(file, CompressionMode.Decompress) : file;
        using var tar = new TarReader(data);
        var entries = new List<TarEntry>();
        while (tar.GetNextEntry(copyData: true) is { } entry) entries.Add(entry);
        return entries;
    }

    private void Make(string name, TarEntryFormat format)
    {
        using Stream file = File.Create(At(name)), data = name.EndsWith("gz") ? new GZipStream(file, CompressionLevel.Fastest) : file;
        using var tar = new TarWriter(data, format);
        Write(TarEntryType.Directory, "data/", null);
        Write(format == TarEntryFormat.V7 ? TarEntryType.V7RegularFile : TarEntryType.RegularFile, "data/run.sh", "#!/bin/sh");
        if (format != TarEntryFormat.V7 && format != TarEntryFormat.Ustar) Write(TarEntryType.RegularFile, $"data/{Long}/deep.txt", "deep");
        Write(TarEntryType.HardLink, "data/same.sh", null, "data/run.sh");
        Write(TarEntryType.SymbolicLink, "data/link", null, "run.sh");

        void Write(TarEntryType type, string path, string? text, string? link = null)
        {
            TarEntry entry = format switch
            {
                TarEntryFormat.V7 => new V7TarEntry(type, path), TarEntryFormat.Ustar => new UstarTarEntry(type, path) { UserName = "anna", GroupName = "staff" },
                TarEntryFormat.Gnu => new GnuTarEntry(type, path) { UserName = "anna" }, _ => new PaxTarEntry(type, path) { UserName = "anna" },
            };
            (entry.Mode, entry.Uid, entry.ModificationTime) = (Program, 1234, TextDate);
            if (link is not null) entry.LinkName = link;
            if (text is not null) entry.DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
            tar.WriteEntry(entry);
        }
    }

    [Theory]
    [InlineData("a.tar", TarEntryFormat.V7)]
    [InlineData("a.tar", TarEntryFormat.Ustar)]
    [InlineData("a.tar", TarEntryFormat.Gnu)]
    [InlineData("a.tar.gz", TarEntryFormat.Pax)]
    [InlineData("a.tgz", TarEntryFormat.Gnu)]
    public void What_matters_on_Linux_stays(string name, TarEntryFormat format)
    {
        Make(name, format);
        var before = Read(name);
        ZipBuilder.Add(At(name), [Path.Combine(_data, "hello.txt")], "data");
        ZipBuilder.Rename(At(name), "data", "other");
        ZipBuilder.Rename(At(name), "other/run.sh", "other/größer.sh");
        var after = Read(name);
        Assert.Equal(before.Count + 1, after.Count);
        for (var i = 0; i < before.Count; i++)
        {
            var (old, now) = (before[i], after[i]);
            Assert.Equal(old.Name.Replace("data", "other").Replace("run.sh", "größer.sh"), now.Name);
            Assert.Equal((old.EntryType, old.Mode, old.Uid, old.ModificationTime), (now.EntryType, now.Mode, now.Uid, now.ModificationTime));
            if (old is PosixTarEntry posix) Assert.Equal(posix.UserName, ((PosixTarEntry)now).UserName);
            Assert.Equal(old.EntryType == TarEntryType.HardLink ? "other/größer.sh" : old.LinkName, now.LinkName);
        }
        Assert.Equal("other/hello.txt", after[^1].Name);
        Assert.Equal(File.ReadAllBytes(Path.Combine(_data, "hello.txt")), ((MemoryStream)after[^1].DataStream!).ToArray());
        if (File.Exists(SevenZip)) SevenZipOk("t", name);
    }

    [Theory]
    [InlineData("a.tar.gz")]
    [InlineData("a.tar")]
    public void All_changes(string name)
    {
        AddFile("large.txt", Text(5 * Megabyte, 2));
        ZipBuilder.Create(At("a.tar.gz"), [_data]);
        if (name == "a.tar") using (var from = new GZipStream(File.OpenRead(At("a.tar.gz")), CompressionMode.Decompress)) using (var to = File.Create(At(name))) from.CopyTo(to);

        ZipBuilder.Delete(At(name), ["data/hello.txt", "data/sub/random.bin"]);
        File.Delete(Path.Combine(_data, "hello.txt"));
        File.Delete(Path.Combine(_data, "sub", "random.bin"));
        AddFile("ünïcödé 日本.txt", Text(700, 3));
        ZipBuilder.Add(At(name), [Path.Combine(_data, "ünïcödé 日本.txt")], "data");
        ZipBuilder.Rename(At(name), "data/sub", "data/" + Long);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_data, At_(Long)))!);
        Directory.Move(Path.Combine(_data, "sub"), Path.Combine(_data, At_(Long)));
        ZipBuilder.MakeFolder(At(name), "data/nothing");
        Directory.CreateDirectory(Path.Combine(_data, "nothing"));

        AssertClean(ArchiveReader.Extract(At(name), At("out")));
        AssertSameAsData(At("out/data"));
        if (File.Exists(SevenZip)) SevenZipOk("t", name);
        ZipBuilder.Delete(At(name), ["data"]);
        Assert.Empty(ArchiveReader.List(At(name)).Items);
    }

    [Fact]
    public void A_link_does_not_lose_its_file()
    {
        Make("a.tar", TarEntryFormat.Pax);
        var before = File.ReadAllBytes(At("a.tar"));
        Assert.Contains("data/same.sh", Assert.Throws<ArchiveException>(() => ZipBuilder.Delete(At("a.tar"), ["data/run.sh"])).Message);
        Assert.Equal(before, File.ReadAllBytes(At("a.tar")));
        ZipBuilder.Delete(At("a.tar"), ["data/run.sh", "data/same.sh"]);
        Assert.Equal(3, Read("a.tar").Count);
    }

    [Fact]
    public void Damage_is_noticed()
    {
        ZipBuilder.Create(At("a.tar.gz"), [_data], new ZipOptions(ZipLevel.Store));
        var bytes = File.ReadAllBytes(At("a.tar.gz"));
        bytes[bytes.Length / 2] ^= 1;
        File.WriteAllBytes(At("a.tar.gz"), bytes);
        Assert.ThrowsAny<ArchiveException>(() => ZipBuilder.Delete(At("a.tar.gz"), ["data/hello.txt"]));
        Assert.Equal(bytes, File.ReadAllBytes(At("a.tar.gz")));
        Assert.Throws<ArgumentException>(() => ZipBuilder.Add(At("a.tar.gz"), [Path.Combine(_data, "hello.txt")], options: new ZipOptions(Password: "x")));
    }
}
