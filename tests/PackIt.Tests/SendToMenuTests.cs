using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;

namespace PackIt.Tests;

/// <summary>These use a temporary folder, never the real Send to menu of whoever runs them.</summary>
[SupportedOSPlatform("windows")]
public sealed class SendToMenuTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("packit-sendto-").FullName;
    private readonly string _menuFolder;

    public SendToMenuTests()
    {
        _menuFolder = Directory.CreateDirectory(Path.Combine(_root, "SendTo")).FullName;
        File.WriteAllText(Path.Combine(_menuFolder, "Someone else.lnk"), "not ours");
    }

    public void Dispose()
    {
        for (var attempt = 1; ; attempt++)
        {
            try { Directory.Delete(_root, true); return; }
            catch (IOException) when (attempt < 50) { Thread.Sleep(100); } // a virus scanner may still be looking at a file
        }
    }

    private string[] Entries => Directory.GetFiles(_menuFolder).Select(f => Path.GetFileName(f)!).Order().ToArray();

    private string MakeExe(string folder)
    {
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, folder)).FullName, "PackIt.exe");
        File.WriteAllText(path, "");
        return path;
    }

    /// <summary>Reads the shortcut with a different Windows component than the one that wrote it.</summary>
    private (string Target, string Arguments) ReadShortcut()
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        var link = shell.CreateShortcut(Path.Combine(_menuFolder, "PackIt.lnk"));
        return ((string)link.TargetPath, (string)link.Arguments);
    }

    /// <summary>The app uses the shell from a single-threaded apartment, so the tests do too.</summary>
    private static void OnUiThread(Action test)
    {
        Exception? error = null;
        var thread = new Thread(() => { try { test(); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) ExceptionDispatchInfo.Throw(error);
    }

    [Fact]
    public void Turning_it_on_and_off_adds_and_removes_only_our_entry() => OnUiThread(() =>
    {
        var menu = new SendToMenu(_menuFolder, MakeExe("app"));
        Assert.False(menu.IsEnabled);
        menu.Enable();
        menu.Enable(); // harmless when it is already on
        Assert.True(menu.IsEnabled);
        Assert.Equal(["PackIt.lnk", "Someone else.lnk"], Entries);
        menu.Disable();
        menu.Disable(); // harmless when it is already off
        Assert.False(menu.IsEnabled);
        Assert.Equal(["Someone else.lnk"], Entries);
        Assert.Equal("not ours", File.ReadAllText(Path.Combine(_menuFolder, "Someone else.lnk")));
    });

    [Fact]
    public void The_entry_starts_this_copy_and_says_where_the_files_come_from() => OnUiThread(() =>
    {
        var exe = MakeExe("app with spaces");
        new SendToMenu(_menuFolder, exe).Enable();
        Assert.Equal((exe, SendToMenu.Argument), ReadShortcut());
    });

    [Fact]
    public void After_a_move_the_entry_follows_the_program() => OnUiThread(() =>
    {
        var old = MakeExe("old place");
        new SendToMenu(_menuFolder, old).Enable();
        File.Delete(old);
        var moved = MakeExe("new place");
        new SendToMenu(_menuFolder, moved).RepairAfterMove();
        Assert.Equal((moved, SendToMenu.Argument), ReadShortcut());
    });

    [Theory]
    [InlineData("first copy")]
    [InlineData("ünï 日本")]
    public void A_working_entry_is_left_alone(string folder) => OnUiThread(() =>
    {
        new SendToMenu(_menuFolder, MakeExe(folder)).Enable();
        var before = File.ReadAllBytes(Path.Combine(_menuFolder, "PackIt.lnk"));
        new SendToMenu(_menuFolder, MakeExe("second copy")).RepairAfterMove();
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_menuFolder, "PackIt.lnk")));
    });

    [Fact]
    public void It_can_be_turned_off_straight_after_starting_the_app() => OnUiThread(() =>
    {
        var old = MakeExe("old place");
        for (var i = 0; i < 25; i++)
        {
            new SendToMenu(_menuFolder, old).Enable();
            var menu = new SendToMenu(_menuFolder, MakeExe("new place"));
            menu.RepairAfterMove(); // reads the entry
            menu.Disable();         // fails if reading or writing left the file open
            File.Delete(old);
            new SendToMenu(_menuFolder, old).Enable();
            menu.RepairAfterMove(); // reads and rewrites it
            menu.Disable();
            MakeExe("old place");
        }
        Assert.False(File.Exists(Path.Combine(_menuFolder, "PackIt.lnk")));
    });

    [Fact]
    public void A_file_that_is_busy_for_a_moment_is_not_a_problem() => OnUiThread(() =>
    {
        var menu = new SendToMenu(_menuFolder, MakeExe("app"));
        menu.Enable();
        HoldShortcutFor(milliseconds: 400);
        menu.Enable();
        HoldShortcutFor(milliseconds: 400);
        menu.Disable();
        Assert.Equal(["Someone else.lnk"], Entries);
    });

    [Fact]
    public void A_file_that_stays_busy_gives_an_error_the_app_can_show() => OnUiThread(() =>
    {
        var menu = new SendToMenu(_menuFolder, MakeExe("app"));
        menu.Enable();
        using (File.Open(Path.Combine(_menuFolder, "PackIt.lnk"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.ThrowsAny<IOException>(menu.Disable);
            Assert.ThrowsAny<IOException>(menu.Enable);
        }
        Assert.True(menu.IsEnabled);
    });

    /// <summary>Opens the shortcut the way a scanner does: others may read it, but not change or delete it.</summary>
    private void HoldShortcutFor(int milliseconds)
    {
        var file = File.Open(Path.Combine(_menuFolder, "PackIt.lnk"), FileMode.Open, FileAccess.Read, FileShare.Read);
        _ = Task.Delay(milliseconds).ContinueWith(_ => file.Dispose(), TaskScheduler.Default);
    }

    [Fact]
    public void Starting_the_app_never_turns_it_on() => OnUiThread(() =>
    {
        new SendToMenu(_menuFolder, MakeExe("app")).RepairAfterMove();
        Assert.Equal(["Someone else.lnk"], Entries);
    });
}
