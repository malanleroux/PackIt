using System.Diagnostics;

namespace PackIt;

/// <summary>What the setup file shows. It is PackIt.exe itself under another name.</summary>
internal sealed class SetupDialog : RowDialog
{
    private readonly TextBox _folder = new();
    private readonly CheckBox _desktop = new() { Text = T("Put a shortcut on the &desktop"), AutoSize = true, Margin = new Padding(3, 8, 3, 3) };
    private readonly CheckBox _updates = new() { Text = T("Tell me when there is a &new version"), AutoSize = true, Margin = new Padding(3, 8, 3, 3) };
    private readonly UpdateCheck _updateCheck = UpdateCheck.ForThisUser();
    private readonly Installer _installer;

    private SetupDialog(Installer installer) : base(T("PackIt Setup"), installer.InstalledFolder is null ? T("&Install") : T("&Update"))
    {
        _installer = installer;
        var installed = installer.InstalledFolder;
        _folder.Width = LogicalToDeviceUnits(380);
        _folder.Text = installed ?? Installer.DefaultFolder;
        _folder.ReadOnly = installed is not null;
        _desktop.Checked = installed is not null && installer.HasDesktopShortcut(installed);
        Wide(Plain(installed is null
            ? T($"This installs PackIt {Application.ProductVersion.Split('+')[0]} for your own Windows account. It adds PackIt to the Start menu.")
            : T($"PackIt is installed already. This replaces it by version {Application.ProductVersion.Split('+')[0]}. Your options stay as they are.")));
        Row(T("&Folder:"), installed is null ? WithButton(_folder, Browse) : _folder);
        Wide(_desktop);
        _updates.Checked = _updateCheck.IsEnabled;
        _updates.AccessibleDescription = OptionsDialog.UpdatePrivacy;
        Wide(_updates);
        Wide(Explanation(OptionsDialog.UpdatePrivacy));
        Finish();
        Ok.Click += (_, _) => Install();
    }

    /// <summary>Whether this program was started as the setup file.</summary>
    public static bool IsSetup => Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Contains("setup", StringComparison.OrdinalIgnoreCase);

    public static void Run()
    {
        using var dialog = new SetupDialog(Installer.ForThisUser());
        if (dialog.ShowOver(null) != DialogResult.OK) return;
        string open = T("Open PackIt");
        if (Messages.Show(null, T("PackIt is installed. You can find it in the Start menu.\n\nTo see PackIt in File Explorer when you right-click files, open it and choose Options."),
                StockIconId.Info, open, T("Close")) == open)
            Process.Start(Path.Combine(dialog.Folder, Installer.ProgramName)).Dispose();
    }

    public static void Uninstall()
    {
        var installer = Installer.ForThisUser();
        if (installer.InstalledFolder is null) throw new IOException(T("PackIt is not installed."));
        string uninstall = T("Uninstall");
        if (Messages.Show(null, T("Do you want to uninstall PackIt?\n\nYour archives stay where they are."), StockIconId.Help, uninstall, T("Cancel")) != uninstall) return;
        var program = installer.Uninstall();
        Settings.Delete();
        TempFolders.DeleteOld(all: true);
        RightClickMenu.TellExplorer();
        Messages.Show(null, T("PackIt was uninstalled."), StockIconId.Info);
        Installer.DeleteWhenClosed(program);
    }

    private string Folder => Path.TrimEndingDirectorySeparator(_folder.Text.Trim());

    private void Browse()
    {
        using var dialog = new FolderBrowserDialog { UseDescriptionForTitle = true, Description = T("Install PackIt in") };
        if (dialog.ShowDialog(this) == DialogResult.OK) _folder.Text = Path.Combine(dialog.SelectedPath, "PackIt");
    }

    private void Install()
    {
        if (!Path.IsPathFullyQualified(Folder)) { Reject(T("Enter a full folder path.")); return; }
        UseWaitCursor = true;
        try
        {
            using var notices = new StreamReader(typeof(SetupDialog).Assembly.GetManifestResourceStream(Installer.NoticesName)!);
            _installer.Install(Environment.ProcessPath!, Path.GetFullPath(Folder), _desktop.Checked, notices.ReadToEnd(), Application.ProductVersion.Split('+')[0]);
            _updateCheck.IsEnabled = _updates.Checked;
            RightClickMenu.TellExplorer();
        }
        catch (UnauthorizedAccessException) { Reject(T("Windows does not let you change that folder. Choose another one, such as the one that was suggested.")); }
        catch (Exception ex) when (Messages.IsForUser(ex) || ex is System.Runtime.InteropServices.COMException) { Reject(ex.Message); }
        finally { UseWaitCursor = false; }
    }
}
