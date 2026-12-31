using System.Runtime.Versioning;
using Microsoft.Win32;
using PackIt.Core;

namespace PackIt.Tests;

/// <summary>Turning the menu on and off. These use a registry key and a folder of their own, never the real right-click menu.</summary>
[SupportedOSPlatform("windows")]
public sealed class RightClickMenuTests : IDisposable
{
    private const string TestKeys = @"Software\PackIt tests", Handlers = @"AllFilesystemObjects\shellex\ContextMenuHandlers";
    private readonly string _root = Directory.CreateTempSubdirectory("packit-menu-").FullName;
    private readonly string _keyName = Guid.NewGuid().ToString("N");
    private readonly RegistryKey _classes;
    private readonly string _folder;
    private readonly string _exe;

    public RightClickMenuTests()
    {
        _classes = Registry.CurrentUser.CreateSubKey($@"{TestKeys}\{_keyName}");
        _folder = Path.Combine(_root, "PackIt");
        _exe = MakeExe("app");
    }

    public void Dispose()
    {
        _classes.Dispose();
        using (var all = Registry.CurrentUser.OpenSubKey(TestKeys, writable: true)!) all.DeleteSubKeyTree(_keyName);
        try { Registry.CurrentUser.DeleteSubKey(TestKeys, throwOnMissingSubKey: false); }
        catch (InvalidOperationException) { /* another test run is using it */ }
        Directory.Delete(_root, true);
    }

    private string MakeExe(string folder)
    {
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, folder)).FullName, "PackIt.exe");
        File.WriteAllText(path, "");
        return path;
    }

    private RightClickMenu Menu(string? exe = null, byte version = 1, bool forDragging = false) => new(_classes, _folder, [version, 2, 3], exe ?? _exe, forDragging);

    private string? Value(string key, string? name = null)
    {
        using var opened = _classes.OpenSubKey(key);
        return opened?.GetValue(name) as string;
    }

    private string? Id => Value($@"{Handlers}\PackIt");
    private string? Helper => Value($@"CLSID\{Id}\InprocServer32");
    private string? Program => Value($@"CLSID\{Id}", MenuEntry.ProgramValue);
    private string[] Files => Directory.Exists(_folder) ? Directory.GetFiles(_folder) : [];

    [Fact]
    public void Turning_it_on_registers_the_helper_and_turning_it_off_leaves_nothing()
    {
        var menu = Menu();
        Assert.False(menu.IsEnabled);

        menu.Enable();
        Assert.True(menu.IsEnabled);
        Assert.Null(Value($@"CLSID\{Id}", MenuEntry.DraggingValue));
        Assert.Equal("Apartment", Value($@"CLSID\{Id}\InprocServer32", "ThreadingModel"));
        Assert.Equal(_exe, Program);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Helper!));

        menu.Disable();
        Assert.False(menu.IsEnabled);
        Assert.Equal(["CLSID"], _classes.GetSubKeyNames());
        Assert.Empty(_classes.OpenSubKey("CLSID")!.GetSubKeyNames());
        Assert.False(Directory.Exists(_folder));
        menu.Disable(); // twice does no harm
    }

    [Fact]
    public void Dragging_has_its_own_switch_but_shares_the_helper()
    {
        const string onFolders = @"Directory\shellex\DragDropHandlers\PackIt", onDrives = @"Drive\shellex\DragDropHandlers\PackIt";
        var (menu, dragging) = (Menu(), Menu(forDragging: true));
        menu.Enable();
        Assert.False(dragging.IsEnabled);
        dragging.Enable();
        var id = Value(onFolders);
        Assert.NotEqual(Id, id);
        Assert.Equal(id, Value(onDrives));
        Assert.Equal(_exe, Value($@"CLSID\{id}", MenuEntry.ProgramValue));
        Assert.NotNull(Value($@"CLSID\{id}", MenuEntry.DraggingValue));

        menu.Disable();
        Assert.True(dragging.IsEnabled);
        Assert.Single(Files);
        menu.Refresh();
        Assert.Single(Files);

        menu.Enable();
        dragging.Disable();
        Assert.True(menu.IsEnabled);
        Assert.Null(_classes.OpenSubKey("Directory"));
        Assert.Null(_classes.OpenSubKey("Drive"));
        Assert.Equal([Helper!], Files);

        dragging.Enable();
        Menu(version: 2).Refresh();
        Assert.Equal(2, Files.Length); // the other one still uses the old version
        Menu(version: 2, forDragging: true).Refresh();
        Assert.Equal([Helper!], Files);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Registration_of_an_earlier_version_does_not_stay_behind(bool turnOff)
    {
        const string oldId = "{4679EDFF-E3C3-4A3F-BD63-776D04FC9C8C}";
        _classes.CreateSubKey($@"{Handlers}\PackIt").SetValue(null, oldId);
        _classes.CreateSubKey($@"CLSID\{oldId}").SetValue(MenuEntry.ProgramValue, _exe);
        _classes.CreateSubKey($@"CLSID\{oldId}\InprocServer32").SetValue(null, "old.dll");
        Assert.True(Menu().IsEnabled);

        if (turnOff) Menu().Disable();
        else Assert.True(Menu().Refresh());
        Assert.DoesNotContain(oldId, _classes.OpenSubKey("CLSID")!.GetSubKeyNames());
        Assert.Equal(turnOff ? 0 : 1, _classes.OpenSubKey("CLSID")!.SubKeyCount);
        Assert.False(Menu().Refresh()); // nothing left to change
    }

    [Theory]
    [InlineData("")]
    [InlineData("{8f3b1c52-0000-4000-8000-000000000001}")]
    public void Damaged_entry_never_makes_it_delete_registrations_of_others(string id)
    {
        _classes.CreateSubKey($@"{Handlers}\PackIt").SetValue(null, id);
        _classes.CreateSubKey(@"CLSID\{8f3b1c52-0000-4000-8000-000000000001}").SetValue(null, "theirs");
        Menu().Enable();
        Menu().Disable();
        Assert.Equal("theirs", Value(@"CLSID\{8f3b1c52-0000-4000-8000-000000000001}"));
    }

    [Fact]
    public void Entries_and_files_of_others_are_left_alone()
    {
        _classes.CreateSubKey($@"{Handlers}\Other").SetValue(null, "theirs");
        _classes.CreateSubKey(@"CLSID\{theirs}").SetValue(null, "theirs");
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "something else.txt"), "");

        Menu().Enable();
        Menu().Disable();

        Assert.Equal(["Other"], _classes.OpenSubKey(Handlers)!.GetSubKeyNames());
        Assert.Equal("theirs", Value($@"{Handlers}\Other"));
        Assert.Equal("theirs", Value(@"CLSID\{theirs}"));
        Assert.Equal(["something else.txt"], Files.Select(f => Path.GetFileName(f)));
    }

    [Fact]
    public void Entry_follows_PackIt_when_it_is_moved_but_not_to_a_second_copy()
    {
        Menu().Enable();
        var copy = MakeExe("copy");
        Menu(copy, version: 9).Refresh();
        Assert.Equal(_exe, Program);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Helper!));

        File.Delete(_exe);
        Menu(copy, version: 9).Refresh();
        Assert.Equal(copy, Program);
        Assert.Equal([9, 2, 3], File.ReadAllBytes(Helper!));
        Assert.Equal([Helper!], Files);
    }

    [Fact]
    public void New_version_replaces_the_helper_even_while_Explorer_uses_the_old_one()
    {
        Menu(version: 1).Enable();
        var (old, oldId) = (Helper!, Id);
        using (File.OpenRead(old))
        {
            Menu(version: 2).Refresh();
            Assert.NotEqual(old, Helper);
            Assert.NotEqual(oldId, Id); // with the same id, Explorer would not load the new one
            Assert.Equal([2, 2, 3], File.ReadAllBytes(Helper!));
            Assert.True(File.Exists(old));
        }
        Menu(version: 2).Enable();
        Assert.Equal([Helper!], Files);
    }

    [Fact]
    public void Helper_still_in_use_when_turned_off_is_deleted_later()
    {
        Menu().Enable();
        using (File.OpenRead(Helper!))
        {
            Menu().Disable();
            Assert.False(Menu().IsEnabled);
            Assert.Single(Files);
        }
        Menu().Refresh();
        Assert.False(Directory.Exists(_folder));
        Assert.False(Menu().IsEnabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Missing_or_damaged_helper_is_repaired(bool missing)
    {
        Menu().Enable();
        if (missing) File.Delete(Helper!);
        else File.WriteAllText(Helper!, "damaged");
        if (missing) Menu().Refresh();
        else Menu().Enable();
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Helper!));
    }
}
