using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using PackIt.Core;

namespace PackIt.Tests;

public sealed class RepairTests : ArchiveTests
{
    private static readonly string[] Names = ["a/one.txt", "a/twö 日本.txt", "b/three.txt", "four.txt"];

    /// <summary>The same letters do not come twice, so that each file can be found in the archive.</summary>
    private static byte[] Contents(int i) => Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 3000).Select(n => $"{i}-{n * 7919 % 1000} ")));

    private void Make(ZipOptions options, string archive = "a.zip")
    {
        for (var i = 0; i < Names.Length; i++)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(At("in"), Names[i]))!);
            File.WriteAllBytes(Path.Combine(At("in"), Names[i]), Contents(i));
        }
        ZipBuilder.Create(At(archive), Directory.GetFileSystemEntries(At("in")), options);
    }

    private RepairResult Repair(string archive = "a.zip")
    {
        var before = File.ReadAllBytes(At(archive));
        Assert.True(ArchiveRepair.IsPossible(At(archive)));
        File.Delete(At("new" + archive[1..]));
        var result = ArchiveRepair.Repair(At(archive), At("new" + archive[1..]));
        Assert.Equal(before, File.ReadAllBytes(At(archive)));
        return result;
    }

    private void AssertHas(string archive, string? password, params int[] files)
    {
        Assert.Equal(files.Select(i => Names[i]).Order(), ArchiveReader.List(At(archive), password).Items.Where(i => !i.IsDirectory).Select(i => i.Path).Order());
        foreach (var i in files) Assert.Equal(Contents(i), ArchiveReader.ReadStart(At(archive), Names[i], int.MaxValue, password));
        AssertClean(ArchiveReader.Test(At(archive), password));
        if (File.Exists(SevenZip)) SevenZipOk("t", archive, "-p" + password);
    }

    private void Damage(string archive, Func<byte[], byte[]> change) => File.WriteAllBytes(At(archive), change(File.ReadAllBytes(At(archive))));

    public static TheoryData<ZipOptions> Kinds =>
    [
        new ZipOptions(), new ZipOptions(ZipLevel.Store), new ZipOptions(Password: "secret"), new ZipOptions(Password: "secret", Encryption: ZipEncryptionMethod.ZipCrypto),
    ];

    [Theory]
    [MemberData(nameof(Kinds))]
    public void The_list_at_the_end_is_lost(ZipOptions options)
    {
        Make(options);
        Damage("a.zip", b => b[..LastIndexOf(b, "PK\x5\x6"u8)]);
        Damage("a.zip", b => b[..(b.Length - 200)]); // and a part of the list
        var result = Repair();
        Assert.Equal(4, result.Saved);
        Assert.Empty(result.Lost);
        Assert.Equal(options.Password is null, result.Warning is null);
        AssertHas("new.zip", options.Password, 0, 1, 2, 3);
    }

    [Theory]
    [InlineData(ZipLevel.Normal, PackMethod.Deflate)]
    [InlineData(ZipLevel.Store, PackMethod.Deflate)]
    [InlineData(ZipLevel.Normal, PackMethod.Zstandard)]
    public void One_file_is_damaged(ZipLevel level, PackMethod method)
    {
        Make(new ZipOptions(level, Method: method));
        Damage("a.zip", b => { b[b.AsSpan().IndexOf("three.txt"u8) + 500] ^= 0x55; return b; });
        Assert.Single(ArchiveReader.Test(At("a.zip")).Errors);
        var result = Repair();
        Assert.Equal(["b/three.txt"], result.Lost);
        Assert.Equal(3, result.Saved);
        if (method == PackMethod.Deflate || File.Exists(SevenZip)) AssertHas("new.zip", null, 0, 1, 3);

        // Without the list, the rest is found as well.
        Damage("a.zip", b => b[..b.AsSpan().IndexOf("PK\x1\x2"u8)]);
        result = Repair();
        Assert.Equal(["b/three.txt"], result.Lost);
        AssertHas("new.zip", null, 0, 1, 3);
    }

    [Fact]
    public void A_download_that_stopped_halfway()
    {
        Make(new ZipOptions(ZipLevel.Store));
        Damage("a.zip", b => b[..(b.Length * 6 / 10)]);
        Assert.Throws<ArchiveException>(() => ArchiveReader.List(At("a.zip")));
        var result = Repair();
        Assert.Equal(2, result.Saved);
        Assert.Single(result.Lost);
        AssertClean(ArchiveReader.Test(At("new.zip")));
    }

    [Fact]
    public void Sizes_that_come_after_the_data()
    {
        // .NET writes zips like that if it cannot go back.
        using (var output = new ForwardOnly(File.Create(At("a.zip"))))
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
            for (var i = 0; i < Names.Length; i++)
                using (var entry = zip.CreateEntry(Names[i]).Open()) entry.Write(Contents(i));
        Damage("a.zip", b => b[..b.AsSpan().IndexOf("PK\x1\x2"u8)]);
        var result = Repair();
        Assert.Empty(result.Lost);
        AssertHas("new.zip", null, 0, 1, 2, 3);
    }

    [Fact]
    public void A_zip_inside_a_zip_stays_one_file()
    {
        Make(new ZipOptions());
        File.Move(At("a.zip"), At("inner.zip"));
        File.WriteAllText(At("other.txt"), "other");
        ZipBuilder.Create(At("a.zip"), [At("inner.zip"), At("other.txt")], new ZipOptions(ZipLevel.Store));
        Damage("a.zip", b => b[..LastIndexOf(b, "PK\x5\x6"u8)]);
        Assert.Equal(2, Repair().Saved);
        Assert.Equal(["inner.zip", "other.txt"], ArchiveReader.List(At("new.zip")).Items.Select(i => i.Path).Order());
        // Also if it is the damaged one.
        Damage("a.zip", b => { b[b.AsSpan().IndexOf("three.txt"u8) + 500] ^= 0x55; return b; });
        var result = Repair();
        Assert.Equal(["inner.zip"], result.Lost);
        Assert.Equal(1, result.Saved);
    }

    [Theory]
    [InlineData("a.tar")]
    [InlineData("a.tar.gz")]
    public void A_tar_that_ends_too_early(string name)
    {
        Make(new ZipOptions(ZipLevel.Store), "a.tar.gz");
        if (name == "a.tar") Unpack();
        Damage(name, b => b[..(b.Length * 6 / 10)]);
        var result = Repair(name);
        Assert.Equal(2, result.Saved);
        Assert.NotNull(result.Warning);
        AssertClean(ArchiveReader.Test(At("new" + name[1..])));
    }

    [Fact]
    public void A_damaged_header_in_a_tar()
    {
        Make(new ZipOptions(), "a.tar.gz");
        Unpack();
        Damage("a.tar", b => { b[LastIndexOf(b, "b/three.txt"u8) + 3] ^= 0x55; return b; });
        Assert.Equal(3, Repair("a.tar").Saved);
        AssertHas("new.tar", null, 0, 1, 3);
    }

    [Fact]
    public void A_wrong_checksum_of_a_tar_gz()
    {
        Make(new ZipOptions(ZipLevel.Store), "a.tar.gz");
        Damage("a.tar.gz", b => { b[b.AsSpan().IndexOf("2-7 "u8)] ^= 1; return b; });
        var result = Repair("a.tar.gz");
        Assert.Equal(4, result.Saved);
        Assert.NotNull(result.Warning);
    }

    [Fact]
    public void Nothing_to_save()
    {
        File.WriteAllText(At("a.zip"), "this is certainly not an archive, just some text");
        Assert.Throws<ArchiveException>(() => Repair());
        Assert.False(File.Exists(At("new.zip")));
        Make(new ZipOptions(), "a.7z");
        Assert.False(ArchiveRepair.IsPossible(At("a.7z")));
        Assert.Equal("a (repaired).tar.gz", Path.GetFileName(ArchiveRepair.NameFor(At("a.tar.gz.001"))));
    }

    private void Unpack()
    {
        using var from = new GZipStream(File.OpenRead(At("a.tar.gz")), CompressionMode.Decompress);
        using var to = File.Create(At("a.tar"));
        from.CopyTo(to);
    }

    private static int LastIndexOf(byte[] data, ReadOnlySpan<byte> what) => data.AsSpan().LastIndexOf(what);

    private sealed class ForwardOnly(Stream inner) : Stream
    {
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override void Flush() => inner.Flush();
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }
}
