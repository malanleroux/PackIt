using System.Text;
using PackIt.Core;

namespace PackIt.Tests;

/// <summary>What the main window works out: its list, the search, the preview of a text, and the copies for other programs.</summary>
public sealed class WindowTests : ArchiveTests
{
    private static ArchiveItem File(string path, long size = 1, DateTime? modified = null) => new(path, false, size, size, modified, false, "Deflate", null);
    private static ArchiveItem Folder(string path, DateTime? modified = null) => new(path, true, 0, 0, modified, false, "", null);
    private static string Show(IEnumerable<Row> rows) => string.Join(", ", Rows.Sort(rows, Rows.Name, false).Select(r => r.Path + (r.IsFolder ? "/" : "")));

    private static readonly ArchiveItem[] Items =
    [
        File("readme.md"), File("Music/Café del Mar.mp3"), File("Music/Live/café.txt"), Folder("Music", new DateTime(2026, 5, 1)), Folder("Empty"), File("Musical.txt"),
    ];

    [Theory]
    [InlineData("", "Empty/, Music/, Musical.txt, readme.md")]
    [InlineData("Music/", "Music/Live/, Music/Café del Mar.mp3")]
    [InlineData("Empty/", "")]
    public void The_list_shows_one_folder(string folder, string expected) => Assert.Equal(expected, Show(Rows.InFolder(Items, folder)));

    [Fact]
    public void A_folder_keeps_its_date_whatever_the_order()
    {
        Assert.Equal(new DateTime(2026, 5, 1), Rows.InFolder(Items, "").Single(r => r.Path == "Music").Modified);
        Assert.Equal(new DateTime(2026, 5, 1), Rows.InFolder(Items.Reverse(), "").Single(r => r.Path == "Music").Modified);
        Assert.Equal(new DateTime(2026, 5, 1), Rows.Matching(Items, "music").Single(r => r.Path == "Music").Modified);
    }

    [Theory]
    [InlineData("CAFE", "Music/Café del Mar.mp3, Music/Live/café.txt")]
    [InlineData("mar café", "Music/Café del Mar.mp3")]
    [InlineData("music", "Music/, Musical.txt")]
    [InlineData("live", "Music/Live/")]
    [InlineData("*.txt", "Music/Live/café.txt, Musical.txt")]
    [InlineData("caf?.*", "Music/Live/café.txt")]
    [InlineData("music/live", "Music/Live/, Music/Live/café.txt")]
    [InlineData(@"music\*.mp3", "Music/Café del Mar.mp3")]
    [InlineData("nothing", "")]
    public void Searching(string text, string expected) => Assert.Equal(expected, Show(Rows.Matching(Items, text)));

    [Fact]
    public void Sorting_keeps_folders_first()
    {
        Row[] rows = [.. Rows.InFolder([File("b.txt", 5), File("a.zip", 9), File("c.doc", 1), Folder("z")], "")];
        Assert.Equal(["z", "c.doc", "b.txt", "a.zip"], Rows.Sort(rows, Rows.Size, false).Select(r => r.Path));
        Assert.Equal(["z", "a.zip", "b.txt", "c.doc"], Rows.Sort(rows, Rows.Size, true).Select(r => r.Path));
        Assert.Equal(["z", "c.doc", "b.txt", "a.zip"], Rows.Sort(rows, Rows.Type, false).Select(r => r.Path));
    }

    [Fact]
    public void The_preview_recognises_texts()
    {
        const string text = "größe 日本\r\nsecond line";
        foreach (var encoding in new Encoding[] { new UTF8Encoding(false), new UTF8Encoding(true), Encoding.Unicode, Encoding.BigEndianUnicode })
            Assert.Equal(text.ReplaceLineEndings(), PlainText.From([.. encoding.GetPreamble(), .. encoding.GetBytes(text)]));
        // What is read can end in the middle of a letter.
        var start = Encoding.UTF8.GetBytes("größe 日本")[..^1];
        Assert.StartsWith("größe 日", PlainText.From(start));
        Assert.Null(PlainText.From([0x4D, 0x5A, 0x90, 0, 3, 0]));
        Assert.Null(PlainText.From([.. Enumerable.Range(1, 200).Select(i => (byte)(i % 7 + 1))]));
    }

    [Fact]
    public void Chosen_items_leave_their_folders_behind()
    {
        ZipBuilder.Create(At("z.zip"), [_data]);
        var result = ArchiveReader.Extract(At("z.zip"), At("out"), paths: ["data/sub", "data/hello.txt"], withoutFolders: true);
        Assert.Empty(result.Errors);
        Assert.Equal(["hello.txt", "sub"], Directory.GetFileSystemEntries(At("out")).Select(Path.GetFileName).Order());
        Assert.Equal(System.IO.File.ReadAllBytes(Path.Combine(_data, "sub", "random.bin")), System.IO.File.ReadAllBytes(Path.Combine(At("out"), "sub", "random.bin")));
    }

    [Theory]
    [InlineData(ExistingFilePolicy.Overwrite)]
    [InlineData(ExistingFilePolicy.KeepBoth)]
    public void Two_results_with_the_same_name_are_both_kept(ExistingFilePolicy existing)
    {
        foreach (var folder in new[] { "a", "b" })
        {
            Directory.CreateDirectory(At(folder));
            System.IO.File.WriteAllText(Path.Combine(At(folder), "same.txt"), folder);
        }
        ZipBuilder.Create(At("z.zip"), [At("a"), At("b")]);
        ArchiveReader.Extract(At("z.zip"), At("out"), paths: ["a/same.txt", "b/same.txt"], existing: existing, withoutFolders: true);
        Assert.Equal(["a", "b"], Directory.GetFiles(At("out")).Select(System.IO.File.ReadAllText).Order());
    }

    [Fact]
    public void Copies_go_but_what_the_user_saved_beside_them_stays()
    {
        string drag = TempFolders.Make(forDragging: true), open = TempFolders.Make();
        try
        {
            Directory.CreateDirectory(Path.Combine(drag, "sub"));
            string copy = Path.Combine(drag, "sub", "copy.txt"), changed = Path.Combine(open, "changed.txt"), own = Path.Combine(open, "own.txt");
            System.IO.File.WriteAllText(copy, "copy");
            System.IO.File.WriteAllText(changed, "copy");
            System.IO.File.SetAttributes(copy, FileAttributes.ReadOnly);
            TempFolders.Remember(drag);
            TempFolders.Remember(open);
            System.IO.File.WriteAllText(changed, "changed by the user");
            System.IO.File.WriteAllText(own, "made by the user");
            // File Explorer may still be copying it, and it can still be pasted as long as it is on the clipboard.
            string pasted = TempFolders.Make(forDragging: true), stopped = TempFolders.Make(forDragging: true);
            System.IO.File.WriteAllText(Path.Combine(pasted, "pasted.txt"), "copy");
            System.IO.File.WriteAllText(Path.Combine(stopped, "half.txt"), "not remembered");
            TempFolders.Remember(pasted);
            TempFolders.Discard(stopped);
            Assert.False(Directory.Exists(stopped));
            TempFolders.Delete([Path.Combine(pasted, "pasted.txt")], TimeSpan.Zero);
            Assert.True(Directory.Exists(pasted));
            Others.DeleteFolder(pasted);
            Assert.False(Directory.Exists(drag));
            Assert.Equal([changed, own], Directory.GetFiles(open).Order());
        }
        finally
        {
            Others.DeleteFolder(open);
            if (Directory.Exists(drag)) Others.DeleteFolder(drag);
        }
    }

    [Fact]
    public void A_folder_chosen_together_with_a_file_in_it_stays_whole()
    {
        Directory.CreateDirectory(At("report"));
        System.IO.File.WriteAllText(At("report/report.docx"), "a");
        System.IO.File.WriteAllText(At("report/other.txt"), "b");
        ZipBuilder.Create(At("z.zip"), [At("report")]);
        ArchiveReader.Extract(At("z.zip"), At("out"), paths: ["report", "report/report.docx"], withoutFolders: true);
        Assert.Equal(["report/other.txt", "report/report.docx"], Directory.GetFiles(At("out"), "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(At("out"), f).Replace('\\', '/')).Order());
    }
}
