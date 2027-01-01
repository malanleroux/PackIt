using PackIt.Core;

namespace PackIt;

/// <summary>Everything PackIt tells or asks the user in a message. Windows' own message boxes stay white in dark mode.</summary>
internal static class Messages
{
    /// <summary>Failures that their message explains well enough. Anything else is a mistake in PackIt and must not be hidden.</summary>
    public static bool IsForUser(Exception ex) =>
        ex is ArchiveException or IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception;

    /// <summary>Shows a message and returns the button that was pressed. Escape presses the last one, and so does Enter in a warning.</summary>
    public static string Show(IWin32Window? owner, string text, StockIconId icon, params string[] buttons)
    {
        using var dialog = new MessageDialog(text, icon, buttons.Length == 0 ? ["OK"] : buttons);
        dialog.ShowOver(owner);
        return dialog.Pressed;
    }

    public static void ShowError(IWin32Window? owner, Exception ex) => Show(owner, ex.Message, StockIconId.Error);

    public static void ShowProblems(IWin32Window? owner, IReadOnlyList<string> problems)
    {
        const int limit = 10;
        var more = problems.Count > limit ? $"\n...and {problems.Count - limit:N0} more" : "";
        Show(owner, $"{Count(problems.Count, "problem")}:\n\n{string.Join("\n", problems.Take(limit))}{more}", StockIconId.Warning);
    }

    /// <summary>Asks what to do with files that are already there. The answer goes for all of them.</summary>
    public static ExistingFilePolicy AskAboutExisting(IWin32Window owner, string file)
    {
        const string keepBoth = "Keep both", replace = "Replace", skip = "Skip";
        return Show(owner, $"{Path.GetFileName(file)} already exists in {Path.GetDirectoryName(file)}\n\n"
            + "What should happen with files that are already there? Keep both gives the extracted ones a number.", StockIconId.Help, keepBoth, replace, skip, "Cancel") switch
        {
            keepBoth => ExistingFilePolicy.KeepBoth,
            replace => ExistingFilePolicy.Overwrite,
            skip => ExistingFilePolicy.Skip,
            _ => throw new OperationCanceledException(),
        };
    }

    /// <summary>Tells about a newer version, and opens the page to download it if the user wants to. Returns false if this version is to be skipped.</summary>
    public static bool OfferUpdate(IWin32Window owner, Version version, Version current)
    {
        const string open = "Open download page", skip = "Skip this version";
        var isInstalled = string.Equals(Installer.ForThisUser().InstalledFolder, Path.GetDirectoryName(Environment.ProcessPath), StringComparison.OrdinalIgnoreCase);
        var answer = Show(owner, $"PackIt {version} is available. You have version {current}.\n\n"
            + (isInstalled ? "Download PackIt-Setup.exe, close PackIt, and run the file." : "Download PackIt.exe, close PackIt, and replace the file you use now.")
            + " Your options stay as they are.", StockIconId.Info, open, skip, "Later");
        if (answer == open) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(UpdateCheck.DownloadPage) { UseShellExecute = true })?.Dispose();
        return answer != skip;
    }

    /// <summary>"1 file", "2 files".</summary>
    public static string Count(int number, string thing) => $"{number:N0} {thing}{(number == 1 ? "" : "s")}";

    /// <summary>Shows a window in front of its owner. Without an owner it is a window of its own, which needs a taskbar button.</summary>
    public static DialogResult ShowOver(this Form window, IWin32Window? owner)
    {
        if (owner is null)
        {
            window.Icon = AppIcon;
            window.ShowInTaskbar = true;
            window.StartPosition = FormStartPosition.CenterScreen;
        }
        return window.ShowDialog(owner);
    }

    public static Icon AppIcon { get; } = LoadIcon();

    private static Icon LoadIcon()
    {
        using var icon = typeof(Messages).Assembly.GetManifestResourceStream("PackIt.ico")!;
        return new Icon(icon);
    }
}

internal sealed class MessageDialog : RowDialog
{
    public MessageDialog(string text, StockIconId icon, string[] buttons) : base("PackIt")
    {
        Pressed = buttons[^1];
        const TextFormatFlags wrapped = TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix;
        var size = TextRenderer.MeasureText(text, Font, new Size(LogicalToDeviceUnits(440), int.MaxValue), wrapped);
        // Ten problems with long paths could otherwise push the buttons off a small screen.
        var highest = Screen.FromPoint(Cursor.Position).WorkingArea.Height * 2 / 3;
        var tooHigh = size.Height > highest;
        if (tooHigh) size = new Size(size.Width + SystemInformation.VerticalScrollBarWidth, highest);
        // A text box, unlike a label, wraps long file names and lets the text be copied.
        var message = new TextBox
        {
            Text = text.ReplaceLineEndings(), Multiline = true, ScrollBars = tooHigh ? ScrollBars.Vertical : ScrollBars.None, ReadOnly = true, TabStop = false, BorderStyle = BorderStyle.None, BackColor = BackColor,
            Size = size + LogicalToDeviceUnits(new Size(12, 4)), Anchor = AnchorStyles.Left, Margin = new Padding(6, 6, 6, 6),
        };
        var picture = new PictureBox
        {
            Image = SystemIcons.GetStockIcon(icon, LogicalToDeviceUnits(32)).ToBitmap(), SizeMode = PictureBoxSizeMode.AutoSize, Anchor = AnchorStyles.Top, Margin = new Padding(3, 3, 9, 3),
        };
        Side(picture, message);
        var all = buttons.Select(b => new Button { Text = b, AutoSize = true, DialogResult = DialogResult.OK }).ToArray();
        foreach (var button in all) button.Click += (_, _) => Pressed = button.Text;
        Finish(icon == StockIconId.Warning ? all[^1] : all[0], all);
    }

    public string Pressed { get; private set; }
}
