using PackIt.Core;
using System.Runtime.InteropServices;

namespace PackIt;

/// <summary>The options of PackIt.</summary>
internal sealed record Choices(bool RightClick, bool Dragging, bool SendTo, bool FileType, bool CommandLine, bool Updates, DarkMode DarkMode, string? Language);

/// <summary>Shows the options, each with an explanation. Nothing changes until the user presses OK.</summary>
internal sealed class OptionsDialog : RowDialog
{
    private readonly CheckBox _rightClick, _dragging, _sendTo, _fileType, _commandLine, _updates;
    private readonly Button _check = new() { Text = T("&Check now"), AutoSize = true };
    private readonly Label _version = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly UpdateCheck _updateCheck;
    private readonly ComboBox _dark = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _language = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private static readonly DarkMode[] DarkModes = [DarkMode.On, DarkMode.Off, DarkMode.System]; // in the order of the list

    public OptionsDialog(Choices now, UpdateCheck updateCheck) : base(T("Options"))
    {
        _updateCheck = updateCheck;
        // Explorer can only load a helper that was made for its own kind of processor. There is a PackIt for each kind.
        var canExtendExplorer = RuntimeInformation.OSArchitecture == RuntimeInformation.ProcessArchitecture;
        var wrongProcessor = T("Not available, because this is the PackIt for Intel and AMD processors. Download the one for ARM PCs instead.");
        var more = Environment.OSVersion.Version.Build >= 22000 ? T("under Show more options") : T("in the menu"); // from Windows 11 on

        _rightClick = Option(T("Show PackIt in the &right-click menu"), now.RightClick, canExtendExplorer,
            T($"Open, extract, test and make archives in File Explorer. Right-click files or folders to find it {more}."), wrongProcessor);
        _dragging = Option(T("Show \"&Un-PackIt\" when dragging with the right mouse button"), now.Dragging, canExtendExplorer,
            T("Drag an archive to a folder with the right mouse button, let go, and choose Un-PackIt to extract it there."), wrongProcessor);
        _sendTo = Option(T("Show PackIt in the \"&Send to\" menu"), now.SendTo, true,
            T($"Send files to PackIt to pack them, or an archive to open it. Right-click files to find Send to {more}."));
        _fileType = Option(T("&Open .packit files with PackIt"), now.FileType, true, T("Double-click a .packit file to open it. The files also get PackIt's icon."));
        _commandLine = Option(T("Let me use PackIt in a &terminal"), now.CommandLine, true, T("Type packit in a new terminal window to see what it can do. For scripts, and for people who like to type."));
        _updates = Option(T("Tell me when there is a &new version"), now.Updates, true, UpdatePrivacy);
        _version.Text = T($"You have version {updateCheck.Current}");
        _check.Click += async (_, _) => await CheckNow();
        var line = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(LogicalToDeviceUnits(17), 0, 3, 8) };
        line.Controls.AddRange([_check, _version]);
        Wide(line);
        _dark.Items.AddRange([T("On"), T("Off"), T("System value")]);
        _dark.SelectedIndex = Array.IndexOf(DarkModes, now.DarkMode);
        Row(T("&Dark mode:"), _dark);
        _dark.Anchor = AnchorStyles.Left;
        Wide(Explanation(T("System value follows the dark mode setting of Windows.")));
        _language.Items.Add(T("Same as Windows"));
        foreach (var (_, name) in Texts.Languages) _language.Items.Add(name); // each in its own language, so that everyone can find theirs
        _language.SelectedIndex = Array.FindIndex(Texts.Languages, l => l.Code == now.Language) + 1;
        Row(T("&Language:"), _language);
        _language.Anchor = AnchorStyles.Left;
        _language.Width = _dark.Width = LogicalToDeviceUnits(200);
        Finish();
    }

    public static string UpdatePrivacy => T("Once a day, PackIt asks GitHub for the newest version number. It sends nothing about you or your files.");

    private async Task CheckNow()
    {
        _check.Enabled = false;
        _version.Text = T("Checking...");
        try
        {
            var newer = await _updateCheck.CheckAsync();
            if (IsDisposed) return;
            _version.Text = newer is null ? T($"Version {_updateCheck.Current} is the newest") : T($"Version {newer} is available");
            if (newer is not null && !Messages.OfferUpdate(this, newer, _updateCheck.Current)) _updateCheck.Skip(newer);
        }
        catch (HttpRequestException)
        {
            if (!IsDisposed) _version.Text = T("Could not reach GitHub. Try again later.");
        }
        catch (Exception ex) when (Messages.IsForUser(ex) && !IsDisposed) { Messages.ShowError(this, ex); }
        if (!IsDisposed) _check.Enabled = true;
    }

    public Choices Chosen => new(_rightClick.Checked, _dragging.Checked, _sendTo.Checked, _fileType.Checked, _commandLine.Checked, _updates.Checked, DarkModes[_dark.SelectedIndex],
        _language.SelectedIndex == 0 ? null : Texts.Languages[_language.SelectedIndex - 1].Code);

    private CheckBox Option(string text, bool isOn, bool isAvailable, string explanation, string? otherwise = null)
    {
        // What is on already can always be switched off.
        var box = new CheckBox { Text = text, Checked = isOn, Enabled = isAvailable || isOn, AutoSize = true, Margin = new Padding(3, 6, 3, 0) };
        var about = Explanation(isAvailable ? explanation : otherwise!);
        box.AccessibleDescription = about.Text;
        Wide(box);
        Wide(about);
        return box;
    }
}
