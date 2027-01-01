using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using PackIt.Core;

namespace PackIt.Tests;

public sealed class SevenZipFactAttribute : FactAttribute
{
    public SevenZipFactAttribute() { if (!File.Exists(ArchiveTests.SevenZip)) Skip = "7-Zip is not installed"; }
}

public sealed class SevenZipTheoryAttribute : TheoryAttribute
{
    public SevenZipTheoryAttribute() { if (!File.Exists(ArchiveTests.SevenZip)) Skip = "7-Zip is not installed"; }
}

public abstract class ArchiveTests : IDisposable
{
    public const string SevenZip = @"C:\Program Files\7-Zip\7z.exe";
    protected readonly string _root = Directory.CreateTempSubdirectory("packit-test-").FullName;
    protected readonly string _data;
    protected static readonly DateTime TextDate = new(2020, 1, 15, 10, 20, 30);

    protected ArchiveTests()
    {
        _data = Path.Combine(_root, "data");
        Directory.CreateDirectory(Path.Combine(_data, "sub", "empty folder"));
        File.WriteAllText(Path.Combine(_data, "hello.txt"), string.Concat(Enumerable.Repeat("Hello PackIt! ", 5000)));
        File.WriteAllText(Path.Combine(_data, "ünïcödé 日本.txt"), "unicode");
        File.WriteAllBytes(Path.Combine(_data, "sub", "zero.bin"), []);
        var random = new byte[700_000];
        new Random(1).NextBytes(random);
        File.WriteAllBytes(Path.Combine(_data, "sub", "random.bin"), random);
        // Fixed dates in both halves of the year, so a time zone or daylight saving mistake cannot go unnoticed.
        foreach (var file in Directory.EnumerateFiles(_data, "*", SearchOption.AllDirectories))
            File.SetLastWriteTime(file, file.EndsWith(".txt") ? TextDate : TextDate.AddMonths(6));
    }

    public void Dispose() => Others.DeleteFolder(_root);

    protected string At(string name) => Path.Combine(_root, name);

    private static (int Code, string Output) Run(string exe, string cwd, params string[] args)
    {
        var info = new ProcessStartInfo(exe) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        p.StandardInput.Close();
        var err = p.StandardError.ReadToEndAsync();
        var text = p.StandardOutput.ReadToEnd() + err.Result;
        p.WaitForExit();
        return (p.ExitCode, text);
    }

    protected void SevenZipOk(params string[] args)
    {
        var (code, output) = Run(SevenZip, _root, args);
        Assert.True(code == 0, output);
    }

    /// <summary>
    /// A zip holds the time on the clock. 7-Zip always uses the clock of today for that, so in winter it is an hour off for a date in summer.
    /// PackIt uses the clock of that date, as Windows does when it shows one.
    /// </summary>
    protected enum Clock { Same, SevenZipWrote, SevenZipRead }

    protected void AssertSameAsData(string folder, Clock clock = Clock.Same)
    {
        static string[] Tree(string d) => Directory.EnumerateFileSystemEntries(d, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(d, p)).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(Tree(_data), Tree(folder));
        foreach (var file in Directory.EnumerateFiles(_data, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(folder, Path.GetRelativePath(_data, file));
            Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(copy));
            var date = File.GetLastWriteTimeUtc(file);
            var difference = TimeZoneInfo.Local.GetUtcOffset(date) - TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow);
            var expected = clock switch { Clock.SevenZipWrote => date - difference, Clock.SevenZipRead => date + difference, _ => date };
            Assert.Equal(expected, File.GetLastWriteTimeUtc(copy), TimeSpan.FromSeconds(2));
        }
    }

    protected static void AssertClean(OperationResult r) => Assert.Empty(r.Errors);
}

public sealed class WriteTests : ArchiveTests
{
    public static TheoryData<ZipLevel, string?, ZipEncryptionMethod> WriteCases()
    {
        var d = new TheoryData<ZipLevel, string?, ZipEncryptionMethod>();
        foreach (var level in Enum.GetValues<ZipLevel>())
        {
            d.Add(level, null, ZipEncryptionMethod.Aes256);
            d.Add(level, "p@ss w0rd %1!", ZipEncryptionMethod.Aes256);
            d.Add(level, "password1", ZipEncryptionMethod.ZipCrypto);
        }
        return d;
    }

    [Theory, MemberData(nameof(WriteCases))]
    public void Created_zip_round_trips(ZipLevel level, string? password, ZipEncryptionMethod method)
    {
        ZipBuilder.Create(At("a.zip"), [_data], new ZipOptions(level, password, method));
        AssertClean(ArchiveReader.Extract(At("a.zip"), At("out"), password));
        AssertSameAsData(At("out/data"));
    }

    [SevenZipTheory, MemberData(nameof(WriteCases))]
    public void SevenZip_reads_our_zip(ZipLevel level, string? password, ZipEncryptionMethod method)
    {
        ZipBuilder.Create(At("a.zip"), [_data], new ZipOptions(level, password, method));
        SevenZipOk("x", "a.zip", "-oout", "-p" + password);
        AssertSameAsData(At("out/data"), Clock.SevenZipRead);
    }
}

public sealed class ForeignReadTests : ArchiveTests
{
    [SevenZipTheory]
    [InlineData("a.zip")]
    [InlineData("a.zip", "-mtp=0")] // Windows timestamps
    [InlineData("a.zip", "-mtp=1")] // Unix timestamps
    [InlineData("a.zip", "-mm=Deflate64")]
    [InlineData("a.zip", "-mm=BZip2")]
    [InlineData("a.zip", "-mm=LZMA")]
    [InlineData("a.zip", "-mm=PPMd")]
    [InlineData("a.zip", "-psecret", "-mem=AES256")]
    [InlineData("a.zip", "-psecret", "-mem=AES128")]
    [InlineData("a.zip", "-psecret", "-mem=ZipCrypto")]
    [InlineData("a.7z")]
    [InlineData("a.7z", "-ms=off")]
    [InlineData("a.7z", "-psecret")]
    [InlineData("a.7z", "-psecret", "-mhe=on")]
    [InlineData("a.tar")]
    public void We_read_what_SevenZip_writes(string name, params string[] switches)
    {
        SevenZipOk(["a", name, "data", .. switches]);
        var password = switches.Contains("-psecret") ? "secret" : null;
        AssertClean(ArchiveReader.Test(At(name), password));
        AssertClean(ArchiveReader.Extract(At(name), At("out"), password));
        AssertSameAsData(At("out/data"), name == "a.zip" && !switches.Contains("-mtp=1") ? Clock.SevenZipWrote : Clock.Same);
        var listed = ArchiveReader.List(At(name), password).Items.Single(i => i.Name == "hello.txt");
        Assert.Equal(TextDate, listed.Modified!.Value, TimeSpan.FromSeconds(2));
        if (password is null) return;
        Assert.Throws<ArchivePasswordException>(() => ArchiveReader.Extract(At(name), At("no")));
        Assert.Throws<ArchivePasswordException>(() => ArchiveReader.Extract(At(name), At("no"), "wrong"));
        Assert.False(Directory.Exists(At("no")) && Directory.EnumerateFiles(At("no"), "*", SearchOption.AllDirectories).Any());
    }

    [SevenZipFact]
    public void Unsupported_encrypted_method_is_reported_as_such()
    {
        SevenZipOk("a", "a.zip", "data", "-psecret", "-mem=AES256", "-mm=LZMA");
        Assert.Contains(ArchiveReader.Test(At("a.zip"), "secret").Errors, e => e.Contains("not supported"));
    }

    [SevenZipTheory]
    [InlineData("a.tar.gz")]
    [InlineData("a.tar.bz2")]
    [InlineData("a.tar.xz")]
    public void We_read_compressed_tar(string name)
    {
        SevenZipOk("a", "a.tar", "data");
        SevenZipOk("a", name, "a.tar");
        AssertClean(ArchiveReader.Extract(At(name), At("out")));
        AssertSameAsData(At("out/data"));
    }

    private string[] Files(string zip) => ArchiveReader.List(At(zip)).Items.Where(i => !i.IsDirectory).Select(i => i.Path).Order(StringComparer.Ordinal).ToArray();

    // File Explorer writes names the same way.
    [SevenZipFact]
    public void Accented_names_are_right_without_a_word_about_utf8()
    {
        File.WriteAllText(Path.Combine(_data, "größe é.txt"), "x");
        SevenZipOk("a", "z.zip", _data);
        Assert.Contains("data/größe é.txt", Files("z.zip"));
        AssertClean(ArchiveReader.Extract(At("z.zip"), At("out")));
        AssertSameAsData(At("out/data"), Clock.SevenZipWrote);
        ZipBuilder.Delete(At("z.zip"), ["data/größe é.txt"]);
        Assert.Equal(["data/hello.txt", "data/sub/random.bin", "data/sub/zero.bin", "data/ünïcödé 日本.txt"], Files("z.zip"));
    }

    [Theory]
    [InlineData(3, true, false)]
    [InlineData(19, true, false)]
    [InlineData(0, false, true)]
    [InlineData(3, false, true)]
    public void Unmarked_utf8_names_are_recognized(byte system, bool isUtf8, bool withField)
    {
        ForeignZip.Write(At("z.zip"), ["größe.txt", "имя.txt", "日本\\plain.txt"], system, isUtf8, withField);
        Assert.Equal(["größe.txt", "имя.txt", "日本/plain.txt"], Files("z.zip"));
        AssertClean(ArchiveReader.Test(At("z.zip")));
        ZipBuilder.Delete(At("z.zip"), ["日本", "größe.txt"]);
        Assert.Equal(["имя.txt"], Files("z.zip"));
    }

    [Fact]
    public void Field_with_a_utf8_name_counts_only_for_the_name_it_was_made_for()
    {
        ForeignZip.Write(At("z.zip"), ["größe.txt"], withField: true);
        // A program that does not know the field gives the file another name.
        var zip = File.ReadAllBytes(At("z.zip"));
        foreach (var at in Enumerable.Range(0, zip.Length - 2).Where(i => zip[i] == 'g' && zip[i + 1] == 'r' && zip[i + 2] == 0x94).ToList()) zip[at] = (byte)'G';
        File.WriteAllBytes(At("z.zip"), zip);
        Assert.Equal(["Größe.txt"], Files("z.zip"));
    }
}

public sealed class BehaviourTests : ArchiveTests
{
    [Fact]
    public void Plain_gzip_extracts()
    {
        using (var gz = new GZipStream(File.Create(At("note.txt.gz")), CompressionMode.Compress)) gz.Write("hi there"u8);
        AssertClean(ArchiveReader.Extract(At("note.txt.gz"), At("out")));
        Assert.Equal("hi there", File.ReadAllText(At("out/note.txt")));
    }

    [Theory]
    [InlineData(null, ZipEncryptionMethod.Aes256)]
    [InlineData("secret", ZipEncryptionMethod.Aes256)]
    [InlineData("secret", ZipEncryptionMethod.ZipCrypto)]
    public void Add_and_delete_modify_an_existing_zip(string? password, ZipEncryptionMethod method)
    {
        var options = new ZipOptions(Password: password, Encryption: method);
        ZipBuilder.Create(At("a.zip"), [_data], options);
        File.WriteAllText(At("new.txt"), "added later");
        ZipBuilder.Add(At("a.zip"), [At("new.txt")], "data/sub", options);
        ZipBuilder.Add(At("a.zip"), [_data], "", options); // replaces same-named entries
        AssertClean(ArchiveReader.Extract(At("a.zip"), At("out"), password));
        Assert.Equal("added later", File.ReadAllText(At("out/data/sub/new.txt")));
        File.Delete(At("out/data/sub/new.txt"));
        AssertSameAsData(At("out/data"));
        if (File.Exists(SevenZip)) SevenZipOk("t", "a.zip", "-p" + password);

        ZipBuilder.Delete(At("a.zip"), ["data/sub"]);
        Assert.DoesNotContain(ArchiveReader.List(At("a.zip")).Items, i => i.Path.StartsWith("data/sub"));
        AssertClean(ArchiveReader.Test(At("a.zip"), password));
        if (File.Exists(SevenZip)) SevenZipOk("t", "a.zip", "-p" + password);
    }
}

public sealed class SafetyTests : ArchiveTests
{
    [Fact]
    public void Malicious_paths_stay_inside_the_destination()
    {
        using (var zip = ZipFile.Open(At("evil.zip"), ZipArchiveMode.Create))
            foreach (var name in new[] { "../../evil1.txt", @"..\evil2.txt", "/evil3.txt", "C:/evil4.txt", "a/../../evil5.txt", "x.txt:stream", "NUL.txt" })
                using (var s = zip.CreateEntry(name).Open()) s.Write("x"u8);
        AssertClean(ArchiveReader.Extract(At("evil.zip"), At("deep/out")));
        Assert.Equal(7, Directory.GetFiles(At("deep/out"), "*", SearchOption.AllDirectories).Length);
        Assert.Single(Directory.GetFileSystemEntries(At("deep")));
        Assert.Empty(Directory.GetFiles(_root, "evil?.txt"));
    }

    [Fact]
    public void Damaged_file_is_reported_and_does_not_replace_the_existing_one()
    {
        ZipBuilder.Create(At("a.zip"), [_data], new ZipOptions(ZipLevel.Store));
        var bytes = File.ReadAllBytes(At("a.zip"));
        bytes[bytes.AsSpan().IndexOf(File.ReadAllBytes(Path.Combine(_data, "sub", "random.bin")).AsSpan(0, 64)) + 5000] ^= 0xFF;
        File.WriteAllBytes(At("a.zip"), bytes);
        Directory.CreateDirectory(At("out/data/sub"));
        File.WriteAllText(At("out/data/sub/random.bin"), "precious");
        var result = ArchiveReader.Extract(At("a.zip"), At("out"), existing: ExistingFilePolicy.Overwrite);
        Assert.Contains("random.bin", Assert.Single(result.Errors));
        Assert.Equal("precious", File.ReadAllText(At("out/data/sub/random.bin")));
        Assert.True(File.Exists(At("out/data/hello.txt")));
    }

    [Fact]
    public void Existing_file_policies_are_respected()
    {
        ZipBuilder.Create(At("a.zip"), [Path.Combine(_data, "hello.txt")]);
        Directory.CreateDirectory(At("out"));
        File.WriteAllText(At("out/hello.txt"), "old");
        Assert.Equal(1, ArchiveReader.Extract(At("a.zip"), At("out"), existing: ExistingFilePolicy.Skip).Skipped);
        Assert.Equal("old", File.ReadAllText(At("out/hello.txt")));
        ArchiveReader.Extract(At("a.zip"), At("out"), existing: ExistingFilePolicy.KeepBoth);
        Assert.Equal("old", File.ReadAllText(At("out/hello.txt")));
        Assert.True(File.Exists(At("out/hello (2).txt")));
        ArchiveReader.Extract(At("a.zip"), At("out"), existing: ExistingFilePolicy.Overwrite);
        Assert.StartsWith("Hello", File.ReadAllText(At("out/hello.txt")));
    }

    [Fact]
    public void Selected_folder_extracts_relative_to_the_current_folder()
    {
        ZipBuilder.Create(At("a.zip"), [_data]);
        ArchiveReader.Extract(At("a.zip"), At("out"), paths: ["data/sub"], stripPrefix: "data/");
        Assert.Equal([At(@"out\sub\random.bin"), At(@"out\sub\zero.bin")],
            Directory.GetFiles(At("out"), "*", SearchOption.AllDirectories).Order());
    }

    [Fact]
    public void Cancelling_leaves_the_original_and_no_temporary_files()
    {
        ZipBuilder.Create(At("a.zip"), [_data]);
        var before = File.ReadAllBytes(At("a.zip"));
        var entries = Directory.GetFileSystemEntries(_root).Length;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => ZipBuilder.Create(At("a.zip"), [_data], token: cts.Token));
        // Cancel in the middle of an update, once data is being copied.
        using var mid = new CancellationTokenSource();
        File.WriteAllBytes(At("big.bin"), System.Security.Cryptography.RandomNumberGenerator.GetBytes(60_000_000));
        entries++;
        Assert.ThrowsAny<OperationCanceledException>(() =>
            ZipBuilder.Add(At("a.zip"), [At("big.bin")], progress: new OnReport(mid.Cancel), token: mid.Token));
        Assert.Equal(before, File.ReadAllBytes(At("a.zip")));
        Assert.Equal(entries, Directory.GetFileSystemEntries(_root).Length);
    }

    [Fact]
    public void Download_mark_is_passed_on()
    {
        ZipBuilder.Create(At("a.zip"), [Path.Combine(_data, "hello.txt")]);
        File.WriteAllText(At("a.zip") + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        ArchiveReader.Extract(At("a.zip"), At("out"));
        Assert.Contains("ZoneId=3", File.ReadAllText(At("out/hello.txt") + ":Zone.Identifier"));
    }

    [SevenZipFact]
    public void Merged_foreign_zip_keeps_unusual_methods()
    {
        SevenZipOk("a", "a.zip", "data", "-mm=LZMA");
        File.WriteAllText(At("new.txt"), "new");
        ZipBuilder.Add(At("a.zip"), [At("new.txt")], "", new ZipOptions(Password: "secret"));
        SevenZipOk("t", "a.zip", "-psecret");
        Assert.Throws<ArchivePasswordException>(() => ArchiveReader.Test(At("a.zip")));
    }

    [Fact]
    public void Non_archive_gives_a_friendly_error()
    {
        File.WriteAllText(At("a.zip"), "this is certainly not an archive, just some text");
        Assert.Throws<ArchiveException>(() => ArchiveReader.List(At("a.zip")));
    }
}
