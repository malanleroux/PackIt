using PackIt.Core;

namespace PackIt.Tests;

/// <summary>Adding to, deleting from and renaming in archives that are not zips.</summary>
public sealed class ChangeSevenZipTests : DifficultFiles
{
    /// <summary>Does all sorts of changes, and compares the result with what it should be.</summary>
    private void Change(string name, string? password)
    {
        var archive = At(name);
        Assert.True(ArchiveReader.List(archive, password).CanModify);

        ZipBuilder.Rename(archive, "data/sub", "data/Über", password: password);
        Directory.Move(Path.Combine(_data, "sub"), Path.Combine(_data, "Über"));
        Check("renamed");

        ZipBuilder.Delete(archive, ["data/hello.txt", "data/Über/zero.bin"], password: password);
        File.Delete(Path.Combine(_data, "hello.txt"));
        File.Delete(Path.Combine(_data, "Über", "zero.bin"));
        Check("deleted");

        AddFile("new/first.txt", Text(300_000, 9));
        AddFile("new/empty.txt", []);
        ZipBuilder.Add(archive, [Path.Combine(_data, "new")], "data", password: password);
        Check("added");

        AddFile("ünïcödé 日本.txt", Text(5000, 3)); // takes the place of the old one
        ZipBuilder.Add(archive, [Path.Combine(_data, "ünïcödé 日本.txt")], "data", new ZipOptions(ZipLevel.Maximum), password: password);
        Check("replaced");

        ZipBuilder.MakeFolder(archive, "data/new/nothing", password: password);
        Directory.CreateDirectory(Path.Combine(_data, "new", "nothing"));
        Check("with a new folder");

        void Check(string step)
        {
            var folder = At("out " + step);
            AssertClean(ArchiveReader.Extract(archive, folder, password));
            AssertSameAsData(Path.Combine(folder, "data"));
            if (File.Exists(SevenZip)) SevenZipOk(password is null ? ["t", name] : ["t", "-p" + password, name]);
            Assert.Empty(Directory.GetFiles(_root, ".packit-*"));
        }
    }

    [Theory]
    [InlineData(null, ZipLevel.Normal)]
    [InlineData("sécret", ZipLevel.Normal)]
    [InlineData(null, ZipLevel.Store)]
    public void Our_own(string? password, ZipLevel level)
    {
        ZipBuilder.Create(At("a.7z"), [_data], new ZipOptions(level, password));
        Change("a.7z", password);
        // Somebody without the password must not see any names.
        if (password is not null) Assert.Throws<ArchivePasswordException>(() => ArchiveReader.List(At("a.7z")));
    }

    [SevenZipTheory]
    [InlineData("solid", null)]
    [InlineData("files apart", null, "-ms=off")]
    [InlineData("other methods", null, "-m0=PPMd")]
    [InlineData("program code", null, "-m0=BCJ2", "-m1=LZMA:d23", "-m2=LZMA:d19", "-m3=LZMA:d19", "-mb0:1", "-mb0s1:2", "-mb0s2:3")]
    [InlineData("all times", null, "-mtc=on", "-mta=on")]
    [InlineData("no compression of names", null, "-mhc=off")]
    [InlineData("password", "secret")]
    [InlineData("hidden names", "secret", "-mhe=on")]
    public void Those_of_SevenZip(string _, string? password, params string[] options)
    {
        SevenZipOk(["a", "a.7z", "data", .. options, .. password is null ? Array.Empty<string>() : ["-p" + password]]);
        Change("a.7z", password);
    }

    [Fact]
    public void Large_files_and_many_small_ones()
    {
        AddDifficultFiles();
        ZipBuilder.Create(At("a.7z"), [_data], new ZipOptions(ZipLevel.Fast));
        ZipBuilder.Delete(At("a.7z"), ["data/many/file 7.cs", "data/many/0", "data/sizes/text 1.txt"]);
        Directory.Delete(Path.Combine(_data, "many", "0"), true);
        File.Delete(Path.Combine(_data, "sizes", "text 1.txt"));
        AssertClean(ArchiveReader.Extract(At("a.7z"), At("out")));
        AssertSameAsData(At("out/data"));
    }

    [Fact]
    public void Packed_data_is_not_packed_again()
    {
        AddFile("large.bin", Text(20 * Megabyte, 1));
        ZipBuilder.Create(At("a.7z"), [_data], new ZipOptions(ZipLevel.Fast));
        var before = File.ReadAllBytes(At("a.7z"));
        ZipBuilder.Rename(At("a.7z"), "data/large.bin", "data/other.bin");
        Assert.Equal(before.AsSpan(32, before.Length * 9 / 10), File.ReadAllBytes(At("a.7z")).AsSpan(32, before.Length * 9 / 10));
    }

    [SevenZipFact]
    public void A_wrong_password_changes_nothing()
    {
        SevenZipOk("a", "a.7z", "data", "-psecret");
        ZipBuilder.Create(At("open.7z"), [_data]);
        string[] archives = [At("a.7z"), At("open.7z")];
        var before = archives.Select(File.ReadAllBytes).ToArray();
        AddFile("new.txt", Text(100, 1));
        string[] added = [Path.Combine(_data, "new.txt")];
        Assert.Throws<ArchivePasswordException>(() => ZipBuilder.Add(archives[0], added));
        Assert.Throws<ArchivePasswordException>(() => ZipBuilder.Add(archives[0], added, password: "wrong"));
        Assert.Throws<ArchivePasswordException>(() => ZipBuilder.Delete(archives[0], ["data/hello.txt"], password: "wrong"));
        Assert.Throws<ArgumentException>(() => ZipBuilder.Add(archives[1], added, options: new ZipOptions(Password: "late")));
        Assert.Equal(before, archives.Select(File.ReadAllBytes));
    }

    [Fact]
    public void Deleting_everything_leaves_an_empty_archive()
    {
        ZipBuilder.Create(At("a.7z"), [_data]);
        ZipBuilder.Delete(At("a.7z"), ["data"]);
        Assert.Empty(ArchiveReader.List(At("a.7z")).Items);
        ZipBuilder.Add(At("a.7z"), [_data]);
        AssertClean(ArchiveReader.Extract(At("a.7z"), At("out")));
        AssertSameAsData(At("out/data"));
    }

    [Fact]
    public void Damaged_data_is_not_made_to_look_right()
    {
        ZipBuilder.Create(At("a.7z"), [_data], new ZipOptions(ZipLevel.Store));
        var bytes = File.ReadAllBytes(At("a.7z"));
        bytes[bytes.Length / 2] ^= 1;
        File.WriteAllBytes(At("a.7z"), bytes);
        Assert.ThrowsAny<ArchiveException>(() => ZipBuilder.Delete(At("a.7z"), ["data/hello.txt"]));
        Assert.Equal(bytes, File.ReadAllBytes(At("a.7z")));
    }
}
