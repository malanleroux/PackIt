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

    [Fact]
    public void A_part_of_it_cannot_go_into_itself()
    {
        ZipBuilder.Create(At("a.7z"), [_data], new ZipOptions(PartSize: 300_000));
        var before = File.ReadAllBytes(At("a.7z.001"));
        Assert.Contains("a.7z.001", Assert.Throws<ArchiveException>(() => ZipBuilder.Create(At("a.7z"), [At("a.7z.001")], new ZipOptions(PartSize: 100_000))).Message);
        Assert.Equal(before, File.ReadAllBytes(At("a.7z.001")));
    }

    [Fact]
    public void Parts_that_cannot_get_their_name_back_are_not_deleted()
    {
        ZipBuilder.Create(At("a.7z"), [_data], new ZipOptions(PartSize: 300_000));
        var before = File.ReadAllBytes(At("a.7z.001"));
        // Another program holds the second part, and then the first one under its temporary name.
        using var second = File.Open(At("a.7z.002"), FileMode.Open, FileAccess.Read, FileShare.Read);
        FileStream? first = null;
        using var stop = new CancellationTokenSource();
        var other = new Thread(() =>
        {
            while (first is null && !stop.IsCancellationRequested)
                try { first = Directory.GetFiles(_root, "*.old0").Select(f => File.Open(f, FileMode.Open, FileAccess.Read, FileShare.Read)).FirstOrDefault(); }
                catch (IOException) { /* not yet */ }
        }) { Priority = ThreadPriority.Highest };
        other.Start();
        var error = Assert.ThrowsAny<Exception>(() => ZipBuilder.Create(At("a.7z"), [_data], new ZipOptions(PartSize: 200_000)));
        stop.Cancel();
        other.Join();
        first?.Dispose();
        var left = Files("*").Single(f => File.ReadAllBytes(At(f)).SequenceEqual(before));
        if (left != "a.7z.001") Assert.Contains(left, error.Message);
    }

    [Fact]
    public void Old_parts_that_are_read_only_go_too()
    {
        ZipBuilder.Create(At("a.7z"), [_data], new ZipOptions(PartSize: 300_000));
        File.SetAttributes(At("a.7z.001"), FileAttributes.ReadOnly);
        ZipBuilder.Create(At("a.7z"), [_data], new ZipOptions(PartSize: 400_000));
        Assert.Equal(["a.7z.001", "a.7z.002"], Files("*"));
    }

    [Fact]
    public void Files_of_an_older_archive_beside_a_zip_are_ignored()
    {
        ZipBuilder.Create(At("whole.zip"), [_data]);
        CutAsWinZip(File.ReadAllBytes(At("whole.zip")), 200_000);
        File.Copy(At("cut.z02"), At("cut.z04"));
        AssertClean(ArchiveReader.Test(At("cut.zip"))); // one too many
        File.Copy(At("whole.zip"), At("cut.zip"), overwrite: true);
        AssertClean(ArchiveReader.Extract(At("cut.zip"), At("out")));
        AssertSameAsData(At("out/data"));
        Assert.True(ArchiveReader.List(At("cut.zip")).CanModify);
    }

    [Fact]
    public void Repair_of_one_in_parts_gives_a_whole_zip() => Assert.Equal("a (repaired).zip", Path.GetFileName(ArchiveRepair.NameFor(At("a.z01"))));
}
