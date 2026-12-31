using PackIt.Core;

namespace PackIt.Tests;

/// <summary>What the right-click menu offers for a selection, and how that selection reaches PackIt.exe.</summary>
public sealed class MenuEntryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("packit-entry-").FullName;
    private readonly string _folder;

    public MenuEntryTests() => _folder = Directory.CreateDirectory(Path.Combine(_root, "Trip 2026")).FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private string FileAt(string name)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, "");
        return path;
    }

    private string FolderAt(string name) => Directory.CreateDirectory(Path.Combine(_folder, name)).FullName;

    private static string[] Texts(params string[] files) => MenuEntry.For(files).Select(e => e.Text).ToArray();

    [Fact]
    public void One_archive_can_be_opened_extracted_and_tested() => Assert.Equal(
        ["Open archive", "Extract files...", "Extract Here", "Extract to \"R&D\\\"", "Test archive", "Add to archive...", "Add to \"R&D.tar.packit\"", "Add to \"R&D.tar.zip\""],
        Texts(FileAt("R&D.tar.GZ")));

    [Fact]
    public void Several_archives_get_a_folder_each() => Assert.Equal(
        ["Extract files...", "Extract Here", "Extract each to its own folder", "Test archives", "Add to archive...", "Add to \"Trip 2026.packit\"", "Add to \"Trip 2026.zip\""],
        Texts(FileAt("a.zip"), FileAt("b.7z")));

    [Theory]
    [InlineData("report.final.docx", "report.final")]
    [InlineData(".gitignore", ".gitignore")]
    [InlineData("no extension", "no extension")]
    public void Other_files_can_only_be_added(string name, string zip) =>
        Assert.Equal(["Add to archive...", $"Add to \"{zip}.packit\"", $"Add to \"{zip}.zip\""], Texts(FileAt(name)));

    [Fact]
    public void Folders_keep_their_full_name_and_are_never_taken_for_archives()
    {
        Assert.Equal(["Add to archive...", "Add to \"v1.2.packit\"", "Add to \"v1.2.zip\""], Texts(FolderAt("v1.2")));
        Assert.Equal(["Add to archive...", "Add to \"photos.zip.packit\"", "Add to \"photos.zip.zip\""], Texts(FolderAt("photos.zip")));
        Assert.Equal(["Add to archive...", "Add to \"Trip 2026.packit\"", "Add to \"Trip 2026.zip\""], Texts(FileAt("a.zip"), FolderAt("v1.2")));
    }

    [Fact]
    public void New_files_are_packit_files()
    {
        string[] NewFor(params string[] files) => [Path.GetFileName(ArchiveNames.ZipFor(files)), Path.GetFileName(ArchiveNames.ZipToAddTo(files))];
        Assert.Equal(["notes.packit", "notes.packit"], NewFor(FileAt("notes.txt")));
        Assert.Equal(["v1.2.packit", "v1.2.packit"], NewFor(FolderAt("v1.2")));
        Assert.Equal(["Trip 2026.packit", "Trip 2026.packit"], NewFor(FileAt("notes.txt"), FolderAt("v1.2")));
        Assert.Equal(["photos.packit", "photos.packit"], NewFor(FileAt("photos.zip"))); // also when the file is a zip itself
    }

    [Fact]
    public void Zip_is_never_one_of_the_selected_files_but_may_exist_already()
    {
        Assert.Equal("Add to \"photos (2).zip\"", Texts(FileAt("photos.zip"))[^1]);
        Assert.Equal("Add to \"photos (2).packit\"", Texts(FileAt("photos.packit"))[^2]);
        Assert.Equal("Add to \"trip 2026 (2).zip\"", Texts(FileAt("notes.txt"), FileAt("trip 2026.zip"))[^1], ignoreCase: true);
        Assert.Equal("Add to \"photos.zip\"", Texts(FileAt("photos.txt"))[^1]);
    }

    [Fact]
    public void Folder_for_extracting_never_clashes_with_a_file()
    {
        FileAt("setup");
        Assert.Contains("Extract to \"setup (2)\\\"", Texts(FileAt("setup.zip")));
    }

    [Fact]
    public void Archives_of_the_same_name_get_different_folders()
    {
        string[] files = [FileAt("a.zip"), FileAt("A.7z"), FileAt("b.rar")];
        Assert.Equal(["a", "A (2)", "b"], ArchiveNames.FoldersFor(files).Values.Select(f => Path.GetRelativePath(_folder, f)));
        Assert.Equal([@"C:\x\a", @"C:\x\A (2)", @"C:\x\b"], ArchiveNames.FoldersFor(files, @"C:\x").Values);
    }

    [Fact]
    public void Long_names_are_shortened_in_the_middle()
    {
        var text = Texts(FileAt($"Start {new string('x', 150)} End.txt"))[^1];
        Assert.InRange(text.Length, 40, 80);
        Assert.StartsWith("Add to \"Start xxx", text);
        Assert.EndsWith("xxx End.zip\"", text);
    }

    [Fact]
    public void Only_archives_can_be_unpacked_by_dragging()
    {
        string[] Dragged(params string[] files) => MenuEntry.ForDragged(files).Select(e => e.Text).ToArray();
        Assert.Equal(["Un-PackIt"], Dragged(FileAt("a.packit")));
        Assert.Equal(["Un-PackIt"], Dragged(FileAt("a.PACKIT"), FileAt("b.zip"), FileAt("c.7z")));
        Assert.Empty(Dragged(FileAt("a.packit"), FileAt("notes.txt")));
        Assert.Empty(Dragged(FolderAt("folder.packit")));
        Assert.Empty(Dragged());
    }

    [Theory]
    [InlineData(@"C:\a\x.zip", ".packit", @"C:\a\x.packit")]
    [InlineData(@"C:\a\x.PackIt", ".zip", @"C:\a\x.zip")]
    [InlineData(@"C:\a\Backup 2026.12.31", ".packit", @"C:\a\Backup 2026.12.31.packit")]
    [InlineData(@"C:\a\Backup 2026.12.31.zip", ".packit", @"C:\a\Backup 2026.12.31.packit")]
    [InlineData(@"C:\a\app.jar.packit", ".zip", @"C:\a\app.jar.zip")]
    [InlineData(@"C:\a\photos.zip.packit", ".zip", @"C:\a\photos.zip.zip")]
    [InlineData(@"C:\a\Report.zip. .", ".packit", @"C:\a\Report.packit")]
    [InlineData(@"C:\a\", ".packit", @"C:\a\")]
    [InlineData("", ".packit", "")]
    public void Choosing_another_type_changes_the_name(string path, string extension, string expected)
    {
        Assert.Equal(expected, ArchiveNames.ChangeZipExtension(path, extension));
        Assert.Equal(expected, ArchiveNames.WithZipExtension(expected));
    }

    [Fact]
    public void Without_looking_the_names_decide()
    {
        // A server that does not answer; asking it would take seconds.
        Assert.Equal(["Open archive", "Extract files...", "Extract Here", "Extract to \"backup\\\"", "Test archive", "Add to archive...", "Add to \"backup.packit\"", "Add to \"backup (2).zip\""],
            MenuEntry.For([@"\\server\share\backup.zip"], look: false).Select(e => e.Text));
        Assert.Equal("Un-PackIt", Assert.Single(MenuEntry.ForDragged([FolderAt("folder.packit")], look: false)).Text);
    }

    [Fact]
    public void Nothing_selected_gives_no_entries() => Assert.Empty(MenuEntry.For([]));

    [Fact]
    public void Selection_arrives_unchanged_and_the_list_is_deleted()
    {
        // The last name holds half a character pair. Windows allows that, but no text encoding does.
        string[] files = [@"C:\a b\R&D (1), it's 100%.txt", @"\\server\share\ünï 日本 🎉.txt", "C:\\odd \uD83C name"];
        var list = FileList.Save(files);
        Assert.Equal(files, FileList.Take(list));
        Assert.False(File.Exists(list));

        var many = Enumerable.Range(0, 20_000).Select(i => $@"C:\folder\file number {i}.txt").ToArray();
        Assert.Equal(many, FileList.Take(FileList.Save(many)));
    }

    [Fact]
    public void Only_our_own_lists_are_read_and_deleted()
    {
        var other = FileAt("important.txt");
        Assert.Throws<ArgumentException>(() => FileList.Take(other));
        Assert.True(File.Exists(other));
    }
}
