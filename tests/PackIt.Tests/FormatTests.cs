using System.Diagnostics;
using PackIt.Core;

namespace PackIt.Tests;

/// <summary>Files of all sorts of sizes and contents, for the tests below.</summary>
public abstract class DifficultFiles : ArchiveTests
{
    protected const int Megabyte = 1 << 20;

    /// <summary>Text that repeats itself somewhat, so that all compression methods have something to do.</summary>
    protected static byte[] Text(int length, int seed)
    {
        var random = new Random(seed);
        var words = Enumerable.Range(0, 3000).Select(_ => new string([.. Enumerable.Range(0, random.Next(3, 11)).Select(_ => (char)random.Next('a', 'z'))]) + " ").ToArray();
        var result = new byte[length];
        for (var i = 0; i < length;)
            foreach (var c in words[random.Next(words.Length)].TakeWhile(_ => i < length)) result[i++] = (byte)c;
        return result;
    }

    protected void AddFile(string name, byte[] content)
    {
        var path = Path.Combine(_data, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        File.SetLastWriteTime(path, TextDate);
    }

    /// <summary>Adds sizes around the points where files are cut into parts, and data that changes halfway.</summary>
    protected void AddDifficultFiles()
    {
        foreach (var size in new[] { 1, Megabyte - 1, Megabyte, Megabyte + 1, 2 * Megabyte, 4 * Megabyte, 4 * Megabyte + 1, 9 * Megabyte })
            AddFile($"sizes/text {size}.txt", Text(size, size));
        var random = new byte[3 * Megabyte];
        new Random(5).NextBytes(random);
        AddFile("mixed.bin", [.. Text(Megabyte, 1), .. random, .. new byte[5 * Megabyte], .. random, .. Text(3 * Megabyte, 1)]);
        AddFile("random.jpg", random);
        AddFile("zeros.bin", new byte[6 * Megabyte]);
        for (var i = 0; i < 300; i++) AddFile($"many/{i % 7}/file {i}.cs", Text(i * 40, i));
    }

}

/// <summary>The archives that PackIt makes, checked by 7-Zip too.</summary>
public abstract class CompatibilityTests : DifficultFiles
{
    protected static TheoryData<string, ZipLevel, string?, ZipEncryptionMethod, PackMethod> CasesFor(string type, params ZipLevel[] levels)
    {
        var cases = new TheoryData<string, ZipLevel, string?, ZipEncryptionMethod, PackMethod>();
        foreach (var c in AllCases().Where(c => type == ((string)c[0] is "a.7z" or "a.tar.gz" ? (string)c[0] : c[4].ToString()) && (levels.Length == 0 || levels.Contains((ZipLevel)c[1]))))
            cases.Add((string)c[0], (ZipLevel)c[1], (string?)c[2], (ZipEncryptionMethod)c[3], (PackMethod)c[4]);
        return cases;
    }

    private static TheoryData<string, ZipLevel, string?, ZipEncryptionMethod, PackMethod> AllCases()
    {
        var cases = new TheoryData<string, ZipLevel, string?, ZipEncryptionMethod, PackMethod>();
        foreach (var level in Enum.GetValues<ZipLevel>())
        {
            foreach (var method in Enum.GetValues<PackMethod>())
            {
                cases.Add("a.zip", level, null, ZipEncryptionMethod.Aes256, method);
                cases.Add("a.packit", level, "s3cret & more", ZipEncryptionMethod.Aes256, method);
                cases.Add("a.zip", level, "s3cret & more", ZipEncryptionMethod.ZipCrypto, method);
            }
            cases.Add("a.7z", level, null, ZipEncryptionMethod.Aes256, PackMethod.Deflate);
            cases.Add("a.7z", level, "pässwörd 日本", ZipEncryptionMethod.Aes256, PackMethod.Deflate);
            cases.Add("a.tar.gz", level, null, ZipEncryptionMethod.Aes256, PackMethod.Deflate);
        }
        return cases;
    }

    protected void CheckWithSevenZip(string name, ZipLevel level, string? password, ZipEncryptionMethod encryption, PackMethod method)
    {
        AddDifficultFiles();
        var archive = At(name);
        ZipBuilder.Create(archive, Directory.GetFileSystemEntries(_data), new ZipOptions(level, password, encryption, method));

        AssertClean(ArchiveReader.Extract(archive, At("ours"), password));
        AssertSameAsData(At("ours"));

        string[] key = password is null ? [] : [$"-p{password}"];
        SevenZipOk(["t", archive, .. key]);
        SevenZipOk(["x", archive, "-otheirs", .. key]);
        if (name.EndsWith(".gz")) SevenZipOk("x", At("theirs/a.tar"), "-otar");
        AssertSameAsData(At(name.EndsWith(".gz") ? "tar" : "theirs"), name is "a.zip" or "a.packit" ? Clock.SevenZipRead : Clock.Same);

        if (password is not null) Assert.Throws<ArchivePasswordException>(() => ArchiveReader.Extract(archive, At("no"), "wrong"));
    }

}

// Apart, so that they run at the same time.
public sealed class DeflateCompatibilityTests : CompatibilityTests
{
    public static TheoryData<string, ZipLevel, string?, ZipEncryptionMethod, PackMethod> Cases => CasesFor("Deflate");

    [SevenZipTheory]
    [MemberData(nameof(Cases))]
    public void SevenZip_and_PackIt_read_everything_we_make(string name, ZipLevel level, string? password, ZipEncryptionMethod encryption, PackMethod method) =>
        CheckWithSevenZip(name, level, password, encryption, method);
}

public sealed class ZstandardCompatibilityTests : CompatibilityTests
{
    public static TheoryData<string, ZipLevel, string?, ZipEncryptionMethod, PackMethod> Cases => CasesFor("Zstandard");

    [SevenZipTheory]
    [MemberData(nameof(Cases))]
    public void SevenZip_and_PackIt_read_everything_we_make(string name, ZipLevel level, string? password, ZipEncryptionMethod encryption, PackMethod method) =>
        CheckWithSevenZip(name, level, password, encryption, method);
}

public sealed class SevenZipFastCompatibilityTests : CompatibilityTests
{
    public static TheoryData<string, ZipLevel, string?, ZipEncryptionMethod, PackMethod> Cases => CasesFor("a.7z", ZipLevel.Store, ZipLevel.Fast);

    [SevenZipTheory]
    [MemberData(nameof(Cases))]
    public void SevenZip_and_PackIt_read_everything_we_make(string name, ZipLevel level, string? password, ZipEncryptionMethod encryption, PackMethod method) =>
        CheckWithSevenZip(name, level, password, encryption, method);
}

public sealed class SevenZipNormalCompatibilityTests : CompatibilityTests
{
    public static TheoryData<string, ZipLevel, string?, ZipEncryptionMethod, PackMethod> Cases => CasesFor("a.7z", ZipLevel.Normal);

    [SevenZipTheory]
    [MemberData(nameof(Cases))]
    public void SevenZip_and_PackIt_read_everything_we_make(string name, ZipLevel level, string? password, ZipEncryptionMethod encryption, PackMethod method) =>
        CheckWithSevenZip(name, level, password, encryption, method);
}

public sealed class SevenZipMaximumCompatibilityTests : CompatibilityTests
{
    public static TheoryData<string, ZipLevel, string?, ZipEncryptionMethod, PackMethod> Cases => CasesFor("a.7z", ZipLevel.Maximum);

    [SevenZipTheory]
    [MemberData(nameof(Cases))]
    public void SevenZip_and_PackIt_read_everything_we_make(string name, ZipLevel level, string? password, ZipEncryptionMethod encryption, PackMethod method) =>
        CheckWithSevenZip(name, level, password, encryption, method);
}

public sealed class TarGzCompatibilityTests : CompatibilityTests
{
    public static TheoryData<string, ZipLevel, string?, ZipEncryptionMethod, PackMethod> Cases => CasesFor("a.tar.gz");

    [SevenZipTheory]
    [MemberData(nameof(Cases))]
    public void SevenZip_and_PackIt_read_everything_we_make(string name, ZipLevel level, string? password, ZipEncryptionMethod encryption, PackMethod method) =>
        CheckWithSevenZip(name, level, password, encryption, method);
}


public sealed class FormatTests : DifficultFiles
{
    [Fact]
    public void Windows_tar_reads_our_tar_gz()
    {
        // Windows' tar only knows names that fit the system's code page, whichever program made the archive.
        File.Delete(Path.Combine(_data, "ünïcödé 日本.txt"));
        AddFile("ünïcödé.txt", "unicode"u8.ToArray());
        AddFile($"{new string('l', 90)}/{new string('n', 105)}.txt", Text(1000, 3)); // longer than old tars allow
        ZipBuilder.Create(At("a.tar.gz"), Directory.GetFileSystemEntries(_data));
        Directory.CreateDirectory(At("out"));
        using var tar = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "tar.exe"), ["-xzf", At("a.tar.gz"), "-C", At("out")]))!;
        tar.WaitForExit();
        Assert.Equal(0, tar.ExitCode);
        AssertSameAsData(At("out"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("secret")]
    public void Zstandard_zip_can_be_changed_and_mixed(string? password)
    {
        var options = new ZipOptions(Password: password, Method: PackMethod.Zstandard);
        AddFile("big.txt", Text(5 * Megabyte, 2));
        ZipBuilder.Create(At("a.packit"), Directory.GetFileSystemEntries(_data), options);
        Assert.True(ArchiveReader.List(At("a.packit")).CanModify);
        ZipBuilder.Delete(At("a.packit"), ["hello.txt"]);
        ZipBuilder.Add(At("a.packit"), [Path.Combine(_data, "hello.txt")], "", options with { Method = PackMethod.Deflate });
        AssertClean(ArchiveReader.Extract(At("a.packit"), At("out"), password));
        AssertSameAsData(At("out"));
        Assert.Contains(ArchiveReader.List(At("a.packit")).Items, i => i.Method.StartsWith("Zstandard"));
    }

    [Theory]
    [InlineData("a.zip", PackMethod.Deflate, "secret")]
    [InlineData("a.zip", PackMethod.Zstandard, null)]
    [InlineData("a.zip", PackMethod.Zstandard, "secret")]
    [InlineData("a.7z", PackMethod.Deflate, null)]
    [InlineData("a.7z", PackMethod.Deflate, "secret")]
    [InlineData("a.tar.gz", PackMethod.Deflate, null)]
    public void Damage_is_noticed(string name, PackMethod method, string? password)
    {
        AddFile("big.txt", Text(5 * Megabyte, 2));
        ZipBuilder.Create(At(name), [Path.Combine(_data, "big.txt")], new ZipOptions(Password: password, Method: method));
        var bytes = File.ReadAllBytes(At(name));
        for (var i = 0; i < 40; i++) bytes[bytes.Length / 2 + i] ^= 0x55;
        File.WriteAllBytes(At(name), bytes);
        try { Assert.NotEmpty(ArchiveReader.Test(At(name), password).Errors); }
        catch (ArchiveException) { }
    }

    [Fact]
    public void Wrong_checksum_at_the_end_of_a_tar_gz_is_noticed()
    {
        ZipBuilder.Create(At("a.tar.gz"), [_data]);
        AssertClean(ArchiveReader.Test(At("a.tar.gz")));
        var bytes = File.ReadAllBytes(At("a.tar.gz"));
        bytes[^8] ^= 1;
        File.WriteAllBytes(At("a.tar.gz"), bytes);
        Assert.Contains("a.tar.gz", Assert.Single(ArchiveReader.Test(At("a.tar.gz")).Errors));
        Assert.Contains("a.tar.gz", Assert.Single(ArchiveReader.Extract(At("a.tar.gz"), At("out")).Errors));
        AssertSameAsData(At("out/data")); // the files can still be saved
    }

    [Theory]
    [InlineData("a.zip", PackMethod.Deflate)]
    [InlineData("a.zip", PackMethod.Zstandard)]
    [InlineData("a.tar.gz", PackMethod.Deflate)]
    [InlineData("a.7z", PackMethod.Deflate)]
    public void Data_that_cannot_be_compressed_does_not_grow(string name, PackMethod method)
    {
        var random = new byte[7 * Megabyte + 3];
        new Random(9).NextBytes(random);
        AddFile("random.bin", random);
        foreach (var level in Enum.GetValues<ZipLevel>())
        {
            ZipBuilder.Create(At(name), [Path.Combine(_data, "random.bin")], new ZipOptions(level, Method: method));
            Assert.InRange(new FileInfo(At(name)).Length, 1, random.Length * 1.001);
            AssertClean(ArchiveReader.Test(At(name)));
        }
    }

    [Fact]
    public void Names_in_a_7z_are_hidden_with_a_password()
    {
        ZipBuilder.Create(At("a.7z"), [Path.Combine(_data, "hello.txt")], new ZipOptions(Password: "secret"));
        Assert.Throws<ArchivePasswordException>(() => ArchiveReader.List(At("a.7z")));
        Assert.Equal("hello.txt", Assert.Single(ArchiveReader.List(At("a.7z"), "secret").Items).Path);
        // Each wrong password turns the list into other nonsense.
        for (var i = 0; i < 20; i++) Assert.Throws<ArchivePasswordException>(() => ArchiveReader.List(At("a.7z"), $"wrong {i}"));
    }

    [Theory]
    [InlineData("a.7z")]
    [InlineData("a.tar.gz")]
    [InlineData("a.zip")]
    public void Folders_and_empty_files_alone_are_fine(string name)
    {
        ZipBuilder.Create(At(name), [Path.Combine(_data, "sub", "empty folder"), Path.Combine(_data, "sub", "zero.bin")]);
        AssertClean(ArchiveReader.Extract(At(name), At("out")));
        Assert.True(Directory.Exists(At("out/empty folder")));
        Assert.Equal(0, new FileInfo(At("out/zero.bin")).Length);
    }

    [Fact]
    public void Tar_gz_never_silently_ignores_a_password()
    {
        Assert.Throws<ArgumentException>(() => ZipBuilder.Create(At("a.tar.gz"), [_data], new ZipOptions(Password: "secret")));
        Assert.False(File.Exists(At("a.tar.gz")));
    }

    [Theory]
    [InlineData("a.7z")]
    [InlineData("a.tar.gz")]
    public void Cancelling_leaves_nothing(string name)
    {
        // Enough that even a fast computer is still busy when the first progress is reported.
        var text = Text(60 * Megabyte, 2);
        foreach (var file in new[] { "1.txt", "2.txt", "3.txt" }) AddFile(file, text);
        using var cancel = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            ZipBuilder.Create(At(name), [_data], new ZipOptions(ZipLevel.Maximum), new OnReport(cancel.Cancel), cancel.Token));
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Theory]
    [InlineData(@"C:\a\x.packit", ".7z", @"C:\a\x.7z")]
    [InlineData(@"C:\a\x.tar.gz", ".packit", @"C:\a\x.packit")]
    [InlineData(@"C:\a\x.TGZ", ".zip", @"C:\a\x.zip")]
    [InlineData(@"C:\a\x.7z", ".tar.gz", @"C:\a\x.tar.gz")]
    public void Choosing_a_new_type_changes_the_name(string path, string extension, string expected)
    {
        Assert.Equal(expected, ArchiveNames.ChangeZipExtension(path, extension));
        Assert.Equal(path, ArchiveNames.WithZipExtension(path));
    }

    [Fact]
    public void Numbered_tar_gz_keeps_its_whole_extension() =>
        Assert.Equal("a (2).tar.gz", SafePath.MakeUnique("a.tar.gz", n => n == "a.tar.gz"));

    [SevenZipFact]
    public void A_large_dictionary_is_no_damage()
    {
        // 7-Zip takes a dictionary of more than 64 MB with its stronger settings, if there is that much to compress.
        var line = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(0, 5000).Select(i => $"{i * 7919 % 10007} ")));
        using (var file = File.Create(At("big.txt")))
            while (file.Length < 70 << 20) file.Write(line);
        SevenZipOk("a", "a.7z", "big.txt", "-mx=1", "-m0=LZMA2:d=96m");
        AssertClean(ArchiveReader.Test(At("a.7z")));
    }
}
