using System.IO.Compression;
using System.Text;
using PackIt.Core;

namespace PackIt.Tests;

/// <summary>TAR files as other programs make them, or as damage leaves them. They are built block by block, because no program here makes them.</summary>
public sealed class TarTests : ArchiveTests
{
    private const char File_ = '0', Hard = '1', Symbolic = '2', LongName = 'L';

    private static readonly byte[] End = new byte[1024];

    /// <param name="size">If the header tells another size than that of the data.</param>
    private static byte[] Entry(string name, string data = "", char type = File_, string link = "", long? size = null)
    {
        var (header, contents) = (new byte[512], Encoding.Latin1.GetBytes(data));
        Encoding.Latin1.GetBytes(name).AsSpan(0, Math.Min(name.Length, 100)).CopyTo(header);
        "0000644\0"u8.CopyTo(header.AsSpan(100));
        Encoding.ASCII.GetBytes(Convert.ToString(size ?? contents.Length, 8).PadLeft(11, '0')).CopyTo(header, 124);
        header[156] = (byte)type;
        Encoding.Latin1.GetBytes(link).CopyTo(header, 157);
        "ustar\000"u8.CopyTo(header.AsSpan(257));
        header.AsSpan(148, 8).Fill((byte)' ');
        Encoding.ASCII.GetBytes(Convert.ToString(header.Sum(b => b), 8).PadLeft(6, '0') + "\0").CopyTo(header, 148);
        return [.. header, .. contents, .. new byte[-contents.Length & 511]];
    }

    private string Make(string name, params byte[][] parts)
    {
        using Stream file = File.Create(At(name)), data = name.EndsWith("gz") ? new GZipStream(file, CompressionLevel.Fastest) : file;
        foreach (var part in parts) data.Write(part);
        return At(name);
    }

    private string Extracted(string archive, string path, ExistingFilePolicy existing = ExistingFilePolicy.Overwrite)
    {
        var folder = Directory.CreateTempSubdirectory("packit-out-").FullName;
        try
        {
            AssertClean(ArchiveReader.Extract(archive, folder, paths: [path], existing: existing));
            return File.ReadAllText(Path.Combine(folder, path));
        }
        finally { Directory.Delete(folder, true); }
    }

    private static string[] Paths(string archive) => [.. ArchiveReader.List(archive).Items.Select(i => i.Path)];

    [Theory]
    [InlineData("a.tar"), InlineData("a.tar.gz")]
    public void What_comes_last_counts(string name)
    {
        var tar = Make(name, Entry("old", "1"), Entry("hard", type: Hard, link: "old"), Entry("soft", type: Symbolic, link: "old"), Entry("twice", type: Symbolic, link: "old"),
            Entry("hard", "new"), Entry("soft", "new"), Entry("other", "2"), Entry("twice", type: Symbolic, link: "other"), Entry("file", "3"), Entry("file", type: Symbolic, link: "old"), End);
        foreach (var policy in new[] { ExistingFilePolicy.Overwrite, ExistingFilePolicy.KeepBoth }) // the second of two files gets another name
        {
            Assert.Equal("new", Extracted(tar, "hard", policy));
            Assert.Equal("new", Extracted(tar, "soft", policy));
            Assert.Equal("2", Extracted(tar, "twice", policy));
        }
        Assert.Equal("1", Extracted(tar, "file"));
        AssertClean(ArchiveReader.Test(tar));
    }

    [Fact]
    public void A_hard_link_is_to_the_file_as_it_was()
    {
        var tar = Make("a.tar", Entry("a", "old"), Entry("same", type: Hard, link: "a"), Entry("soft", type: Symbolic, link: "a"), Entry("a", "new"), Entry("a", type: Hard, link: "a"), End);
        Assert.Equal(("old", "new", "new"), (Extracted(tar, "same"), Extracted(tar, "soft"), Extracted(tar, "a")));
        Assert.Equal(["a", "a", "soft", "same"], Paths(tar).OrderBy(p => p.Length).ThenByDescending(p => p));
    }

    [Theory]
    [InlineData(1), InlineData(4), InlineData(511), InlineData(512), InlineData(513), InlineData(70_000)]
    public void A_hard_link_can_have_the_data_with_it(int size)
    {
        var data = new string('x', size);
        foreach (var name in new[] { "a.tar", "a.tar.gz" })
        {
            var tar = Make(name, Entry("a", "1"), Entry("link", data, Hard, "a"), Entry("lost", data, Hard, "not there"), Entry("z", "last"), End);
            Assert.Equal(["a", "link", "lost", "z"], Paths(tar));
            AssertClean(ArchiveReader.Test(tar));
            Assert.Equal((data, data, "last"), (Extracted(tar, "link"), Extracted(tar, "lost"), Extracted(tar, "z")));
            File.Delete(At("new" + name));
            Assert.Equal(4, ArchiveRepair.Repair(tar, At("new" + name)).Saved);
            Assert.Equal(["a", "link", "lost", "z"], Paths(At("new" + name)));
            ZipBuilder.Rename(tar, "z", "y");
            Assert.Equal("last", Extracted(tar, "y"));
        }
    }

    [Fact]
    public void A_hard_link_can_tell_a_size_without_having_data()
    {
        var tar = Make("a.tar", Entry("a", "1234"), Entry("b", type: Hard, link: "a", size: 4), Entry("c", "5"), Entry("d", type: Hard, link: "a", size: 4), End);
        Assert.Equal(("1234", "5", "1234"), (Extracted(tar, "b"), Extracted(tar, "c"), Extracted(tar, "d")));
        AssertClean(ArchiveReader.Test(tar));
    }

    [Theory]
    [InlineData(0, 512), InlineData(1, 512), InlineData(2, 512), InlineData(2, 4096)]
    public void A_header_that_is_overwritten_with_zeros_is_noticed(int which, int zeros)
    {
        foreach (var name in new[] { "a.tar", "a.tar.gz" })
        {
            byte[][] files = [.. Enumerable.Range(0, 3).Select(i => Entry($"f{i}", new string((char)('a' + i), 20_000)))];
            AssertClean(ArchiveReader.Test(Make(name, [.. files, End])));
            files[which].AsSpan(0, zeros).Clear();
            var tar = Make(name, [.. files, End]);
            Assert.NotEmpty(ArchiveReader.Test(tar).Errors);
            Assert.NotEmpty(ArchiveReader.Extract(tar, At("out")).Errors);
            File.Delete(At("new" + name));
            var result = ArchiveRepair.Repair(tar, At("new" + name));
            Assert.Equal(2, result.Saved);
            Assert.NotNull(result.Warning);
        }
        // The only one there is
        var only = Entry("a", "1");
        only.AsSpan(0, 512).Clear();
        Assert.NotEmpty(ArchiveReader.Test(Make("b.tar", only, End)).Errors);
    }

    [Fact]
    public void Old_programs_may_leave_anything_in_the_last_record()
    {
        var rest = new byte[10240 - 1024 - 1024];
        rest.AsSpan().Fill(0x55);
        var tar = Make("a.tar", Entry("a", "1"), End, rest);
        AssertClean(ArchiveReader.Test(tar));
        Assert.Null(ArchiveRepair.Repair(tar, At("new.tar")).Warning);
        AssertClean(ArchiveReader.Test(Make("empty.tar", new byte[10240])));
    }

    [Theory]
    [InlineData("a.tar"), InlineData("a.tar.gz")]
    public void One_file_can_be_taken_out_if_the_end_is_not_right(string name)
    {
        foreach (var end in new byte[][] { [], [.. End, .. Entry("second", "tar"), .. End] })
        {
            var tar = Make(name, Entry("a", "1"), Entry("b", "2"), end);
            Assert.Equal("1", Extracted(tar, "a"));
            Assert.Equal("2", Extracted(tar, "b"));
            Assert.Single(ArchiveReader.Test(tar).Errors); // but something may be missing
        }
        if (!name.EndsWith("gz")) return;
        // A wrong checksum can be about this file.
        var bytes = File.ReadAllBytes(Make(name, Entry("a", "1"), Entry("b", "2"), End));
        bytes[^8] ^= 1;
        File.WriteAllBytes(At(name), bytes);
        Assert.Single(ArchiveReader.Extract(At(name), At("out"), paths: ["a"]).Errors);
    }

    [Theory]
    [InlineData("a.tar"), InlineData("a.tar.gz")]
    public void A_chosen_folder_that_is_not_complete_is_noticed(string name)
    {
        var hole = Entry("d/b", "2");
        hole.AsSpan(0, 512).Clear();
        foreach (var tar in new[] { Make(name, Entry("d/a", "1"), hole, Entry("d/c", "3"), End), Make("cut." + name, Entry("d/a", "1")) })
        {
            Assert.Single(ArchiveReader.Extract(tar, At("out"), paths: ["d"]).Errors);
            Assert.Equal("1", Extracted(tar, "d/a"));
        }
    }

    [Theory]
    [InlineData(40), InlineData(512), InlineData(900)]
    public void Something_behind_the_end_is_no_damage(int length)
    {
        // Firmware of Samsung has a line with a checksum there.
        var tar = Make("a.tar.md5", Entry("a", "1"), End, new byte[10240 - 1024 - 1024], [.. Enumerable.Repeat((byte)'5', length)]);
        AssertClean(ArchiveReader.Test(tar));
        Assert.Equal("TAR", ArchiveReader.List(tar).Format);
    }

    [Fact]
    public void A_link_to_a_link()
    {
        var tar = Make("a.tar", Entry("a", "old"), Entry("h1", type: Hard, link: "a"), Entry("h2", type: Hard, link: "h1"), Entry("soft", type: Symbolic, link: "h1"), Entry("a", "new"), End);
        Assert.Equal(("old", "old", "old", "new"), (Extracted(tar, "h1"), Extracted(tar, "h2"), Extracted(tar, "soft"), Extracted(tar, "a")));
    }

    [Fact]
    public void A_long_name_of_pax_that_is_lost()
    {
        var name = new string('n', 150) + ".txt";
        var record = $"{name.Length + 10} path={name}\n";
        Assert.Equal([name], Paths(Make("a.tar", Entry("pax", record, 'x'), Entry(name, "1"), End)));
        AssertClean(ArchiveReader.Test(At("a.tar")));
        Assert.Single(ArchiveReader.Test(Make("a.tar", Entry("pax", new string('\0', record.Length), 'x'), Entry(name, "1"), End)).Errors);
    }

    [Fact]
    public void A_long_name_that_is_lost()
    {
        var name = "d/" + new string('n', 120) + ".txt";
        byte[][] Parts(string text) => [Entry("one", "1"), Entry("././@LongLink", text, LongName), Entry(name, "long"), Entry("two", "2"), End];
        Assert.Equal(["one", name, "two"], Paths(Make("a.tar", Parts(name + "\0"))));
        AssertClean(ArchiveReader.Test(At("a.tar")));

        var tar = Make("a.tar", Parts(new string('\0', name.Length + 1)));
        Assert.Equal(["one", name[..100], "two"], Paths(tar));
        Assert.Equal("long", Extracted(tar, name[..100]));
        Assert.Single(ArchiveReader.Test(tar).Errors);
        var result = ArchiveRepair.Repair(tar, At("new.tar"));
        Assert.Equal(3, result.Saved);
        Assert.NotNull(result.Warning);
        Assert.Equal(["one", name[..100], "two"], Paths(At("new.tar")));
        AssertClean(ArchiveReader.Test(At("new.tar")));
    }

    [Fact]
    public void The_first_name_can_start_like_a_zip()
    {
        var tar = Make("a.tar", Entry("PKGBUILD", "1"), Entry("b", "2"), End);
        Assert.Equal("TAR", ArchiveReader.List(tar).Format);
        Assert.Equal("1", Extracted(tar, "PKGBUILD"));
        Assert.Equal(2, ArchiveRepair.Repair(tar, At("new.tar")).Saved);
    }

    [Theory]
    [InlineData(""), InlineData("first"), InlineData("last")]
    public void A_folder_with_names_that_look_the_same_can_be_deleted(string entry)
    {
        var folder = Entry("d/", type: '5');
        var tar = Make("a.tar", entry == "first" ? folder : [], Entry("d/é.txt", "1"), Entry("d/è.txt", "2"), Entry("d/a:b", "3"), Entry("d/a?b", "4"), Entry("k", "5"), entry == "last" ? folder : [], End);
        Assert.Throws<ArchiveException>(() => ZipBuilder.Delete(tar, ["d/a_b"]));
        ZipBuilder.Delete(tar, ["d"]);
        Assert.Equal(["k"], Paths(tar));
    }

    [Fact]
    public void A_new_name_leaves_the_folder_as_it_is()
    {
        var tar = Make("a.tar", Entry("dé/a.txt", "1"), Entry("dé/b.txt", "2"), End);
        ZipBuilder.Rename(tar, "d\uFFFD/a.txt", "d\uFFFD/ö.txt");
        Assert.True(File.ReadAllBytes(tar).AsSpan().IndexOf([.. Encoding.Latin1.GetBytes("dé/"), .. "ö.txt"u8]) > 0);
        Assert.Equal(["d\uFFFD/ö.txt", "d\uFFFD/b.txt"], Paths(tar));
    }
}
