using PackIt.Core;

namespace PackIt;

internal static class Program
{
    /// <summary>
    /// Usage: PackIt.exe [archive], which is also what "Open with" in Explorer calls. The "Send to" menu and PackIt's own
    /// right-click menu put a command before the files: PackIt.exe --command files..., or PackIt.exe --command --list listfile.
    /// </summary>
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        try
        {
            SetColours();
            if (args.Length == 0 && SetupDialog.IsSetup) { SetupDialog.Run(); return; }
            if (args is [Installer.UninstallArgument]) { SetupDialog.Uninstall(); return; }
            var (command, files) = args is [['-', '-', ..] first, .. var rest] ? (first, rest) : ("", args);
            if (files is [FileList.Argument, var list]) files = FileList.Take(list);
            files = [.. files.Select(Path.GetFullPath)];

            // These two do not say what to do. An archive is meant to be opened, and folders or several files to be compressed.
            if (command == SendToMenu.Argument) command = files is [var file] && ArchiveNames.IsArchive(file) && File.Exists(file) ? MenuEntry.Open : MenuEntry.Add;
            else if (command == "") command = files.Length == 0 || (files.Length == 1 && !Directory.Exists(files[0])) ? MenuEntry.Open : MenuEntry.Add;

            if (command == MenuEntry.Open) ShowMainWindow(files.FirstOrDefault());
            else if (files.Length > 0) MenuActions.Run(command, files);
        }
        catch (Exception ex) when (Messages.IsForUser(ex))
        {
            Messages.ShowError(null, ex);
        }
    }

    private static void ShowMainWindow(string? archive)
    {
        MainForm? window = null;
        do
        {
            window = new MainForm(archive, window);
            Application.Run(window);
            SetColours();
        } while (window.Reopen);
        TempFolders.Delete(FilesOnClipboard(), TimeSpan.FromHours(1));
    }

    private static string[] FilesOnClipboard()
    {
        try { return ClipboardFiles.Get(); }
        catch (ArchiveException) { return []; } // in use, so somebody is copying something else
    }

    private static void SetColours() => Application.SetColorMode(Settings.IsDark ? SystemColorMode.Dark : SystemColorMode.Classic);
}
