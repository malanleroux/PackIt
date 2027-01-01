using System.IO.Compression;
using System.Text;
using PackIt.Core;

namespace PackIt.Tests;

/// <summary>Renaming and making folders inside an archive, and reading one file of it.</summary>
public sealed class EditTests : ArchiveTests
{
    private string[] Paths(string archive, string? password = null) =>
        ArchiveReader.List(At(archive), password).Items.Select(i => i.Path + (i.IsDirectory ? "/" : "")).Order(StringComparer.Ordinal).ToArray();

    private void AssertSame(string archive, string path, string original, string? password = null) =>
        Assert.Equal(File.ReadAllBytes(original), ArchiveReader.ReadStart(At(archive), path, int.MaxValue, password));

    private string Pack(string name, ZipOptions? options = null)
    {
        ZipBuilder.Create(At(name), [_data], options);
        return At(name);
    }

    [Theory]
    [InlineData(null, ZipEncryptionMethod.Aes256, PackMethod.Deflate)]
    [InlineData(null, ZipEncryptionMethod.Aes256, PackMethod.Zstandard)]
    [InlineData("secret", ZipEncryptionMethod.Aes256, PackMethod.Deflate)]
    [InlineData("secret", ZipEncryptionMethod.ZipCrypto, PackMethod.Deflate)]
    public void Renaming_a_file_keeps_its_contents(string? password, ZipEncryptionMethod encryption, PackMethod method)
    {
        var zip = Pack("z.zip", new ZipOptions(Password: password, Encryption: encryption, Method: method));
        ZipBuilder.Rename(zip, "data/hello.txt", "data/grüße 日本.txt");
        ZipBuilder.Rename(zip, "data/ünïcödé 日本.txt", "data/sub/plain.txt");
        Assert.Equal(["data/", "data/grüße 日本.txt", "data/sub/", "data/sub/empty folder/", "data/sub/plain.txt", "data/sub/random.bin", "data/sub/zero.bin"], Paths("z.zip", password));
        AssertSame("z.zip", "data/grüße 日本.txt", Path.Combine(_data, "hello.txt"), password);
        AssertSame("z.zip", "data/sub/plain.txt", Path.Combine(_data, "ünïcödé 日本.txt"), password);
        var test = ArchiveReader.Test(zip, password);
        Assert.Empty(test.Errors);
        Assert.Equal(4, test.Processed);
        Assert.Empty(Directory.GetFiles(_root, ".packit-*"));
    }

    [SevenZipFact]
    public void SevenZip_reads_a_zip_with_new_names()
    {
        var zip = Pack("z.zip");
        ZipBuilder.Rename(zip, "data/sub", "data/Ünter");
        ZipBuilder.MakeFolder(zip, "data/новая");
        SevenZipOk("t", zip);
        SevenZipOk("x", zip, "-o" + At("out"));
        Assert.Equal(File.ReadAllBytes(Path.Combine(_data, "sub", "random.bin")), File.ReadAllBytes(At("out/data/Ünter/random.bin")));
        Assert.True(Directory.Exists(At("out/data/новая")));
        Assert.True(Directory.Exists(At("out/data/Ünter/empty folder")));
    }

    [Fact]
    public void Renaming_a_folder_moves_everything_in_it()
    {
        var zip = Pack("z.zip");
        ZipBuilder.Rename(zip, "data/sub", "deep/er");
        Assert.Equal(["data/", "data/hello.txt", "data/ünïcödé 日本.txt", "deep/er/", "deep/er/empty folder/", "deep/er/random.bin", "deep/er/zero.bin"], Paths("z.zip"));
        AssertSame("z.zip", "deep/er/random.bin", Path.Combine(_data, "sub", "random.bin"));
        using var read = ZipFile.OpenRead(zip); // another reader agrees about names and sizes
        Assert.Equal(700_000, read.GetEntry("deep/er/random.bin")!.Length);
    }

    [Fact]
    public void Zip_of_another_program_keeps_everything_but_the_name()
    {
        ForeignZip.Write(At("z.zip"), ["alt\\größe.txt", "b.txt"], withField: true);
        Assert.Equal(["alt/größe.txt", "b.txt"], Paths("z.zip"));
        ZipBuilder.Rename(At("z.zip"), "alt/größe.txt", "neu/länge.txt");
        ZipBuilder.Rename(At("z.zip"), "b.txt", "c.txt");
        Assert.Equal(["c.txt", "neu/länge.txt"], Paths("z.zip"));
        AssertClean(ArchiveReader.Test(At("z.zip")));
        Assert.Equal("alt\\größe.txt", Encoding.UTF8.GetString(ArchiveReader.ReadStart(At("z.zip"), "neu/länge.txt", 100))); // what is in the file
        using (var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(At("z.zip"), ZipSourceCodec()))
            Assert.All([zip[0], zip[1]], entry => Assert.Equal(ForeignZip.Comment, entry.IsUnicodeText ? entry.Comment : Encoding.GetEncoding(437).GetString(Encoding.Latin1.GetBytes(entry.Comment))));
        // The field for the old name is gone, in both headers. The other one is still there.
        var bytes = File.ReadAllBytes(At("z.zip"));
        Assert.Equal(0, CountOf(bytes, [0x75, 0x70]));
        Assert.Equal(4, CountOf(bytes, ForeignZip.UnknownField));

        static ICSharpCode.SharpZipLib.Zip.StringCodec ZipSourceCodec() => ICSharpCode.SharpZipLib.Zip.StringCodec.FromEncoding(Encoding.Latin1);
        static int CountOf(byte[] bytes, byte[] part) => Enumerable.Range(0, bytes.Length - part.Length).Count(i => bytes.AsSpan(i, part.Length).SequenceEqual(part));
    }

    [Theory]
    [InlineData("data/hello.txt", "data/SUB")]
    [InlineData("data/hello.txt", "data/sub/zero.bin")]
    [InlineData("data/hello.txt", "data/sub/zero.bin/x")]
    [InlineData("data/sub", "data/sub/in itself")]
    [InlineData("data/sub", "DATA/hello.TXT")]
    [InlineData("data/missing.txt", "data/new.txt")]
    [InlineData("data/hello.txt", "data/a:b.txt")]
    [InlineData("data/hello.txt", "data/ends with a dot.")]
    [InlineData("data/hello.txt", "../outside.txt")]
    [InlineData("data/hello.txt", "data/con.txt")]
    [InlineData("data/hello.txt", "")]
    public void Impossible_names_are_refused(string path, string newPath)
    {
        var zip = Pack("z.zip");
        var before = File.ReadAllBytes(zip);
        Assert.Throws<ArchiveException>(() => ZipBuilder.Rename(zip, path, newPath));
        Assert.Equal(before, File.ReadAllBytes(zip));
    }

    [Fact]
    public void Only_the_capitals_of_a_name_can_change()
    {
        var zip = Pack("z.zip");
        ZipBuilder.Rename(zip, "data/hello.txt", "data/HELLO.txt");
        ZipBuilder.Rename(zip, "data/sub", "data/Sub");
        Assert.Equal(["data/", "data/HELLO.txt", "data/Sub/", "data/Sub/empty folder/", "data/Sub/random.bin", "data/Sub/zero.bin", "data/ünïcödé 日本.txt"], Paths("z.zip"));
    }

    [Fact]
    public void A_new_folder_is_empty_and_has_a_name_of_its_own()
    {
        var zip = Pack("z.zip");
        ZipBuilder.MakeFolder(zip, "New folder");
        ZipBuilder.MakeFolder(zip, "data/sub/New folder");
        Assert.Contains("New folder/", Paths("z.zip"));
        Assert.Contains("data/sub/New folder/", Paths("z.zip"));
        Assert.Throws<ArchiveException>(() => ZipBuilder.MakeFolder(zip, "new FOLDER"));
        Assert.Throws<ArchiveException>(() => ZipBuilder.MakeFolder(zip, "data"));
        Assert.Throws<ArchiveException>(() => ZipBuilder.MakeFolder(zip, "data/hello.txt/folder"));
        Assert.Empty(ArchiveReader.Test(zip).Errors);
    }

    [Theory]
    [InlineData("a.packit")]
    [InlineData("a.7z")]
    [InlineData("a.tar.gz")]
    public void The_start_of_one_file_can_be_read(string name)
    {
        var archive = Pack(name);
        var start = ArchiveReader.ReadStart(archive, "data/sub/random.bin", 100_000);
        Assert.Equal(File.ReadAllBytes(Path.Combine(_data, "sub", "random.bin"))[..100_000], start);
        AssertSame(name, "data/hello.txt", Path.Combine(_data, "hello.txt"));
        Assert.Empty(ArchiveReader.ReadStart(archive, "data/sub/zero.bin", 10));
        Assert.Throws<ArchiveException>(() => ArchiveReader.ReadStart(archive, "data/missing.txt", 10));
        Assert.Throws<ArchiveException>(() => ArchiveReader.ReadStart(archive, "data/sub", 10));
    }

    [Theory]
    [InlineData("a.packit")]
    [InlineData("a.7z")]
    public void Reading_a_protected_file_needs_the_password(string name)
    {
        var archive = Pack(name, new ZipOptions(Password: "secret"));
        Assert.Throws<ArchivePasswordException>(() => ArchiveReader.ReadStart(archive, "data/hello.txt", 10));
        Assert.Throws<ArchivePasswordException>(() => ArchiveReader.ReadStart(archive, "data/hello.txt", 10, "wrong"));
        Assert.Equal("Hello Pack", Encoding.ASCII.GetString(ArchiveReader.ReadStart(archive, "data/hello.txt", 10, "secret")));
    }

    [Fact]
    public void A_text_keeps_its_values_apart()
    {
        var (name, count) = ("a {b}.txt", 1234);
        Assert.Equal($"{{a {{b}}.txt}} has {count:N0} lines", T($"{{{name}}} has {count:N0} lines"));
        Assert.Equal("100% {plain}", T("100% {plain}"));
    }
}
