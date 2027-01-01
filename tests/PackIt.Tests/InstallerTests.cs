using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace PackIt.Tests;

/// <summary>Installing and uninstalling, in a folder and a registry key of their own.</summary>
[SupportedOSPlatform("windows")]
public sealed class InstallerTests : IDisposable
{
    private const string TestKeys = @"Software\PackIt installer tests";
    private readonly string _root = Directory.CreateTempSubdirectory("packit-setup-").FullName, _keyName = Guid.NewGuid().ToString("N");
    private readonly string _start, _desktop, _folder, _setup;
    private readonly RegistryKey _apps, _classes;

    public InstallerTests()
    {
        _apps = Registry.CurrentUser.CreateSubKey($@"{TestKeys}\{_keyName}\apps");
        _classes = Registry.CurrentUser.CreateSubKey($@"{TestKeys}\{_keyName}\classes");
        _start = Directory.CreateDirectory(Path.Combine(_root, "start")).FullName;
        _desktop = Directory.CreateDirectory(Path.Combine(_root, "desktop")).FullName;
        _folder = Path.Combine(_root, "R&D 100% ünï", "PackIt");
        _setup = Path.Combine(_root, "PackIt-Setup.exe");
        File.WriteAllText(_setup, "version 1");
    }

    public void Dispose()
    {
        _apps.Dispose();
        _classes.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree($@"{TestKeys}\{_keyName}");
        try { Registry.CurrentUser.DeleteSubKey(TestKeys, throwOnMissingSubKey: false); }
        catch (InvalidOperationException) { /* another test is using it */ }
        Others.DeleteFolder(_root);
    }

    private string Program => Path.Combine(_folder, "PackIt.exe");
    private IExplorerOption[] OptionsFor(string exe) =>
        [new RightClickMenu(_classes, Path.Combine(_root, "helper"), [1, 2], exe), new RightClickMenu(_classes, Path.Combine(_root, "helper"), [1, 2], exe, true), new FileType(_classes, exe)];
    private Installer New() => new(_apps, _start, _desktop, OptionsFor);
    private void Install(bool onDesktop = false) => New().Install(_setup, _folder, onDesktop, "notices", "1.0.0");
    private static string[] In(string folder) => Directory.GetFileSystemEntries(folder).Select(f => Path.GetFileName(f)!).Order().ToArray();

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
    public void Installs_and_uninstalls_without_leaving_anything() => OnUiThread(() =>
    {
        Assert.Null(New().InstalledFolder);
        Install(onDesktop: true);
        Assert.Equal(_folder, New().InstalledFolder);
        Assert.Equal(["PackIt.exe", "THIRD-PARTY-NOTICES.md"], In(_folder));
        Assert.Equal(Program, Shortcut.TargetOf(Path.Combine(_start, "PackIt.lnk")));
        Assert.True(New().HasDesktopShortcut(_folder));
        Assert.All(OptionsFor(Program), o => Assert.False(o.IsEnabled)); // setup switches nothing on

        foreach (var option in OptionsFor(Program)) option.Enable();
        Assert.Equal(Program, New().Uninstall());
        Assert.All(OptionsFor(Program), o => Assert.False(o.IsEnabled));
        Assert.Empty(In(_start));
        Assert.Empty(In(_desktop));
        Assert.Empty(_apps.GetSubKeyNames());
        Assert.Equal(["CLSID"], _classes.GetSubKeyNames()); // shared by all programs, so it stays
        Assert.Equal(0, _classes.OpenSubKey("CLSID")!.SubKeyCount);

        Installer.DeleteWhenClosed(Program);
        for (var i = 0; i < 100 && Directory.Exists(_folder); i++) Thread.Sleep(100);
        Assert.False(Directory.Exists(_folder));
    });

    [Fact]
    public void A_new_version_replaces_the_old_one_and_options_follow_the_installed_program() => OnUiThread(() =>
    {
        var portable = Path.Combine(_root, "PackIt.exe");
        File.WriteAllText(portable, "");
        OptionsFor(portable)[0].Enable();
        Install(onDesktop: true);
        File.WriteAllText(_setup, "version 2");
        Install(onDesktop: false);
        Assert.Equal("version 2", File.ReadAllText(Program));
        Assert.Empty(In(_desktop));
        Assert.Equal([Program, null, null], OptionsFor(Program).Select(o => o.Program));
    });

    [Fact]
    public void A_shortcut_that_is_busy_for_a_moment_is_not_a_problem() => OnUiThread(() =>
    {
        Install(onDesktop: true);
        Others.Hold(Path.Combine(_start, "PackIt.lnk"), 400);
        Install(onDesktop: true);
        Others.Hold(Path.Combine(_desktop, "PackIt.lnk"), 400);
        New().Uninstall();
        Assert.Empty(In(_start));
        Assert.Empty(In(_desktop));
    });

    [Fact]
    public void Other_things_stay_when_uninstalling() => OnUiThread(() =>
    {
        Install();
        var other = Path.Combine(_root, "PackIt.exe");
        File.WriteAllText(other, "");
        foreach (var option in OptionsFor(other)) option.Enable();
        Shortcut.Save(Path.Combine(_desktop, "PackIt.lnk"), other, "", "");
        File.WriteAllText(Path.Combine(_folder, "mine.txt"), "");
        Installer.DeleteWhenClosed(New().Uninstall());
        for (var i = 0; i < 100 && File.Exists(Program); i++) Thread.Sleep(100);
        Assert.Equal(["mine.txt"], In(_folder));
        Assert.Equal(["PackIt.lnk"], In(_desktop));
        Assert.All(OptionsFor(other), o => Assert.Equal(other, o.Program));
    });
}
