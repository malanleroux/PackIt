using System.Buffers.Binary;
using PackIt.Core;

namespace PackIt.Tests;

/// <summary>Archives in several files.</summary>
public sealed class SplitTests : ArchiveTests
{
    private string[] Files(string pattern) => [.. Directory.GetFiles(_root, pattern).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData("a.7z", "secret")]
    [InlineData("a.packit", "secret")]
    [InlineData("a.zip", null)]
    [InlineData("a.tar.gz", null)]
    public void Made_read_and_checked(string name, string? password)
    {
        const int size = 100_000;
        ZipBuilder.Create(At(name), [_data], new ZipOptions(Password: password, PartSize: size));
        var parts = Files(name + ".*");
        Assert.Equal(Enumerable.Range(1, 8).Select(i => $"{name}.{i:D3}"), parts);
        Assert.All(parts[..^1], p => Assert.Equal(size, new FileInfo(At(p)).Length));
        Assert.Equal([name + ".001", .. parts[1..]], Files("*")); // nothing else is left behind
        foreach (var any in new[] { parts[0], parts[3] })
        {
            AssertClean(ArchiveReader.Extract(At(any), At("out"), password, existing: ExistingFilePolicy.Overwrite));
            AssertSameAsData(At("out/data"));
        }
        Assert.False(ArchiveReader.List(At(parts[0]), password).CanModify);
        Assert.Throws<ArchiveException>(() => ZipBuilder.Delete(At(parts[0]), ["data"], password: password));

        File.Delete(At(parts[4]));
        Assert.Contains(parts[4], Assert.Throws<ArchiveException>(() => ArchiveReader.Test(At(parts[0]), password)).Message);
    }

    [SevenZipTheory]
    [InlineData("a.7z")]
    [InlineData("a.zip")]
    [InlineData("a.tar.gz")]
    public void SevenZip_reads_ours(string name)
    {
        ZipBuilder.Create(At(name), [_data], new ZipOptions(PartSize: 123_456));
        SevenZipOk("t", name + ".001");
    }

    [SevenZipTheory]
    [InlineData("a.7z", "-t7z")]
    [InlineData("a.zip", "-tzip")]
    public void We_read_those_of_SevenZip(string name, string type)
    {
        SevenZipOk("a", type, "-v90k", "-psecret", name, "data");
        AssertClean(ArchiveReader.Extract(At(name + ".001"), At("out"), "secret"));
        AssertSameAsData(At("out/data"), name == "a.zip" ? Clock.SevenZipWrote : Clock.Same);
    }

    [Fact]
    public void An_older_one_is_replaced_with_all_its_parts()
    {
        ZipBuilder.Create(At("a.7z"), [_data], new ZipOptions(PartSize: 50_000));
        var before = Files("a.7z.*");
        ZipBuilder.Create(At("a.7z"), [_data], new ZipOptions(PartSize: 300_000));
        Assert.Equal(["a.7z.001", "a.7z.002", "a.7z.003"], Files("*"));
        AssertClean(ArchiveReader.Test(At("a.7z.001")));
        Assert.True(before.Length > 3);

        // If one of them is in use, everything stays as it was.
        var old = Files("*").Select(f => File.ReadAllBytes(At(f))).ToArray();
        using (File.Open(At("a.7z.003"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<IOException>(() => ZipBuilder.Create(At("a.7z"), [_data], new ZipOptions(PartSize: 200_000)));
        Assert.Equal(old, Files("*").Select(f => File.ReadAllBytes(At(f))));

        // A file that is not one of its parts is never taken for one.
        File.WriteAllText(At("a.7z.009"), "mine");
        Assert.Contains("a.7z.009", Assert.Throws<ArchiveException>(() => ZipBuilder.Create(At("a.7z"), [_data], new ZipOptions(PartSize: 200_000))).Message);
        Assert.Equal("mine", File.ReadAllText(At("a.7z.009")));
    }

    [Fact]
    public void Too_many_parts_are_refused()
    {
        Assert.Contains("999", Assert.Throws<ArchiveException>(() => ZipBuilder.Create(At("a.zip"), [_data], new ZipOptions(PartSize: 500))).Message);
        Assert.Empty(Files("*"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("secret")]
    public void A_zip_as_WinZip_cuts_it(string? password)
    {
        ZipBuilder.Create(At("whole.zip"), [_data], new ZipOptions(Password: password));
        CutAsWinZip(File.ReadAllBytes(At("whole.zip")), 200_000);
        Assert.Equal(["cut.z01", "cut.z02", "cut.z03", "cut.zip"], Files("cut.*"));
        foreach (var part in new[] { "cut.zip", "cut.z02" })
        {
            AssertClean(ArchiveReader.Extract(At(part), At("out"), password, existing: ExistingFilePolicy.Overwrite));
            AssertSameAsData(At("out/data"));
        }
        File.Delete(At("cut.z03"));
        Assert.Contains("cut.z03", Assert.Throws<ArchiveException>(() => ArchiveReader.List(At("cut.zip"), password)).Message);
    }

    /// <summary>Cuts a zip and gives each entry the number of its file, and its place there.</summary>
    private void CutAsWinZip(byte[] zip, int size)
    {
        zip = [0x50, 0x4B, 7, 8, .. zip]; // these four bytes come before a split one
        var end = zip.Length - 22;
        int start = BinaryPrimitives.ReadInt32LittleEndian(zip.AsSpan(end + 16)) + 4, count = BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(end + 10));
        for (var (at, i) = (start, 0); i < count; i++)
        {
            var place = BinaryPrimitives.ReadInt32LittleEndian(zip.AsSpan(at + 42)) + 4;
            BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(at + 34), (ushort)(place / size));
            BinaryPrimitives.WriteInt32LittleEndian(zip.AsSpan(at + 42), place % size);
            at += 46 + BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(at + 28)) + BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(at + 30)) + BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(at + 32));
        }
        BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(end + 4), (ushort)(end / size));
        BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(end + 6), (ushort)(start / size));
        BinaryPrimitives.WriteInt32LittleEndian(zip.AsSpan(end + 16), start % size);
        var parts = zip.Chunk(size).ToArray();
        for (var i = 0; i < parts.Length; i++) File.WriteAllBytes(At(i == parts.Length - 1 ? "cut.zip" : $"cut.z{i + 1:D2}"), parts[i]);
    }

    [Theory]
    [InlineData(@"C:\x\a.7z.001", @"C:\x\a")]
    [InlineData(@"C:\x\a.tar.gz.001", @"C:\x\a")]
    [InlineData(@"C:\x\a.part01.rar", @"C:\x\a")]
    public void The_folder_is_named_after_the_whole(string archive, string expected) => Assert.Equal(expected, ArchiveNames.FolderFor(archive, look: false));
}
