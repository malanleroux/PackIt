using PackIt.Core;

namespace PackIt.Tests;

/// <summary>What extracting straight from the right-click menu relies on, where nothing was asked beforehand.</summary>
public sealed class ExtractHereTests : ArchiveTests
{
    private string[] Extracted(string folder) => Directory.EnumerateFiles(At(folder), "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(At(folder), f).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();

    private string MakeZip(string name, params string[] sources)
    {
        AssertClean(ZipBuilder.Create(At(name), sources));
        return At(name);
    }

    /// <summary>One file that anyone can read, followed by one with the password "right".</summary>
    private string MakeMixedZip()
    {
        var zip = MakeZip("mixed.zip", Path.Combine(_data, "hello.txt"));
        AssertClean(ZipBuilder.Add(zip, [Path.Combine(_data, "sub", "random.bin")], options: new ZipOptions(Password: "right")));
        return zip;
    }

    [Fact]
    public void Missing_password_is_noticed_before_anything_is_written()
    {
        Assert.Throws<ArchivePasswordException>(() => ArchiveReader.Extract(MakeMixedZip(), At("out")));
        Assert.False(Directory.Exists(At("out")));
    }

    [Fact]
    public void Wrong_password_leaves_no_files_that_the_next_try_would_trip_over()
    {
        var zip = MakeMixedZip();
        Directory.CreateDirectory(At("out"));
        File.WriteAllText(Path.Combine(At("out"), "hello.txt"), "mine");
        Assert.Throws<ArchivePasswordException>(() => ArchiveReader.Extract(zip, At("out"), "wrong"));
        Assert.Equal(["hello.txt"], Extracted("out"));

        AssertClean(ArchiveReader.Extract(zip, At("out"), "right"));
        Assert.Equal(["hello (2).txt", "hello.txt", "random.bin"], Extracted("out"));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(At("out"), "hello.txt")));
    }

    [Theory]
    [InlineData(ZipEncryptionMethod.Aes256)]
    [InlineData(ZipEncryptionMethod.ZipCrypto)]
    public void One_damaged_file_does_not_cost_the_others_when_the_password_is_right(ZipEncryptionMethod method)
    {
        var files = Enumerable.Range(1, 3).Select(i => At($"{i}.bin")).ToArray();
        foreach (var file in files) File.WriteAllBytes(file, System.Security.Cryptography.RandomNumberGenerator.GetBytes(50_000));
        ZipBuilder.Create(At("p.zip"), files, new ZipOptions(ZipLevel.Store, "right", method));
        var bytes = File.ReadAllBytes(At("p.zip"));
        bytes[bytes.Length / 2] ^= 0xFF; // in the second file
        File.WriteAllBytes(At("p.zip"), bytes);

        var result = ArchiveReader.Extract(At("p.zip"), At("out"), "right");
        Assert.StartsWith("2.bin: ", Assert.Single(result.Errors));
        Assert.Equal(["1.bin", "3.bin"], Extracted("out"));
        Assert.Single(ArchiveReader.Test(At("p.zip"), "right").Errors);
        Assert.Throws<ArchivePasswordException>(() => ArchiveReader.Extract(At("p.zip"), At("no"), "wrong"));
        Assert.Empty(Extracted("no"));
    }

    [Fact]
    public void Zip_never_replaces_itself()
    {
        var zip = MakeZip("all.zip", _data);
        var before = File.ReadAllBytes(zip);
        Assert.Throws<ArchiveException>(() => ZipBuilder.Create(zip, [zip]));
        Assert.Throws<ArchiveException>(() => ZipBuilder.Create(zip.ToUpperInvariant(), [_data, zip]));
        Assert.Equal(before, File.ReadAllBytes(zip));
    }

    [Theory]
    [InlineData(ExistingFilePolicy.KeepBoth, 6, "mine")]
    [InlineData(ExistingFilePolicy.Skip, 4, "mine")]
    [InlineData(ExistingFilePolicy.Overwrite, 4, null)]
    public void Existing_files_are_asked_about_once_for_all(ExistingFilePolicy answer, int filesAfter, string? content)
    {
        var zip = MakeZip("all.zip", Directory.GetFileSystemEntries(_data));
        Directory.CreateDirectory(At("out"));
        foreach (var name in new[] { "hello.txt", "ünïcödé 日本.txt" }) File.WriteAllText(Path.Combine(At("out"), name), "mine");
        var asked = new List<string>();
        AssertClean(ArchiveReader.Extract(zip, At("out"), ask: file => { asked.Add(file); return answer; }));
        Assert.Single(asked);
        Assert.True(File.Exists(asked[0]));
        Assert.Equal(filesAfter, Extracted("out").Length);
        if (content is not null) Assert.Equal(content, File.ReadAllText(asked[0]));
        else Assert.NotEqual("mine", File.ReadAllText(asked[0]));
    }

    [Fact]
    public void Nothing_is_asked_without_a_clash_and_cancelling_the_question_stops()
    {
        var zip = MakeZip("all.zip", Directory.GetFileSystemEntries(_data));
        Func<string, ExistingFilePolicy> cancel = _ => throw new OperationCanceledException();
        AssertClean(ArchiveReader.Extract(zip, At("out"), ask: cancel));
        AssertSameAsData(At("out"));
        Assert.Throws<OperationCanceledException>(() => ArchiveReader.Extract(zip, At("out"), ask: cancel));
        AssertSameAsData(At("out"));
    }

    [Theory]
    [InlineData("data", true)]
    [InlineData("DATA", true)]
    [InlineData("other", false)]
    public void Single_folder_is_not_repeated_inside_a_folder_of_the_same_name(string destination, bool merged)
    {
        var target = Path.Combine(At("out"), destination);
        AssertClean(ArchiveReader.Extract(MakeZip("data.zip", _data), target, mergeSameFolder: true));
        AssertSameAsData(merged ? target : Path.Combine(target, "data"));
        Assert.Equal(merged, !Directory.Exists(Path.Combine(target, "data")));
    }

    [Fact]
    public void Folder_is_kept_if_there_is_something_beside_it_or_nobody_asked()
    {
        var beside = MakeZip("beside.zip", _data, Path.Combine(_data, "hello.txt"));
        AssertClean(ArchiveReader.Extract(beside, Path.Combine(At("one"), "data"), mergeSameFolder: true));
        Assert.True(File.Exists(Path.Combine(At("one"), "data", "data", "hello.txt")));
        AssertClean(ArchiveReader.Extract(MakeZip("data.zip", _data), Path.Combine(At("two"), "data")));
        AssertSameAsData(Path.Combine(At("two"), "data", "data"));
    }

    [Fact]
    public void Single_file_named_like_the_folder_is_still_extracted()
    {
        File.WriteAllText(At("notes"), "text");
        AssertClean(ArchiveReader.Extract(MakeZip("notes.zip", At("notes")), Path.Combine(At("out"), "notes"), mergeSameFolder: true));
        Assert.Equal("text", File.ReadAllText(Path.Combine(At("out"), "notes", "notes")));
    }
}
