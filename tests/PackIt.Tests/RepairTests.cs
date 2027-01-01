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

    /// <summary>Ten files in a tar, and where the header of the fourth is.</summary>
    private int MakeTar()
    {
        using (var tar = new TarWriter(File.Create(At("a.tar")), TarEntryFormat.Ustar))
            for (var i = 0; i < 10; i++) tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, $"f{i:D3}.txt") { DataStream = new MemoryStream(Contents(i)) });
        return File.ReadAllBytes(At("a.tar")).AsSpan().IndexOf("f003.txt"u8);
    }

    [Theory]
    [InlineData("one byte", 9), InlineData("zeros", 9), InlineData("more", 9), InlineData("cut", 3), InlineData("no end", 10)]
    public void Damage_in_a_tar_is_never_silent(string kind, int saved)
    {
        var at = MakeTar();
        AssertClean(ArchiveReader.Test(At("a.tar")));
        Assert.Null(Repair("a.tar").Warning);
        Damage("a.tar", b =>
        {
            switch (kind)
            {
                case "one byte": b[at] ^= 1; return b;
                case "zeros": b.AsSpan(at, 512).Clear(); return b;
                case "more": b.AsSpan(at - 2000, 2512).Fill(0xFF); return b;
                case "cut": return b[..at];
                default: return b[..(b.AsSpan().LastIndexOfAnyExcept((byte)0) / 512 * 512 + 512)];
            }
        });
        Assert.Single(Problems());
        var result = Repair("a.tar");
        Assert.Equal(saved, result.Saved);
        Assert.NotNull(result.Warning);
        AssertClean(ArchiveReader.Test(At("new.tar")));

        IReadOnlyList<string> Problems()
        {
            try { return ArchiveReader.Test(At("a.tar")).Errors; }
            catch (ArchiveException ex) { return [ex.Message]; }
        }
    }

    /// <summary>The list at the end has the same facts, so nothing is lost. Whatever counts as saved has to be there afterwards.</summary>
    [Theory]
    [InlineData(""), InlineData("large"), InlineData("large, sizes follow"), InlineData("secret")]
    public void A_damaged_header_in_front_of_a_file(string kind)
    {
        var password = kind == "secret" ? kind : null;
        if (password is null && kind != "")
        {
            Stream file = File.Create(At("a.zip"));
            using var zip = new ICSharpCode.SharpZipLib.Zip.ZipOutputStream(kind == "large" ? file : new ForwardOnly(file)) { UseZip64 = ICSharpCode.SharpZipLib.Zip.UseZip64.On };
            for (var i = 0; i < Names.Length; i++)
            {
                zip.PutNextEntry(new ICSharpCode.SharpZipLib.Zip.ZipEntry(Names[i]) { IsUnicodeText = true });
                zip.Write(Contents(i));
            }
        }
        else Make(new ZipOptions(Password: password));
        var bytes = File.ReadAllBytes(At("a.zip"));
        var start = bytes.AsSpan().IndexOf("b/three.txt"u8) - 30;
        int[] fields = password is null && kind != "" ? [.. Enumerable.Range(4, 22), .. Enumerable.Range(30 + "b/three.txt".Length + 4, 16)] : [.. Enumerable.Range(4, 22)];
        foreach (var i in fields)
        {
            var damaged = bytes.ToArray();
            damaged[start + i] ^= 0x15;
            File.WriteAllBytes(At("a.zip"), damaged);
            var result = Repair();
            var count = 0;
            foreach (var n in Enumerable.Range(0, Names.Length))
                try { if (ArchiveReader.ReadStart(At("new.zip"), Names[n], int.MaxValue, password).AsSpan().SequenceEqual(Contents(n))) count++; }
                catch (ArchiveException) { }
            Assert.True(result.Saved == count, $"byte {i}: {result.Saved} saved, and {count} can be read");
            // A method that does not exist makes it no header at all. Then the file is lost, but not without a word.
            Assert.True(count == 4 || (i is 8 or 9 && result.Lost.Count == 1), $"byte {i}: {count}");
            AssertClean(ArchiveReader.Test(At("new.zip"), password));
        }
    }

    /// <summary>The header before the file is right, so nothing is lost here either.</summary>
    [Theory]
    [InlineData(ZipLevel.Normal), InlineData(ZipLevel.Store)]
    public void One_wrong_bit_in_the_list(ZipLevel level)
    {
        Make(new ZipOptions(level));
        var bytes = File.ReadAllBytes(At("a.zip"));
        var start = LastIndexOf(bytes, "b/three.txt"u8) - 46;
        for (var bit = 6 * 8; bit < 28 * 8; bit++)
        {
            var damaged = bytes.ToArray();
            damaged[start + bit / 8] ^= (byte)(1 << bit % 8);
            File.WriteAllBytes(At("a.zip"), damaged);
            var result = Repair();
            Assert.True((result.Saved, result.Lost.Count, result.Warning) == (4, 0, null), $"bit {bit}: {result}");
            AssertClean(ArchiveReader.Test(At("new.zip")));
            Assert.Equal(Contents(2), ArchiveReader.ReadStart(At("new.zip"), Names[2], int.MaxValue));
            if (bit % 8 == 1 && File.Exists(SevenZip)) SevenZipOk("t", "new.zip");
        }
    }

    [Theory]
    [InlineData("Deflate64"), InlineData("LZMA")]
    public void A_method_that_cannot_be_checked_gives_a_warning(string method)
    {
        if (!File.Exists(SevenZip)) return;
        Make(new ZipOptions());
        File.Delete(At("a.zip"));
        SevenZipOk("a", "a.zip", At("in/four.txt"), "-mm=" + method);
        Assert.NotNull(Repair().Warning);
    }

    [Fact]
    public void A_wrong_bit_without_a_list()
    {
        Make(new ZipOptions());
        Damage("a.zip", b =>
        {
            b[6] ^= 1; // encrypted, it says
            b[7] ^= 0x10;
            return b[..b.AsSpan().LastIndexOf("PK\x5\x6"u8)][..^200];
        });
        Assert.Equal(4, Repair().Saved);
        AssertHas("new.zip", null, 0, 1, 2, 3);
    }

    [Fact]
    public void A_wrong_checksum_in_the_list()
    {
        Make(new ZipOptions());
        Damage("a.zip", b => { b[LastIndexOf(b, "b/three.txt"u8) - 46 + 16] ^= 1; return b; });
        Assert.Equal(4, Repair().Saved);
        AssertHas("new.zip", null, 0, 1, 2, 3);
    }

    [Fact]
    public void Damage_that_confuses_the_library_costs_one_file()
    {
        // A table of codes that makes it look outside its own.
        var data = Convert.FromHexString("9D5605A907DBE33A63A0322750A4A3BD8C6EC827CC1FDEEA75CF27DDF84AC5C74127F25BA8C3D267018BE0A0F0A9247266B97CF75452DF7D781B3338B3054218DB6BE629B14715C89B6125403E3DF9CCABB5773ECDCE72EF4774");
        Directory.CreateDirectory(At("in"));
        File.WriteAllBytes(At("in/bad"), data);
        File.WriteAllBytes(At("in/good"), Contents(0));
        ZipBuilder.Create(At("a.zip"), [At("in/bad"), At("in/good")], new ZipOptions(ZipLevel.Store));
        Damage("a.zip", b =>
        {
            b[8] = 8; // as if it is compressed
            b[b.AsSpan().IndexOf("PK\x1\x2"u8) + 10] = 8;
            return b;
        });
        var result = Repair();
        Assert.Equal((1, "bad"), (result.Saved, Assert.Single(result.Lost)));
    }

    [Fact]
    public void A_zip_without_its_list_says_that_more_may_be_lost()
    {
        Make(new ZipOptions());
        Damage("a.zip", b => b[..b.AsSpan().IndexOf("b/three.txt"u8)]); // right after a whole file, and in the header of the next
        var result = Repair();
        Assert.Equal(2, result.Saved);
        Assert.NotNull(result.Warning);
    }
}
