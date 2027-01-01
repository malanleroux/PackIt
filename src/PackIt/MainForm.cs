using System.Diagnostics;
using PackIt.Core;

namespace PackIt;

internal sealed class MainForm : Form
{
    private static readonly string OpenFilter = $"Archives|{string.Join(';', ArchiveNames.Extensions.Select(e => "*" + e))}|All files|*.*";

    // Opening these from an archive runs code, so ask first.
    private static readonly HashSet<string> Runnable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".scr", ".msi", ".msix", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh",
        ".hta", ".lnk", ".url", ".reg", ".jar", ".pif", ".cpl", ".msc", ".chm", ".iso", ".img", ".vhd", ".vhdx", ".appref-ms",
    };

    private sealed record Row(string Path, string Name, bool IsFolder, long Size, long Packed, DateTime? Modified, string Method, bool Encrypted);

    private readonly ShellIcons _icons = new();
    private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, AllowDrop = true, BorderStyle = BorderStyle.None };
    private readonly Label _hint = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, AllowDrop = true, BackColor = SystemColors.Window, ForeColor = SystemColors.GrayText,
        Text = "Drop files or folders here to pack them\n\nor drop an archive here to open it" };
    private readonly ToolStrip _tools = new() { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(6, 4, 6, 4), Renderer = new ShellIcons.ToolRenderer() };
    private readonly ToolStrip _nav = new() { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(6, 0, 6, 2), Renderer = new ShellIcons.ToolRenderer() };
    private readonly ToolStripLabel _location = new();
    private readonly ToolStripStatusLabel _status = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripItem _add, _extract, _test, _delete, _up;
    private static readonly List<string> TempFolders = [];
    private readonly RightClickMenu _rightClick = RightClickMenu.ForThisUser(), _dragging = RightClickMenu.ForThisUser(forDragging: true);
    private readonly FileType _fileType = FileType.ForThisUser();
    private readonly SendToMenu _sendTo = SendToMenu.ForThisUser();
    private readonly UpdateCheck _updates = UpdateCheck.ForThisUser();
    private readonly ToolStripStatusLabel _update = new() { IsLink = true, Visible = false };

    private string? _archive;
    private string? _password;
    private ArchiveListing? _listing;
    private string _folder = ""; // current folder in the archive: "" or "a/b/"
    private int _sortColumn;
    private bool _sortDescending;
    private bool _updatePending;
    private readonly bool _isDark = Settings.IsDark;
    private (Rectangle Bounds, FormWindowState State) _placement;

    /// <param name="archive">What to open, if anything.</param>
    /// <param name="previous">A window that this one replaces. It continues with the same archive in the same place.</param>
    public MainForm(string? archive, MainForm? previous = null)
    {
        Text = "PackIt";
        Icon = Messages.AppIcon;
        Font = SystemFonts.MessageBoxFont!;
        AutoScaleMode = AutoScaleMode.Font;
        MinimumSize = LogicalToDeviceUnits(new Size(560, 320));
        ClientSize = LogicalToDeviceUnits(new Size(900, 560));
        var screen = Screen.FromPoint(Cursor.Position).WorkingArea;
        Size = new Size(Math.Min(Width, screen.Width), Math.Min(Height, screen.Height));
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;

        var iconSize = LogicalToDeviceUnits(24);
        _tools.ImageScalingSize = new Size(iconSize, iconSize);
        ToolStripItem newZip = new ToolStripDropDownButton("New", ShellIcons.Glyph('\uE710', Color.SeaGreen, iconSize),
            new ToolStripMenuItem("From files...", null, (_, _) => Guard(() => PickFiles(CreateZip))),
            new ToolStripMenuItem("From a folder...", null, (_, _) => Guard(() => PickFolder(CreateZip))));
        var open = Tool("Open", '\uE8E5', Color.DarkGoldenrod, "Open an archive (Ctrl+O)", OpenArchive);
        _extract = Tool("Extract", '\uE896', Color.RoyalBlue, "Extract the selection, or everything (Ctrl+E)", Extract);
        _add = new ToolStripDropDownButton("Add", ShellIcons.Glyph('\uE8F4', Color.SeaGreen, iconSize),
            new ToolStripMenuItem("Files...", null, (_, _) => Guard(() => PickFiles(AddToZip))),
            new ToolStripMenuItem("A folder...", null, (_, _) => Guard(() => PickFolder(AddToZip))));
        _test = Tool("Test", '\uE73E', Color.Teal, "Check the archive for damage", TestArchive);
        _delete = Tool("Delete", '\uE74D', Color.Firebrick, "Delete the selection from the archive (Del)", DeleteSelected);
        var options = Tool("Options", '\uE713', Color.DimGray, "Add PackIt to File Explorer, change its colours, or look for updates", ShowOptions);
        options.Alignment = ToolStripItemAlignment.Right;
        _tools.Items.AddRange([newZip, open, new ToolStripSeparator(), _extract, _add, _delete, _test, options]);
        foreach (ToolStripItem item in _tools.Items)
        {
            item.TextImageRelation = TextImageRelation.ImageAboveText;
            if (item is not ToolStripSeparator) item.Margin = new Padding(2, 0, 6, 0);
        }

        _up = new ToolStripButton("Up", ShellIcons.Glyph('\uE74A', SystemColors.ControlText, LogicalToDeviceUnits(16)), (_, _) => GoUp())
            { DisplayStyle = ToolStripItemDisplayStyle.Image, ToolTipText = "Up one folder (Backspace)" };
        _nav.Items.AddRange([_up, _location]);

        _list.SmallImageList = _icons.Images;
        foreach (var (name, width, align) in new[] { ("Name", 320, HorizontalAlignment.Left), ("Size", 90, HorizontalAlignment.Right),
                     ("Packed", 90, HorizontalAlignment.Right), ("Modified", 140, HorizontalAlignment.Left),
                     ("Type", 130, HorizontalAlignment.Left), ("Method", 120, HorizontalAlignment.Left) })
            _list.Columns.Add(name, LogicalToDeviceUnits(width), align);
        _list.ColumnClick += (_, e) =>
        {
            _sortDescending = e.Column == _sortColumn && !_sortDescending;
            _sortColumn = e.Column;
            ShowFolder();
        };
        _list.ItemActivate += (_, _) => Guard(ActivateItem);
        _list.SelectedIndexChanged += (_, _) => UpdateStateSoon();

        var statusBar = new StatusStrip();
        statusBar.Items.AddRange([_status, _update]);
        if (_isDark) _update.LinkColor = _update.ActiveLinkColor = Color.LightSkyBlue;
        _update.Click += (_, _) => Guard(OfferUpdate);
        ShowUpdate();
        _hint.Font = new Font(Font.FontFamily, Font.Size * 1.3f);
        // Docking is applied from the last control added to the first.
        Controls.AddRange([_list, _hint, _nav, _tools, statusBar]);

        foreach (Control target in new Control[] { _list, _hint })
        {
            target.DragEnter += (_, e) => e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
            target.DragDrop += (_, e) =>
            {
                // Return to the drag source right away; a dialog here would freeze Explorer.
                if (e.Data?.GetData(DataFormats.FileDrop) is string[] files) BeginInvoke(() => Guard(() => HandleDrop(files)));
            };
        }
        if (previous is not null)
        {
            (_archive, _password, _listing, _folder) = (previous._archive, previous._password, previous._listing, previous._folder);
            (_sortColumn, _sortDescending) = (previous._sortColumn, previous._sortDescending);
            StartPosition = FormStartPosition.Manual;
            Load += (_, _) => (Bounds, WindowState) = previous._placement;
        }
        else
        {
            Shown += (_, _) => Start(archive);
        }
        FormClosing += (_, _) => _placement = (WindowState == FormWindowState.Normal ? Bounds : RestoreBounds, WindowState);
        ShowFolder();

        ToolStripButton Tool(string text, char glyph, Color color, string tip, Action action) =>
            new(text, ShellIcons.Glyph(glyph, color, iconSize), (_, _) => Guard(action)) { ToolTipText = tip };
    }

    /// <summary>True if the window closed only to be made again in other colours.</summary>
    public bool Reopen { get; private set; }

    private void Start(string? archive)
    {
        try
        {
            if (_rightClick.Refresh() | _dragging.Refresh() | _fileType.RepairAfterMove()) RightClickMenu.TellExplorer();
            _sendTo.RepairAfterMove();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException) { /* the menus are only a convenience */ }
        LookForUpdate();
        if (archive is not null) Guard(() => Load_(archive));
    }

    /// <summary>Looks in the background, if it is time to. Without a connection there is nothing to tell, and it tries again next time.</summary>
    private async void LookForUpdate()
    {
        if (!_updates.IsDue) return;
        try { await _updates.CheckAsync(); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException) { return; }
        if (!IsDisposed) ShowUpdate();
    }

    private void ShowUpdate()
    {
        var newer = _updates.Newer;
        _update.Visible = newer is not null;
        _update.Text = $"PackIt {newer} is available";
    }

    private void OfferUpdate()
    {
        if (_updates.Newer is { } newer && !Messages.OfferUpdate(this, newer, _updates.Current)) _updates.Skip(newer);
        ShowUpdate();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        Action? action = keyData switch
        {
            Keys.Control | Keys.O => OpenArchive,
            Keys.Control | Keys.E when _extract.Enabled => Extract,
            Keys.Delete when _delete.Enabled => DeleteSelected,
            Keys.Back => GoUp,
            Keys.Control | Keys.A => () => { foreach (ListViewItem i in _list.Items) i.Selected = true; },
            _ => null,
        };
        if (action is null) return base.ProcessCmdKey(ref msg, keyData);
        Guard(action);
        return true;
    }

    // ---- Opening and browsing ----

    private void OpenArchive()
    {
        using var dialog = new OpenFileDialog { Filter = OpenFilter };
        if (dialog.ShowDialog(this) == DialogResult.OK) Load_(dialog.FileName);
    }

    private void Load_(string path, string? password = null)
    {
        ArchiveListing? listing = null;
        if (!PasswordDialog.Retry(ref password, pw => ProgressDialog.Run(this, "Opening", (_, token) => listing = ArchiveReader.List(path, pw, token)), AskPassword)) return;
        var sameArchive = path == _archive;
        (_archive, _password, _listing) = (path, password, listing);
        if (!sameArchive || !_listing!.Items.Any(i => i.Path.StartsWith(_folder, StringComparison.Ordinal))) _folder = "";
        ShowFolder();
    }

    private void ShowFolder()
    {
        _hint.Visible = _listing is null;
        _list.Visible = _listing is not null;
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var row in Sort(RowsInFolder()))
        {
            var (icon, type) = _icons.Get(row.Name, row.IsFolder);
            _list.Items.Add(new ListViewItem([
                row.Name + (row.Encrypted ? " *" : ""),
                row.IsFolder ? "" : FormatSize(row.Size),
                row.IsFolder || row.Packed == 0 ? "" : FormatSize(row.Packed),
                row.Modified?.ToString("g") ?? "", type, row.Method]) { ImageKey = icon, Tag = row });
        }
        _list.EndUpdate();
        _location.Text = _archive is null ? "" : $"{Path.GetFileName(_archive)}  ›  {_folder.TrimEnd('/').Replace("/", "  ›  ")}".TrimEnd(' ', '›');
        Text = _archive is null ? "PackIt" : $"{Path.GetFileName(_archive)} - PackIt";
        UpdateState();
    }

    private IEnumerable<Row> RowsInFolder()
    {
        if (_listing is null) return [];
        var rows = new Dictionary<string, Row>(StringComparer.Ordinal);
        foreach (var item in _listing.Items)
        {
            if (!item.Path.StartsWith(_folder, StringComparison.Ordinal) || item.Path.Length == _folder.Length) continue;
            var slash = item.Path.IndexOf('/', _folder.Length);
            if (slash < 0 && !item.IsDirectory)
            {
                rows[item.Path] = new Row(item.Path, item.Name, false, item.Size, item.CompressedSize, item.Modified, item.Method, item.IsEncrypted);
                continue;
            }
            // Many archives list only files, so folders are worked out from the paths.
            var path = slash < 0 ? item.Path : item.Path[..slash];
            var modified = slash < 0 ? item.Modified : rows.GetValueOrDefault(path)?.Modified;
            rows[path] = new Row(path, path[_folder.Length..], true, 0, 0, modified, "", false);
        }
        return rows.Values;
    }

    private IEnumerable<Row> Sort(IEnumerable<Row> rows)
    {
        Comparison<Row> compare = _sortColumn switch
        {
            1 => (a, b) => a.Size.CompareTo(b.Size),
            2 => (a, b) => a.Packed.CompareTo(b.Packed),
            3 => (a, b) => Nullable.Compare(a.Modified, b.Modified),
            4 => (a, b) => string.Compare(Path.GetExtension(a.Name), Path.GetExtension(b.Name), StringComparison.CurrentCultureIgnoreCase),
            5 => (a, b) => string.CompareOrdinal(a.Method, b.Method),
            _ => (_, _) => 0,
        };
        var sorted = rows.ToList();
        sorted.Sort((a, b) =>
        {
            if (a.IsFolder != b.IsFolder) return a.IsFolder ? -1 : 1;
            var order = compare(a, b);
            if (order == 0) order = string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
            return _sortDescending ? -order : order;
        });
        return sorted;
    }

    private void GoUp()
    {
        if (_folder.Length == 0) return;
        _folder = _folder[..(_folder.LastIndexOf('/', _folder.Length - 2) + 1)];
        ShowFolder();
    }

    private void ActivateItem()
    {
        if (_list.SelectedItems.Count != 1) return;
        var row = (Row)_list.SelectedItems[0].Tag!;
        if (row.IsFolder)
        {
            _folder = row.Path + "/";
            ShowFolder();
            return;
        }
        if (Runnable.Contains(Path.GetExtension(row.Name)) && Messages.Show(this,
                $"{row.Name} can run code on your computer. Open it only if you trust where this archive came from.",
                StockIconId.Warning, "Open", "Cancel") != "Open") return;

        var temp = Directory.CreateTempSubdirectory("PackIt-").FullName;
        TempFolders.Add(temp);
        var result = RunExtract(temp, [row.Path], ExistingFilePolicy.Overwrite);
        if (result is null) return;
        if (result.Errors.Count > 0) { ShowResult(result, ""); return; }
        var file = Directory.EnumerateFiles(temp).First();
        // Edits to this copy are not written back, so make that obvious.
        File.SetAttributes(file, FileAttributes.ReadOnly);
        Process.Start(new ProcessStartInfo(file) { UseShellExecute = true })?.Dispose();
    }

    // ---- Operations ----

    private void HandleDrop(string[] files)
    {
        var canAdd = _listing?.CanModify == true;
        if (canAdd)
        {
            const string add = "Add to this archive", separately = "Open or compress";
            var answer = Messages.Show(this, $"Add {(files.Length == 1 ? Path.GetFileName(files[0]) : $"{files.Length:N0} items")} to {Path.GetFileName(_archive)}, or treat "
                + $"{(files.Length == 1 ? "it" : "them")} separately?", StockIconId.Help, add, separately, "Cancel");
            if (answer == add) AddToZip(files);
            if (answer != separately) return;
        }
        OpenOrCompress(files);
    }

    private void OpenOrCompress(string[] files)
    {
        if (files.Length == 1 && File.Exists(files[0]) && ArchiveNames.IsArchive(files[0]))
            Load_(files[0]);
        else
            CreateZip(files);
    }

    private void PickFiles(Action<string[]> then)
    {
        using var dialog = new OpenFileDialog { Multiselect = true, Filter = "All files|*.*", Title = "Choose files to compress" };
        if (dialog.ShowDialog(this) == DialogResult.OK) then(dialog.FileNames);
    }

    private void PickFolder(Action<string[]> then)
    {
        using var dialog = new FolderBrowserDialog { Multiselect = true, UseDescriptionForTitle = true, Description = "Choose folders to compress" };
        if (dialog.ShowDialog(this) == DialogResult.OK) then(dialog.SelectedPaths);
    }

    private void CreateZip(string[] files)
    {
        if (MenuActions.CreateZip(this, files) is { } zip) Load_(zip.Path, zip.Password);
    }

    private void AddToZip(string[] files)
    {
        using var dialog = new ZipDialog(null, files);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var (path, folder, options) = (_archive!, _folder, dialog.Options);
        if (ProgressDialog.Run(this, "Adding", (p, t) => ZipBuilder.Add(path, files, folder, options, p, t)))
            Load_(path, options.Password ?? _password);
    }

    private void DeleteSelected()
    {
        var paths = SelectedPaths();
        if (paths.Count == 0 || Messages.Show(this,
                $"Permanently delete {(paths.Count == 1 ? $"\"{Path.GetFileName(paths[0])}\"" : $"{paths.Count:N0} items")} from {Path.GetFileName(_archive)}?",
                StockIconId.Warning, "Delete", "Cancel") != "Delete") return;
        var path = _archive!;
        if (ProgressDialog.Run(this, "Deleting", (p, t) => ZipBuilder.Delete(path, paths, p, t))) Load_(path, _password);
    }

    private void Extract()
    {
        var paths = SelectedPaths();
        using var dialog = new ExtractDialog(ArchiveNames.FolderFor(_archive!),
            paths.Count == 0 ? "everything" : paths.Count == 1 ? $"\"{Path.GetFileName(paths[0])}\"" : $"{paths.Count} selected items");
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var result = RunExtract(dialog.Destination, paths.Count == 0 ? null : paths, dialog.Existing);
        if (result is null) return;
        ShowResult(result, $"Extracted {Messages.Count(result.Processed, "file")}" + (result.Skipped > 0 ? $", skipped {result.Skipped:N0}" : ""));
        if (dialog.OpenWhenDone) Process.Start(new ProcessStartInfo(dialog.Destination) { UseShellExecute = true })?.Dispose();
    }

    private OperationResult? RunExtract(string destination, IReadOnlyCollection<string>? paths, ExistingFilePolicy existing)
    {
        OperationResult? result = null;
        var (archive, prefix) = (_archive!, paths is null ? "" : _folder);
        PasswordDialog.Retry(ref _password, pw => ProgressDialog.Run(this, "Extracting",
            (p, t) => result = ArchiveReader.Extract(archive, destination, pw, paths, existing, prefix, p, t, mergeSameFolder: paths is null)), AskPassword);
        return result;
    }

    private void TestArchive()
    {
        OperationResult? result = null;
        var archive = _archive!;
        PasswordDialog.Retry(ref _password, pw => ProgressDialog.Run(this, "Testing", (p, t) => result = ArchiveReader.Test(archive, pw, p, t)), AskPassword);
        if (result is null) return;
        ShowResult(result, $"No problems found in {Messages.Count(result.Processed, "file")}");
        if (result.Errors.Count == 0) Messages.Show(this, _status.Text!, StockIconId.Info);
    }

    private void ShowOptions()
    {
        var now = new Choices(_rightClick.IsEnabled, _dragging.IsEnabled, _sendTo.IsEnabled, _fileType.IsEnabled, _updates.IsEnabled, Settings.DarkMode);
        using var dialog = new OptionsDialog(now, _updates);
        var pressed = dialog.ShowDialog(this);
        ShowUpdate(); // the window has a button to check
        if (pressed != DialogResult.OK || dialog.Chosen == now) return;
        var chosen = dialog.Chosen;

        // Each by itself, so that a problem with one does not stop the others.
        if (chosen.RightClick != now.RightClick) Guard(() => Switch(chosen.RightClick, _rightClick.Enable, _rightClick.Disable));
        if (chosen.Dragging != now.Dragging) Guard(() => Switch(chosen.Dragging, _dragging.Enable, _dragging.Disable));
        if (chosen.SendTo != now.SendTo) Guard(() => Switch(chosen.SendTo, _sendTo.Enable, _sendTo.Disable));
        if (chosen.FileType != now.FileType) Guard(() => Switch(chosen.FileType, _fileType.Enable, _fileType.Disable));
        if (chosen.Updates != now.Updates) Guard(() => _updates.IsEnabled = chosen.Updates);
        ShowUpdate();
        if (chosen with { DarkMode = now.DarkMode, SendTo = now.SendTo, Updates = now.Updates } != now) RightClickMenu.TellExplorer();
        _status.Text = "Your options were saved";

        if (chosen.FileType && !now.FileType && FileType.ProgramInUse() is { } program && !string.Equals(program, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            Messages.Show(this, "You chose another program for .packit files earlier, and Windows keeps to that choice.\n\nTo change it, right-click a .packit file "
                + "in File Explorer, choose Open with > Choose another app, pick PackIt, and choose Always.", StockIconId.Info);

        if (chosen.DarkMode == now.DarkMode) return;
        Settings.DarkMode = chosen.DarkMode;
        FollowColours();

        static void Switch(bool on, Action enable, Action disable) => (on ? enable : disable)();
    }

    /// <summary>Makes the window again if its colours are no longer right. Windows gives a window its colours when it is made.</summary>
    private void FollowColours()
    {
        // While another window is open in front of this one, it waits until this one is used again.
        if (IsDisposed || !CanFocus || Reopen || Settings.IsDark == _isDark) return;
        Reopen = true;
        Close();
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        BeginInvoke(FollowColours);
    }

    protected override void WndProc(ref Message m)
    {
        const int settingChanged = 0x1A;
        base.WndProc(ref m);
        if (m.Msg == settingChanged && IsHandleCreated) BeginInvoke(FollowColours);
    }

    // ---- Helpers ----

    private string? AskPassword(string message) => PasswordDialog.Ask(this, message);

    private void Guard(Action action)
    {
        try { action(); }
        catch (Exception ex) when (Messages.IsForUser(ex)) { Messages.ShowError(this, ex); }
    }

    private void ShowResult(OperationResult result, string success)
    {
        _status.Text = result.Errors.Count == 0 ? success : $"{Messages.Count(result.Errors.Count, "file")} failed";
        if (result.Errors.Count > 0) Messages.ShowProblems(this, result.Errors);
    }

    private List<string> SelectedPaths() => _list.SelectedItems.Cast<ListViewItem>().Select(i => ((Row)i.Tag!).Path).ToList();

    // Selecting everything reports every row by itself, and each time all of them would be counted again.
    private void UpdateStateSoon()
    {
        if (_updatePending || !IsHandleCreated) return;
        _updatePending = true;
        BeginInvoke(() =>
        {
            _updatePending = false;
            UpdateState();
        });
    }

    private void UpdateState()
    {
        var selected = _list.SelectedItems.Count;
        _extract.Enabled = _test.Enabled = _listing is not null;
        _add.Enabled = _listing?.CanModify == true;
        _delete.Enabled = _listing?.CanModify == true && selected > 0;
        _up.Enabled = _folder.Length > 0;
        if (_listing is null) { _status.Text = "Ready"; return; }
        var files = _listing.Items.Where(i => !i.IsDirectory).ToList();
        _status.Text = (selected > 0 ? $"{selected:N0} selected   |   " : "")
            + $"{_listing.Format}   |   {Messages.Count(files.Count, "file")}, {FormatSize(files.Sum(f => f.Size))}"
            + (files.Any(f => f.IsEncrypted) ? "   |   * password protected" : "")
            + (_listing.CanModify ? "" : "   |   read-only format");
    }

    /// <summary>Deletes the copies of files that were opened straight from an archive.</summary>
    public static void DeleteTempFolders()
    {
        foreach (var folder in TempFolders)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(folder, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* still open in another program */ }
        }
    }

    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{bytes} B" : $"{value:0.0} {units[unit]}";
    }
}
