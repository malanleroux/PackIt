using System.Runtime.Versioning;
using Microsoft.Win32;
using PackIt.Core;

namespace PackIt.Tests;

/// <summary>PackIt's own .packit files. The registration uses a registry key of its own, never the real one.</summary>
[SupportedOSPlatform("windows")]
public sealed class FileTypeTests : IDisposable
{
    private const string TestKeys = @"Software\PackIt file type tests";
    private readonly string _root = Directory.CreateTempSubdirectory("packit-type-").FullName;
    private readonly string _keyName = Guid.NewGuid().ToString("N");
    private readonly RegistryKey _classes;
    private readonly string _exe;

    public FileTypeTests()
    {
        _classes = Registry.CurrentUser.CreateSubKey($@"{TestKeys}\{_keyName}");
        _exe = Path.Combine(_root, "PackIt.exe");
        File.WriteAllText(_exe, "");
    }

    public void Dispose()
    {
        _classes.Dispose();
        using (var all = Registry.CurrentUser.OpenSubKey(TestKeys, writable: true)!) all.DeleteSubKeyTree(_keyName);
        try { Registry.CurrentUser.DeleteSubKey(TestKeys, throwOnMissingSubKey: false); }
        catch (InvalidOperationException) { /* another test run is using it */ }
        Directory.Delete(_root, true);
    }

    private string? Value(string key)
    {
        using var opened = _classes.OpenSubKey(key);
        return opened?.GetValue(null) as string;
    }

    [Fact]
    public void Turning_it_on_registers_the_type_and_turning_it_off_leaves_nothing()
    {
        var type = new FileType(_classes, _exe);
        Assert.False(type.IsEnabled);
        type.Enable();
        Assert.True(type.IsEnabled);
        Assert.Equal($"\"{_exe}\" \"%1\"", Value(Value(".packit") + @"\shell\open\command"));

        type.Disable();
        Assert.False(type.IsEnabled);
        Assert.Empty(_classes.GetSubKeyNames());
        type.Disable(); // twice does no harm
    }

    [Fact]
    public void Another_programs_choice_is_left_alone()
    {
        _classes.CreateSubKey(".packit").SetValue(null, "theirs");
        new FileType(_classes, _exe).Disable();
        Assert.Equal("theirs", Value(".packit"));
    }

    [Fact]
    public void Follows_PackIt_when_it_is_moved()
    {
        new FileType(_classes, _exe).Enable();
        var moved = Path.Combine(_root, "Moved.exe");
        Assert.False(new FileType(_classes, moved).RepairAfterMove());
        Assert.Contains(_exe, Value(@"PackIt.Archive\shell\open\command"));
        File.Move(_exe, moved);
        Assert.True(new FileType(_classes, moved).RepairAfterMove());
        Assert.Contains(moved, Value(@"PackIt.Archive\shell\open\command"));
    }

    [Fact]
    public void PackIt_file_is_a_zip_that_can_be_changed_and_extracted()
    {
        var (first, second, archive) = (Path.Combine(_root, "a.txt"), Path.Combine(_root, "b.txt"), Path.Combine(_root, "files.packit"));
        File.WriteAllText(first, "one");
        File.WriteAllText(second, "two");
        ZipBuilder.Create(archive, [first]);
        ZipBuilder.Add(archive, [second]);
        Assert.True(ArchiveReader.List(archive).CanModify);
        using (var zip = System.IO.Compression.ZipFile.OpenRead(archive)) Assert.Equal(["a.txt", "b.txt"], zip.Entries.Select(e => e.FullName).Order());

        var target = Path.Combine(_root, "out");
        Assert.Equal(2, ArchiveReader.Extract(archive, target).Processed);
        Assert.Equal("two", File.ReadAllText(Path.Combine(target, "b.txt")));
    }
}
