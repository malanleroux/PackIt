using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using PackIt.Core;

namespace PackIt;

/// <summary>Something in Windows that starts PackIt.exe and that the user can switch on and off.</summary>
internal interface IExplorerOption
{
    bool IsEnabled { get; }

    /// <summary>The PackIt.exe that it starts, or null if it is off.</summary>
    string? Program { get; }

    void Enable();
    void Disable();
}

/// <summary>
/// Installs PackIt for this user only, so no administrator rights are needed: one folder, a shortcut in the Start menu, and an entry
/// in Windows' list of installed apps.
/// </summary>
/// <param name="apps">The registry key that holds the list of installed apps.</param>
/// <param name="optionsFor">Gives the options for a PackIt.exe at a certain place.</param>
[SupportedOSPlatform("windows")]
internal sealed class Installer(RegistryKey apps, string startMenu, string desktop, Func<string, IExplorerOption[]> optionsFor)
{
    public const string UninstallArgument = "--uninstall", ProgramName = "PackIt.exe", NoticesName = "THIRD-PARTY-NOTICES.md";

    private const string AppKey = "PackIt", ShortcutName = "PackIt.lnk", FolderValue = "InstallLocation";

    private readonly string _startShortcut = Path.Combine(startMenu, ShortcutName), _desktopShortcut = Path.Combine(desktop, ShortcutName);

    public static Installer ForThisUser() => new(
        Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
        Environment.GetFolderPath(Environment.SpecialFolder.Programs, Environment.SpecialFolderOption.Create),
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        exe => [RightClickMenu.ForThisUser(false, exe), RightClickMenu.ForThisUser(true, exe), SendToMenu.ForThisUser(exe), FileType.ForThisUser(exe), CommandLine.ForThisUser(exe)]);

    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "PackIt");

    /// <summary>The folder PackIt is installed in, or null if it is not installed.</summary>
    public string? InstalledFolder
    {
        get
        {
            using var app = apps.OpenSubKey(AppKey);
            return app?.GetValue(FolderValue) as string;
        }
    }

    public bool HasDesktopShortcut(string folder) => PointsTo(_desktopShortcut, Path.Combine(folder, ProgramName));

    /// <summary>Installs PackIt, or replaces an installed one by this version.</summary>
    public void Install(string setup, string folder, bool onDesktop, string notices, string version)
    {
        var program = Path.Combine(folder, ProgramName);
        if (string.Equals(setup, program, StringComparison.OrdinalIgnoreCase)) throw new IOException(T("Choose another folder than the one that the setup is in."));
        ThrowIfOpen(program);
        Directory.CreateDirectory(folder);

        // Copied as plain bytes. File.Copy would also copy the mark of a downloaded file, and Windows would warn at every start.
        var unfinished = program + ".new";
        try
        {
            using (var from = File.OpenRead(setup))
            using (var to = File.Create(unfinished)) from.CopyTo(to);
            BusyFile.Retry(() => File.Move(unfinished, program, overwrite: true));
        }
        catch
        {
            File.Delete(unfinished);
            throw;
        }
        File.WriteAllText(Path.Combine(folder, NoticesName), notices);

        Shortcut.Save(_startShortcut, program, "", T("Pack and unpack files"));
        if (onDesktop) Shortcut.Save(_desktopShortcut, program, "", T("Pack and unpack files"));
        else DeleteOurs(_desktopShortcut, program);

        // What is on already, perhaps for a copy that was used before, goes on with the installed program.
        foreach (var option in optionsFor(program).Where(o => o.IsEnabled)) option.Enable();

        using var app = apps.CreateSubKey(AppKey);
        app.SetValue("DisplayName", "PackIt");
        app.SetValue("DisplayVersion", version);
        app.SetValue("Publisher", "PackIt");
        app.SetValue("DisplayIcon", program);
        app.SetValue(FolderValue, folder);
        app.SetValue("UninstallString", $"\"{program}\" {UninstallArgument}");
        app.SetValue("EstimatedSize", (int)(new FileInfo(program).Length / 1024), RegistryValueKind.DWord);
        app.SetValue("NoModify", 1, RegistryValueKind.DWord);
        app.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    /// <summary>
    /// Removes everything that belongs to the installed PackIt, except the program itself, which may be the one that is running.
    /// What belongs to another copy stays. Returns the path of the program.
    /// </summary>
    public string Uninstall()
    {
        var folder = InstalledFolder ?? throw new IOException(T("PackIt is not installed."));
        var program = Path.Combine(folder, ProgramName);
        ThrowIfOpen(program);
        var options = optionsFor(program);
        foreach (var option in options.Where(o => string.Equals(o.Program, program, StringComparison.OrdinalIgnoreCase))) option.Disable();
        options.OfType<RightClickMenu>().FirstOrDefault()?.RemoveLeftovers();
        DeleteOurs(_startShortcut, program);
        DeleteOurs(_desktopShortcut, program);
        File.Delete(Path.Combine(folder, NoticesName));
        apps.DeleteSubKeyTree(AppKey);
        return program;
    }

    /// <summary>
    /// Deletes the program as soon as it is closed, and its folder if nothing else is in it. A running program cannot delete itself,
    /// so Windows' command line does it.
    /// </summary>
    public static void DeleteWhenClosed(string program)
    {
        // The names go through variables, because they may hold characters that mean something on a command line.
        const string attempts = "for /l %i in (1,1,30) do @(del /q \"%PACKIT_EXE%\" 2>nul & if not exist \"%PACKIT_EXE%\" (rmdir \"%PACKIT_DIR%\" 2>nul & exit) else ping -n 2 127.0.0.1 >nul)";
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /c \"{attempts}\"")
        {
            CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory,
        };
        start.Environment["PACKIT_EXE"] = program;
        start.Environment["PACKIT_DIR"] = Path.GetDirectoryName(program);
        Process.Start(start)?.Dispose();
    }

    private static void ThrowIfOpen(string program)
    {
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(program)))
        {
            using (process)
            {
                try
                {
                    if (process.Id != Environment.ProcessId && string.Equals(process.MainModule?.FileName, program, StringComparison.OrdinalIgnoreCase))
                        throw new IOException(T("PackIt is still open. Close all its windows and try again."));
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { /* it just closed, or belongs to someone else */ }
            }
        }
    }

    private static bool PointsTo(string shortcut, string program)
    {
        try { return File.Exists(shortcut) && string.Equals(Shortcut.TargetOf(shortcut), program, StringComparison.OrdinalIgnoreCase); }
        catch (COMException) { return false; }
    }

    private static void DeleteOurs(string shortcut, string program)
    {
        if (PointsTo(shortcut, program)) Shortcut.Delete(shortcut);
    }
}
