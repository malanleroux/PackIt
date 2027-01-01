using PackIt.Core;

namespace PackIt;

/// <summary>Shared layout: rows with a label and a control, and buttons below them.</summary>
internal abstract class RowDialog : Form
{
    private readonly TableLayoutPanel _table = new()
    {
        ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill,
    };
    protected readonly Button Ok = new() { AutoSize = true, DialogResult = DialogResult.OK };

    protected RowDialog(string title, string okText = "OK")
    {
        Text = title;
        Font = SystemFonts.MessageBoxFont!;
        AutoScaleMode = AutoScaleMode.Font;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Ok.Text = okText;
        _table.Padding = new Padding(LogicalToDeviceUnits(12));
        Controls.Add(_table);
    }

    protected void Row(string label, Control control)
    {
        _table.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 6, 12, 6) });
        control.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        control.AccessibleName = label.Replace("&", "").TrimEnd(':');
        _table.Controls.Add(control);
    }

    protected void Side(Control left, Control right) => _table.Controls.AddRange([left, right]);

    /// <summary>A line of text as it is. In other labels, an "&" underlines the next letter.</summary>
    protected Label Plain(string text) => new() { Text = text, UseMnemonic = false, AutoSize = true, MaximumSize = new Size(LogicalToDeviceUnits(480), 0), Margin = new Padding(3, 0, 3, 8) };

    /// <summary>Small print below an option.</summary>
    protected Label Explanation(string text)
    {
        var about = Plain(text);
        about.ForeColor = SystemColors.GrayText;
        about.Margin = new Padding(LogicalToDeviceUnits(20), 2, 3, 8);
        return about;
    }

    protected void Wide(Control control)
    {
        _table.Controls.Add(control);
        _table.SetColumnSpan(control, 2);
    }

    protected void Finish() => Finish(Ok, Ok, new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel });

    /// <summary>Adds the buttons, from left to right. Escape presses the last one.</summary>
    protected void Finish(Button enter, params Button[] buttons)
    {
        var panel = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Right, WrapContents = false, Margin = new Padding(0, 10, 0, 0) };
        panel.Controls.AddRange(buttons);
        Wide(panel);
        AcceptButton = enter;
        CancelButton = buttons[^1];
        ActiveControl = enter;
    }

    protected static Control WithButton(TextBox box, Action browse)
    {
        var panel = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Margin = Padding.Empty };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var button = new Button { Text = "&Browse...", AutoSize = true };
        button.Click += (_, _) => browse();
        box.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        panel.Controls.Add(box);
        panel.Controls.Add(button);
        return panel;
    }

    protected void Reject(string message)
    {
        Messages.Show(this, message, StockIconId.Warning);
        DialogResult = DialogResult.None;
    }
}

/// <summary>Options for creating an archive, or for adding to a zip when no output path is given.</summary>
internal sealed class ZipDialog : RowDialog
{
    private static readonly string[] Extensions = ArchiveNames.NewExtensions; // the first is the default
    private readonly TextBox _path = new();
    private readonly ComboBox _type = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _method = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _level = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _password = new() { UseSystemPasswordChar = true };
    private readonly TextBox _repeat = new() { UseSystemPasswordChar = true };
    private readonly ComboBox _encryption = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label _note = new() { AutoSize = true, ForeColor = SystemColors.GrayText };
    private readonly bool _creating;
    private readonly string[] _files;
    private int _chosen; // the type picked by the user, which counts while the name has no extension of its own
    private bool _following;

    public ZipDialog(string? suggestedPath, string[] files) : base(suggestedPath is null ? "Add to archive" : "Create archive", suggestedPath is null ? "Add" : "Create")
    {
        _creating = suggestedPath is not null;
        _files = files;
        _path.Width = _encryption.Width = LogicalToDeviceUnits(380);
        Wide(Plain(Messages.Count(files.Length, "item") + " selected"));
        if (_creating)
        {
            _path.Text = suggestedPath;
            Row("&Save as:", WithButton(_path, Browse));
            _type.Items.AddRange(["PackIt (.packit): PackIt's own files", "Zip (.zip): opens in any zip program",
                "7z (.7z): smallest, for 7-Zip and similar programs", "TAR.GZ (.tar.gz): for Linux and Mac"]);
            FollowName();
            Row("&File type:", _type);
            _path.TextChanged += (_, _) => { FollowName(); UpdateState(); };
            // This one also comes when the list is opened and then used with the arrow keys and Tab.
            _type.SelectedIndexChanged += (_, _) => { if (!_following) ChangeType(); UpdateState(); };
        }
        _level.Items.AddRange(["Store (no compression)", "Fast", "Normal", "Maximum (slowest)"]);
        _level.SelectedIndex = (int)ZipLevel.Normal;
        Row("&Method:", _method);
        Row("&Compression:", _level);
        Row("&Password (optional):", _password);
        Row("&Repeat password:", _repeat);
        Row("&Encryption:", _encryption);
        Wide(_note);
        Finish();
        _password.TextChanged += (_, _) => UpdateState();
        UpdateState();
        Ok.Click += (_, _) => Validate_();
    }

    public string ZipPath => _path.Text.Trim();

    private string Extension => Extensions[Math.Max(_type.SelectedIndex, 0)];
    private bool Is7z => _creating && Extension == ArchiveNames.SevenZipExtension;
    private bool IsTar => _creating && Extension == ArchiveNames.TarGzExtension;

    /// <summary>Shows the type that belongs to a typed extension. While there is none, that is the chosen type.</summary>
    private void FollowName()
    {
        var typed = Array.IndexOf(Extensions, ArchiveNames.NewExtensionOf(ZipPath));
        _following = true;
        _type.SelectedIndex = typed >= 0 ? typed : _chosen;
        _following = false;
    }

    /// <summary>Gives the name the extension of the type that was picked in the list.</summary>
    private void ChangeType()
    {
        _chosen = _type.SelectedIndex;
        var path = ArchiveNames.ChangeZipExtension(ZipPath, Extension);
        if (path != ZipPath) _path.Text = SafePath.MakeUnique(path, Path.Exists);
    }

    public ZipOptions Options => new((ZipLevel)_level.SelectedIndex, _password.Text.Length == 0 ? null : _password.Text,
        _encryption.SelectedIndex == 1 ? ZipEncryptionMethod.ZipCrypto : ZipEncryptionMethod.Aes256,
        !Is7z && !IsTar && _method.SelectedIndex == 1 ? PackMethod.Zstandard : PackMethod.Deflate);

    /// <summary>Offers only what the chosen file type can do.</summary>
    private void UpdateState()
    {
        Offer(_method, Is7z ? ["LZMA2"] : IsTar ? ["Deflate"] : ["Deflate: opens everywhere", "Zstandard: smaller, but needs a newer program"]);
        Offer(_encryption, Is7z ? ["AES-256: strong"] : ["AES-256: strong, but may not open in Windows Explorer", "ZipCrypto: weak, but a .zip with it opens everywhere"]);
        if (IsTar) _password.Text = _repeat.Text = "";
        _password.Enabled = !IsTar;
        _repeat.Enabled = _password.Text.Length > 0;
        _encryption.Enabled = _repeat.Enabled && _encryption.Items.Count > 1;
        _note.Text = IsTar ? "This file type cannot have a password, and files cannot be added later."
            : Is7z ? "A password also hides the file names. Files cannot be added later."
            : "File names stay visible even when a password is set.";
    }

    private static void Offer(ComboBox list, string[] choices)
    {
        if (!list.Items.Cast<string>().SequenceEqual(choices))
        {
            list.Items.Clear();
            list.Items.AddRange(choices);
            list.SelectedIndex = 0;
        }
        list.Enabled = choices.Length > 1;
    }

    private void Browse()
    {
        using var dialog = new SaveFileDialog
        {
            // Windows would only look at the last part of ".tar.gz", so the extension is added afterwards.
            Filter = "PackIt archive (*.packit)|*.packit|Zip archive (*.zip)|*.zip|7z archive (*.7z)|*.7z|TAR.GZ archive (*.tar.gz)|*.tar.gz;*.tgz",
            FilterIndex = Array.IndexOf(Extensions, Extension) + 1, AddExtension = false, OverwritePrompt = false,
        };
        try { dialog.InitialDirectory = Path.GetDirectoryName(ZipPath); dialog.FileName = Path.GetFileName(ZipPath); }
        catch (ArgumentException) { }
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var before = Extension;
        _chosen = Math.Clamp(dialog.FilterIndex - 1, 0, Extensions.Length - 1);
        // Another type in the list changes the extension, unless the user also typed a new one.
        _path.Text = Extensions[_chosen] != before && ArchiveNames.NewExtensionOf(dialog.FileName) == before
            ? ArchiveNames.ChangeZipExtension(dialog.FileName, Extensions[_chosen])
            : ArchiveNames.WithZipExtension(dialog.FileName, Extensions[_chosen]);
        FollowName(); // also when the name stayed the same
    }

    private void Validate_()
    {
        if (_password.Text.Length > 0 && _password.Text != _repeat.Text) { Reject("The passwords do not match."); return; }
        if (!_creating) return;
        if (!Path.IsPathFullyQualified(ZipPath)) { Reject("Enter a full path for the new file."); return; }
        _path.Text = ArchiveNames.WithZipExtension(ZipPath, Extension);
        if (Directory.Exists(ZipPath)) { Reject("That is a folder. Enter a file name."); return; }
        if (!Directory.Exists(Path.GetDirectoryName(ZipPath))) { Reject("That folder does not exist."); return; }
        if (_files.Contains(Path.GetFullPath(ZipPath), StringComparer.OrdinalIgnoreCase)) { Reject("That is one of the files you are packing. Enter another name."); return; }
        if (File.Exists(ZipPath) && Messages.Show(this, $"{Path.GetFileName(ZipPath)} already exists. Replace it?", StockIconId.Warning, "Replace", "Cancel") != "Replace")
            DialogResult = DialogResult.None;
    }
}

internal sealed class ExtractDialog : RowDialog
{
    private readonly TextBox _path = new();
    private readonly ComboBox _existing = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _open = new() { Text = "&Open the folder when finished", Checked = true, AutoSize = true };

    public ExtractDialog(string suggestedPath, string what) : base("Extract", "Extract")
    {
        _path.Width = LogicalToDeviceUnits(380);
        _path.Text = suggestedPath;
        _existing.Items.AddRange(["Replace it", "Skip the file", "Keep both files"]);
        _existing.SelectedIndex = (int)ExistingFilePolicy.KeepBoth;
        Wide(Plain($"Extracting {what}"));
        Row("Extract &to:", WithButton(_path, Browse));
        Row("If a file &exists:", _existing);
        Wide(_open);
        Finish();
        Ok.Click += (_, _) => { if (!Path.IsPathFullyQualified(Destination)) Reject("Enter a full folder path."); };
    }

    public string Destination => _path.Text.Trim();
    public ExistingFilePolicy Existing => (ExistingFilePolicy)_existing.SelectedIndex;
    public bool OpenWhenDone => _open.Checked;

    private void Browse()
    {
        using var dialog = new FolderBrowserDialog { UseDescriptionForTitle = true, Description = "Extract to" };
        if (dialog.ShowDialog(this) == DialogResult.OK) _path.Text = dialog.SelectedPath;
    }
}

internal sealed class PasswordDialog : RowDialog
{
    private readonly TextBox _password = new() { UseSystemPasswordChar = true };

    public PasswordDialog(string message) : base("Password required", "OK")
    {
        _password.Width = LogicalToDeviceUnits(260);
        Wide(Plain(message));
        Row("&Password:", _password);
        Finish();
        ActiveControl = _password;
    }

    /// <summary>Returns the password, or null if the user gave up.</summary>
    public static string? Ask(IWin32Window? owner, string message)
    {
        using var dialog = new PasswordDialog(message);
        return dialog.ShowOver(owner) == DialogResult.OK ? dialog._password.Text : null;
    }

    /// <summary>Runs an action, asking for a password for as long as one is needed. False if the user gave up.</summary>
    public static bool Retry(ref string? password, Func<string?, bool> action, Func<string, string?> ask)
    {
        while (true)
        {
            try { return action(password); }
            catch (ArchivePasswordException ex)
            {
                if (ask(ex.Message) is not { } answer) return false;
                password = answer;
            }
        }
    }
}

/// <summary>Runs work on a background thread while showing progress and a Cancel button.</summary>
internal sealed class ProgressDialog : Form
{
    // Two bars, because in dark mode a bar that changes its style turns white.
    private readonly ProgressBar _waiting = NewBar(ProgressBarStyle.Marquee), _bar = NewBar(ProgressBarStyle.Continuous);
    private readonly Label _file = new() { Dock = DockStyle.Top, AutoEllipsis = true, UseMnemonic = false, Text = "Preparing..." };
    private readonly Button _cancel = new() { Text = "Cancel", AutoSize = true, Anchor = AnchorStyles.Right };
    private readonly CancellationTokenSource _cts = new();
    private bool _finished;
    private Exception? _error;

    private ProgressDialog(string title, Action<ProgressDialog, IProgress<ProgressInfo>, CancellationToken> work)
    {
        Text = title;
        Font = SystemFonts.MessageBoxFont!;
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = LogicalToDeviceUnits(new Size(460, 116));
        Padding = new Padding(LogicalToDeviceUnits(12));
        _file.Height = LogicalToDeviceUnits(28);
        _waiting.Height = _bar.Height = LogicalToDeviceUnits(22);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        Opacity = 0; // stays invisible if the work is done in a moment
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true };
        bottom.Controls.Add(_cancel);
        _bar.Visible = false;
        Controls.AddRange([_waiting, _bar, _file, bottom]);
        CancelButton = _cancel;
        _cancel.Click += (_, _) => Cancel();
        FormClosing += (_, e) =>
        {
            if (_finished) return;
            e.Cancel = true; // close only once the worker has stopped and cleaned up
            Cancel();
        };
        Shown += async (_, _) =>
        {
            var progress = new Progress<ProgressInfo>(Report);
            var job = Task.Run(() => work(this, progress, _cts.Token));
            if (await Task.WhenAny(job, Task.Delay(300)) != job) Opacity = 1;
            try { await job; }
            catch (Exception ex) { _error = ex; }
            _finished = true;
            Close();
        };
    }

    private static ProgressBar NewBar(ProgressBarStyle style) => new()
    {
        Dock = DockStyle.Top, Maximum = 1000, Style = style,
        ForeColor = Color.MediumSeaGreen, // only used in dark mode; otherwise Windows picks the colour
    };

    private void Cancel()
    {
        _cts.Cancel();
        _cancel.Enabled = false;
        _file.Text = "Cancelling...";
    }

    private void Report(ProgressInfo info)
    {
        if (_finished || _cts.IsCancellationRequested) return;
        _file.Text = info.CurrentFile;
        if (info.BytesTotal <= 0) return;
        (_waiting.Visible, _bar.Visible) = (false, true);
        _bar.Value = (int)Math.Clamp(info.BytesDone * 1000.0 / info.BytesTotal, 0, 1000);
    }

    /// <summary>Returns false if cancelled. Any other failure is rethrown.</summary>
    public static bool Run(IWin32Window? owner, string title, Action<IProgress<ProgressInfo>, CancellationToken> work) =>
        Run(owner, title, (_, progress, token) => work(progress, token));

    /// <summary>The same, for work that uses the window to ask or tell something along the way.</summary>
    public static bool Run(IWin32Window? owner, string title, Action<ProgressDialog, IProgress<ProgressInfo>, CancellationToken> work)
    {
        using var dialog = new ProgressDialog(title, work);
        dialog.ShowOver(owner);
        if (dialog._error is OperationCanceledException) return false;
        if (dialog._error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(dialog._error);
        return true;
    }

    /// <summary>Lets the work put a question to the user. Returns once it is answered.</summary>
    public T Ask<T>(Func<IWin32Window, T> question) => Invoke(() => question(this));

    public void Tell(Action<IWin32Window> message) => Invoke(() => message(this));

    public void SetTitle(string title) => Invoke(() => Text = title);

    protected override void Dispose(bool disposing)
    {
        if (disposing) _cts.Dispose();
        base.Dispose(disposing);
    }
}
