using PackIt.Core;

namespace PackIt;

/// <summary>Shared layout: rows with a label and a control, and buttons below them.</summary>
internal abstract class RowDialog : Form
{
    private readonly TableLayoutPanel _table = new()
    {
        ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill,
    };
    private readonly FlowLayoutPanel _buttons = new() { AutoSize = true, Anchor = AnchorStyles.Right, WrapContents = false, Margin = new Padding(0, 10, 0, 0) };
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

    protected void Finish() => Finish(Ok, Ok, new Button { Text = T("Cancel"), AutoSize = true, DialogResult = DialogResult.Cancel });

    /// <summary>Adds the buttons, from left to right. Escape presses the last one.</summary>
    protected void Finish(Button enter, params Button[] buttons)
    {
        _buttons.Controls.AddRange(buttons);
        Wide(_buttons);
        AcceptButton = enter;
        CancelButton = buttons[^1];
        ActiveControl = enter;
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        FitOn(Screen.FromControl(this).WorkingArea);
    }

    /// <summary>On a small screen with large letters, the rows scroll, so that the buttons stay in sight.</summary>
    internal void FitOn(Rectangle screen)
    {
        if (Height <= screen.Height) return;
        var (active, width, frame) = (ActiveControl, ClientSize.Width, Height - ClientSize.Height);
        SuspendLayout();
        (AutoSize, _table.Dock) = (false, DockStyle.None);
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, WrapContents = false, Padding = new Padding(_table.Padding.Left, 0, _table.Padding.Right, _table.Padding.Bottom) };
        bottom.Controls.Add(_buttons);
        var rows = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        rows.Controls.Add(_table);
        Controls.Add(rows);
        Controls.Add(bottom);
        ClientSize = new Size(width + SystemInformation.VerticalScrollBarWidth, screen.Height - frame);
        ResumeLayout();
        Location = new Point(Math.Clamp(Left, screen.Left, Math.Max(screen.Left, screen.Right - Width)), screen.Top);
        ActiveControl = active;
    }

    protected static Control WithButton(TextBox box, Action browse)
    {
        var panel = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Margin = Padding.Empty };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var button = new Button { Text = T("&Browse..."), AutoSize = true };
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

/// <summary>Options for creating an archive, or for adding to one.</summary>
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
    private readonly ComboBox _split = new();
    private readonly Label _note = new() { AutoSize = true, ForeColor = SystemColors.GrayText };
    private readonly bool _creating;
    private readonly string _extension = ""; // of the archive that the files are added to
    private readonly bool _isProtected;
    private readonly string[] _files;
    private int _chosen; // the type picked by the user, which counts while the name has no extension of its own
    private bool _following;

    /// <summary>For adding files to an archive.</summary>
    public ZipDialog(ArchiveListing archive, string[] files) : this(files, T("Add to archive"), T("Add"), null)
    {
        _extension = archive.Format switch { "7z" => ArchiveNames.SevenZipExtension, "TAR" => ArchiveNames.TarGzExtension, _ => ".zip" };
        _isProtected = archive.Items.Any(i => i.IsEncrypted);
        UpdateState();
    }

    /// <summary>For a new archive.</summary>
    public ZipDialog(string suggestedPath, string[] files) : this(files, T("Create archive"), T("Create"), suggestedPath) { }

    private ZipDialog(string[] files, string title, string okText, string? suggestedPath) : base(title, okText)
    {
        _creating = suggestedPath is not null;
        _files = files;
        _path.Width = _encryption.Width = LogicalToDeviceUnits(380);
        Wide(Plain(T(files.Length, "{0:N0} item selected", "{0:N0} items selected")));
        if (_creating)
        {
            _path.Text = suggestedPath;
            Row(T("&Save as:"), WithButton(_path, Browse));
            _type.Items.AddRange([T("PackIt (.packit): PackIt's own files"), T("Zip (.zip): opens in any zip program"),
                T("7z (.7z): smallest, for 7-Zip and similar programs"), T("TAR.GZ (.tar.gz): for Linux and Mac"), T("Program (.exe): unpacks itself, for people without a zip program")]);
            FollowName();
            Row(T("&File type:"), _type);
            _path.TextChanged += (_, _) => { FollowName(); UpdateState(); };
            // This one also comes when the list is opened and then used with the arrow keys and Tab.
            _type.SelectedIndexChanged += (_, _) => { if (!_following) ChangeType(); UpdateState(); };
        }
        _level.Items.AddRange([T("Store (no compression)"), T("Fast"), T("Normal"), T("Maximum (slowest)")]);
        _level.SelectedIndex = (int)ZipLevel.Normal;
        Row(T("&Method:"), _method);
        Row(T("&Compression:"), _level);
        Row(T("&Password (optional):"), _password);
        Row(T("&Repeat password:"), _repeat);
        Row(T("&Encryption:"), _encryption);
        if (_creating)
        {
            _split.Items.AddRange([T("Do not split"), T("20 MB (for e-mail)"), "100 MB", T("700 MB (for a CD)"), T("4095 MB (for a USB stick with FAT32)"), T("4480 MB (for a DVD)")]);
            _split.SelectedIndex = 0;
            Row(T("Spli&t into files of:"), _split);
        }
        Wide(_note);
        Finish();
        _password.TextChanged += (_, _) => UpdateState();
        UpdateState();
        Ok.Click += (_, _) => Validate_();
    }

    public string ZipPath => _path.Text.Trim();

    private string Extension => _creating ? Extensions[Math.Max(_type.SelectedIndex, 0)] : _extension;
    private bool Is7z => Extension == ArchiveNames.SevenZipExtension;
    private bool IsTar => Extension == ArchiveNames.TarGzExtension;
    private bool IsProgram => Extension == ArchiveNames.ProgramExtension;

    /// <summary>The size of the files to cut the archive into, 0 for one file, or null if something else was typed.</summary>
    private long? PartSize => !_split.Enabled || _split.Text.Trim().Length == 0 || _split.Text == (string?)_split.Items[0] ? 0 : SplitFiles.ParseSize(_split.Text.Split('(')[0]);

    /// <summary>The file to open when it is done: the archive, or the first part of it.</summary>
    public string FirstFile => PartSize > 0 ? SplitFiles.PartName(ZipPath, 1) : ZipPath;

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
        !Is7z && !IsTar && _method.SelectedIndex == 1 ? PackMethod.Zstandard : PackMethod.Deflate,
        PartSize ?? 0, CommandLine.OpenTool);

    /// <summary>Offers only what the chosen file type can do.</summary>
    private void UpdateState()
    {
        Offer(_method, Is7z ? ["LZMA2"] : IsTar ? ["Deflate"] : [T("Deflate: opens everywhere"), T("Zstandard: smaller, but needs a newer program")]);
        Offer(_encryption, Is7z ? [T("AES-256: strong")] : [T("AES-256: strong, but may not open in Windows Explorer"), T("ZipCrypto: weak, but a .zip with it opens everywhere")]);
        // A 7z that exists already has one password for everything, or none.
        var canHavePassword = !IsTar && (_creating || !Is7z);
        if (!canHavePassword) _password.Text = _repeat.Text = "";
        _password.Enabled = canHavePassword;
        _repeat.Enabled = _password.Text.Length > 0;
        _encryption.Enabled = _repeat.Enabled && _encryption.Items.Count > 1;
        if (IsProgram) _split.SelectedIndex = 0;
        _split.Enabled = !IsProgram;
        _note.Text = IsTar ? T("This file type cannot have a password.")
            : Is7z && !_creating ? _isProtected ? T("The files get the password of the archive.") : T("This archive has no password, so the files cannot have one either.")
            : Is7z ? T("A password also hides the file names.")
            : _password.Text.Any(c => c is < ' ' or > '~') ? T("Some other programs only accept passwords of plain letters, digits and signs.")
            : T("File names stay visible even when a password is set.");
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
            Filter = $"{T("PackIt archive")} (*.packit)|*.packit|{T("Zip archive")} (*.zip)|*.zip|{T("7z archive")} (*.7z)|*.7z|{T("TAR.GZ archive")} (*.tar.gz)|*.tar.gz;*.tgz|{T("Program that unpacks itself")} (*.exe)|*.exe",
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
        if (_password.Text.Length > 0 && _password.Text != _repeat.Text) { Reject(T("The passwords do not match.")); return; }
        if (!_creating) return;
        if (!Path.IsPathFullyQualified(ZipPath)) { Reject(T("Enter a full path for the new file.")); return; }
        _path.Text = ArchiveNames.WithZipExtension(ZipPath, Extension);
        if (Directory.Exists(ZipPath)) { Reject(T("That is a folder. Enter a file name.")); return; }
        if (!Directory.Exists(Path.GetDirectoryName(ZipPath))) { Reject(T("That folder does not exist.")); return; }
        if (_files.Contains(Path.GetFullPath(ZipPath), StringComparer.OrdinalIgnoreCase)) { Reject(T("That is one of the files you are packing. Enter another name.")); return; }
        if (PartSize is null) { Reject(T("Enter the size of the parts with a unit, for example 20 MB or 4 GB. The smallest size is 64 KB.")); return; }
        if (File.Exists(FirstFile) && Messages.Show(this, T($"{Path.GetFileName(FirstFile)} already exists. Replace it?"), StockIconId.Warning, T("Replace"), T("Cancel")) != T("Replace"))
            DialogResult = DialogResult.None;
    }
}

internal sealed class ExtractDialog : RowDialog
{
    private readonly TextBox _path = new();
    private readonly ComboBox _existing = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _open = new() { Text = T("&Open the folder when finished"), Checked = true, AutoSize = true };

    public ExtractDialog(string suggestedPath, string what) : base(T("Extract"), T("Extract"))
    {
        _path.Width = LogicalToDeviceUnits(380);
        _path.Text = suggestedPath;
        _existing.Items.AddRange([T("Replace it"), T("Skip the file"), T("Keep both files")]);
        _existing.SelectedIndex = (int)ExistingFilePolicy.KeepBoth;
        Wide(Plain(T($"Extracting {what}")));
        Row(T("Extract &to:"), WithButton(_path, Browse));
        Row(T("If a file &exists:"), _existing);
        Wide(_open);
        Finish();
        Ok.Click += (_, _) => { if (!Path.IsPathFullyQualified(Destination)) Reject(T("Enter a full folder path.")); };
    }

    public string Destination => _path.Text.Trim();
    public ExistingFilePolicy Existing => (ExistingFilePolicy)_existing.SelectedIndex;
    public bool OpenWhenDone => _open.Checked;

    private void Browse()
    {
        using var dialog = new FolderBrowserDialog { UseDescriptionForTitle = true, Description = T("Extract to") };
        if (dialog.ShowDialog(this) == DialogResult.OK) _path.Text = dialog.SelectedPath;
    }
}

/// <summary>Asks for the name of a new folder.</summary>
internal sealed class NameDialog : RowDialog
{
    private readonly TextBox _name = new();

    private NameDialog(string title, string name) : base(title, T("Create"))
    {
        _name.Width = LogicalToDeviceUnits(300);
        _name.Text = name;
        Row(T("&Name:"), _name);
        Finish();
        ActiveControl = _name;
        Ok.Click += (_, _) => { if (!SafePath.IsValidName(Chosen)) Reject(SafePath.InvalidName); };
    }

    private string Chosen => _name.Text.Trim();

    /// <summary>Returns the name, or null if the user gave up.</summary>
    public static string? Ask(IWin32Window owner, string title, string name)
    {
        using var dialog = new NameDialog(title, name);
        return dialog.ShowDialog(owner) == DialogResult.OK ? dialog.Chosen : null;
    }
}

internal sealed class PasswordDialog : RowDialog
{
    private readonly TextBox _password = new() { UseSystemPasswordChar = true };

    public PasswordDialog(string message) : base(T("Password required"), "OK")
    {
        _password.Width = LogicalToDeviceUnits(260);
        Wide(Plain(message));
        Row(T("&Password:"), _password);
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
    private readonly Label _file = new() { Dock = DockStyle.Top, AutoEllipsis = true, UseMnemonic = false, Text = T("Preparing...") };
    private readonly Button _cancel = new() { Text = T("Cancel"), AutoSize = true, Anchor = AnchorStyles.Right };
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
        _file.Text = T("Cancelling...");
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
