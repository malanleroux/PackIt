using System.Runtime.InteropServices;

namespace PackIt;

/// <summary>The options of PackIt.</summary>
internal sealed record Choices(bool RightClick, bool Dragging, bool SendTo, bool FileType, bool Updates, DarkMode DarkMode);

/// <summary>Shows the options, each with an explanation. Nothing changes until the user presses OK.</summary>
internal sealed class OptionsDialog : RowDialog
{
    private readonly CheckBox _rightClick, _dragging, _sendTo, _fileType, _updates;
    private readonly Button _check = new() { Text = "&Check now", AutoSize = true };
    private readonly Label _version = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly UpdateCheck _updateCheck;
    private readonly ComboBox _dark = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private static readonly DarkMode[] DarkModes = [DarkMode.On, DarkMode.Off, DarkMode.System]; // in the order of the list

    public OptionsDialog(Choices now, UpdateCheck updateCheck) : base("Options")
    {
        _updateCheck = updateCheck;
        // Explorer can only load a helper that was made for its own kind of processor. On ARM PCs this program is emulated.
        var canExtendExplorer = RuntimeInformation.OSArchitecture == RuntimeInformation.ProcessArchitecture;
        const string wrongProcessor = "Not available on this PC, because PackIt was made for Intel and AMD processors.";
        var more = Environment.OSVersion.Version.Build >= 22000 ? "under Show more options" : "in the menu"; // from Windows 11 on

        _rightClick = Option("Show PackIt in the &right-click menu", now.RightClick, canExtendExplorer,
            $"Open, extract, test and make archives in File Explorer. Right-click files or folders to find it {more}.", wrongProcessor);
        _dragging = Option("Show \"&Un-PackIt\" when dragging with the right mouse button", now.Dragging, canExtendExplorer,
            "Drag an archive to a folder with the right mouse button, let go, and choose Un-PackIt to extract it there.", wrongProcessor);
        _sendTo = Option("Show PackIt in the \"&Send to\" menu", now.SendTo, true,
            $"Send files to PackIt to pack them, or an archive to open it. Right-click files to find Send to {more}.");
        _fileType = Option("&Open .packit files with PackIt", now.FileType, true, "Double-click a .packit file to open it. The files also get PackIt's icon.");
        _updates = Option("Tell me when there is a &new version", now.Updates, true, UpdatePrivacy);
        _version.Text = $"You have version {updateCheck.Current}";
        _check.Click += async (_, _) => await CheckNow();
        var line = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(LogicalToDeviceUnits(17), 0, 3, 8) };
        line.Controls.AddRange([_check, _version]);
        Wide(line);
        _dark.Items.AddRange(["On", "Off", "System value"]);
        _dark.SelectedIndex = Array.IndexOf(DarkModes, now.DarkMode);
        Row("&Dark mode:", _dark);
        _dark.Anchor = AnchorStyles.Left;
        Wide(Explanation("System value follows the dark mode setting of Windows."));
        Finish();
    }

    public const string UpdatePrivacy = "Once a day, PackIt asks GitHub for the newest version number. It sends nothing about you or your files.";

    private async Task CheckNow()
    {
        _check.Enabled = false;
        _version.Text = "Checking...";
        try
        {
            var newer = await _updateCheck.CheckAsync();
            if (IsDisposed) return;
            _version.Text = newer is null ? $"Version {_updateCheck.Current} is the newest" : $"Version {newer} is available";
            if (newer is not null && !Messages.OfferUpdate(this, newer, _updateCheck.Current)) _updateCheck.Skip(newer);
        }
        catch (HttpRequestException)
        {
            if (!IsDisposed) _version.Text = "Could not reach GitHub. Try again later.";
        }
        catch (Exception ex) when (Messages.IsForUser(ex) && !IsDisposed) { Messages.ShowError(this, ex); }
        if (!IsDisposed) _check.Enabled = true;
    }

    public Choices Chosen => new(_rightClick.Checked, _dragging.Checked, _sendTo.Checked, _fileType.Checked, _updates.Checked, DarkModes[_dark.SelectedIndex]);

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
