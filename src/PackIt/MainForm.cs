using System.Diagnostics;
using System.Runtime.InteropServices;
using PackIt.Core;

namespace PackIt;

internal sealed class MainForm : Form
{
    private static string OpenFilter => $"{T("Archives")}|{string.Join(';', ArchiveNames.Extensions.Select(e => "*" + e))}|{T("All files")}|*.*";

    // Opening these from an archive runs code, so ask first.
    private static readonly HashSet<string> Runnable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".scr", ".msi", ".msix", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh",
        ".hta", ".lnk", ".url", ".reg", ".jar", ".pif", ".cpl", ".msc", ".chm", ".iso", ".img", ".vhd", ".vhdx", ".appref-ms",
    };

    private readonly ShellIcons _icons = new();
    // Virtual: it asks only for the lines that can be seen, so a hundred thousand files are no problem.
    private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, VirtualMode = true, FullRowSelect = true, HideSelection = false, AllowDrop = true, BorderStyle = BorderStyle.None };
    private readonly ColumnHeader _folderColumn = new() { Text = T("Folder") };
    private readonly Label _hint = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, AllowDrop = true, BackColor = SystemColors.Window, ForeColor = SystemColors.GrayText,
        Text = T("Drop files or folders here to pack them\n\nor drop an archive here to open it") };
    private readonly SplitContainer _split = new() { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel2, TabStop = false };
    private readonly PreviewPane _preview = new() { Dock = DockStyle.Fill };
    private readonly ToolStrip _tools = new() { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(6, 4, 6, 4), Renderer = new ShellIcons.ToolRenderer() };
    private readonly ToolStrip _nav = new() { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(6, 0, 6, 2), Renderer = new ShellIcons.ToolRenderer(), CanOverflow = false };
    private readonly ToolStripLabel _location = new() { AutoToolTip = false };
    private readonly ToolStripTextBox _search = new() { Alignment = ToolStripItemAlignment.Right, BorderStyle = BorderStyle.FixedSingle, AccessibleName = T("Search in this archive") };
    private readonly System.Windows.Forms.Timer _searchSoon = new() { Interval = 200 };
    private readonly ToolStripStatusLabel _status = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripItem _add, _extract, _test, _delete, _up;
    private readonly ToolStripButton _showPreview;
    private readonly ContextMenuStrip _menu = new() { Renderer = new ShellIcons.ToolRenderer() };
    private readonly RightClickMenu _rightClick = RightClickMenu.ForThisUser(), _dragging = RightClickMenu.ForThisUser(forDragging: true);
    private readonly FileType _fileType = FileType.ForThisUser();
    private readonly SendToMenu _sendTo = SendToMenu.ForThisUser();
    private readonly CommandLine _commandLine = CommandLine.ForThisUser();
    private readonly UpdateCheck _updates = UpdateCheck.ForThisUser();
    private readonly ToolStripStatusLabel _update = new() { IsLink = true, Visible = false };

    private string? _archive;
    private string? _password;
    private ArchiveListing? _listing;
    private IReadOnlyList<Row> _rows = [];
    private string _folder = ""; // current folder in the archive: "" or "a/b/"
    private string _found = ""; // what the list shows the results of, or "" if it shows the folder
    private int _sortColumn;
    private bool _sortDescending;
    private bool _updatePending, _isRenaming, _isDraggingOut;
    private string? _previewed;
    private bool _isChanging;
    private readonly bool _isDark = Settings.IsDark;
    private readonly string _language = Texts.Language;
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
        ToolStripItem newZip = new ToolStripDropDownButton(T("New"), ShellIcons.Glyph('\uE710', Color.SeaGreen, iconSize),
            new ToolStripMenuItem(T("From files..."), null, (_, _) => Guard(() => PickFiles(CreateZip))),
            new ToolStripMenuItem(T("From a folder..."), null, (_, _) => Guard(() => PickFolder(CreateZip))));
        var open = Tool(T("Open"), '\uE8E5', Color.DarkGoldenrod, T("Open an archive (Ctrl+O)"), OpenArchive);
        _extract = Tool(T("Extract"), '\uE896', Color.RoyalBlue, T("Extract the selection, or everything (Ctrl+E)"), Extract);
        _add = new ToolStripDropDownButton(T("Add"), ShellIcons.Glyph('\uE8F4', Color.SeaGreen, iconSize),
            new ToolStripMenuItem(T("Files..."), null, (_, _) => Guard(() => PickFiles(AddToZip))),
            new ToolStripMenuItem(T("A folder..."), null, (_, _) => Guard(() => PickFolder(AddToZip))),
            new ToolStripMenuItem(T("An empty folder..."), null, (_, _) => Guard(MakeFolder)) { ShortcutKeyDisplayString = $"{T("Ctrl")}+{T("Shift")}+N" });
        _test = Tool(T("Test"), '\uE73E', Color.Teal, T("Check the archive for damage"), TestArchive);
        _delete = Tool(T("Delete"), '\uE74D', Color.Firebrick, T("Delete the selection from the archive (Del)"), DeleteSelected);
        var options = Tool(T("Options"), '\uE713', Color.DimGray, T("Add PackIt to File Explorer, change its colours, or look for updates"), ShowOptions);
        _showPreview = Tool(T("Preview"), '\uE7B3', Color.MediumPurple, T("Show the selected picture or text beside the list"), SwitchPreview);
        options.Alignment = _showPreview.Alignment = ToolStripItemAlignment.Right;
        _tools.Items.AddRange([newZip, open, new ToolStripSeparator(), _extract, _add, _delete, _test, options, _showPreview]);
        foreach (ToolStripItem item in _tools.Items)
        {
            item.TextImageRelation = TextImageRelation.ImageAboveText;
            if (item is not ToolStripSeparator) item.Margin = new Padding(2, 0, 6, 0);
        }

        _up = new ToolStripButton(T("Up"), ShellIcons.Glyph('\uE74A', SystemColors.ControlText, LogicalToDeviceUnits(16)), (_, _) => GoUp())
            { DisplayStyle = ToolStripItemDisplayStyle.Image, ToolTipText = T("Up one folder (Backspace)") };
        _search.TextBox.PlaceholderText = T("Search (Ctrl+F)");
        _search.Size = LogicalToDeviceUnits(new Size(200, 23));
        _search.TextChanged += (_, _) => { _searchSoon.Stop(); _searchSoon.Start(); };
        _searchSoon.Tick += (_, _) => Search();
        _search.KeyDown += (_, e) =>
        {
            if (e.KeyCode is not (Keys.Enter or Keys.Down)) return;
            e.SuppressKeyPress = true;
            Search();
            FocusList();
        };
        _nav.Items.AddRange([_up, _location, _search]);
        _nav.SizeChanged += (_, _) => ShowLocation();

        _list.SmallImageList = _icons.Images;
        foreach (var (name, width, align) in new[] { (T("Name"), 320, HorizontalAlignment.Left), (T("Size"), 90, HorizontalAlignment.Right),
                     (T("Packed"), 90, HorizontalAlignment.Right), (T("Modified"), 140, HorizontalAlignment.Left),
                     (T("Type"), 130, HorizontalAlignment.Left), (T("Method"), 120, HorizontalAlignment.Left) })
            _list.Columns.Add(name, LogicalToDeviceUnits(width), align);
        _list.ColumnClick += (_, e) =>
        {
            _sortDescending = e.Column == _sortColumn && !_sortDescending;
            _sortColumn = e.Column;
            ShowRows();
        };
        // While the list gets shorter, Windows can still ask for a line that is gone.
        _list.RetrieveVirtualItem += (_, e) => e.Item = ToItem(e.ItemIndex < _rows.Count ? _rows[e.ItemIndex] : Row.None);
        _list.SearchForVirtualItem += (_, e) => e.Index = FindByStart(e.Text ?? "", e.StartIndex);
        _list.ItemActivate += (_, _) => Guard(ActivateItem);
        _list.SelectedIndexChanged += (_, _) => UpdateStateSoon();
        _list.VirtualItemsSelectionRangeChanged += (_, _) => UpdateStateSoon();
        _list.BeforeLabelEdit += (_, _) => _isRenaming = true;
        _list.AfterLabelEdit += AfterRenaming;
        _list.ItemDrag += (_, _) => Guard(DragOut);
        _list.ContextMenuStrip = _menu;
        _menu.Opening += (_, e) => e.Cancel = !FillMenu();

        var statusBar = new StatusStrip();
        statusBar.Items.AddRange([_status, _update]);
        if (_isDark) _update.LinkColor = _update.ActiveLinkColor = Color.LightSkyBlue;
        _update.Click += (_, _) => Guard(OfferUpdate);
        ShowUpdate();
        _hint.Font = new Font(Font.FontFamily, Font.Size * 1.3f);
        _split.Panel1.Controls.Add(_list);
        _split.Panel2.Controls.Add(_preview);
        // Docking is applied from the last control added to the first.
        Controls.AddRange([_split, _hint, _nav, _tools, statusBar]);
        Load += (_, _) => SetUpPreview();

        foreach (Control target in new Control[] { _list, _hint })
        {
            target.DragEnter += (_, e) => e.Effect = !_isDraggingOut && e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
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
        ShowRows();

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
            _commandLine.Refresh();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException) { /* the menus are only a convenience */ }
        Task.Run(() => TempFolders.DeleteOld());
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
        _update.Text = T($"PackIt {newer} is available");
    }

    private void OfferUpdate()
    {
        if (_updates.Newer is { } newer && !Messages.OfferUpdate(this, newer, _updates.Current)) _updates.Skip(newer);
        ShowUpdate();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // In a text box these keys are for the text. The one that changes a name belongs to the list, not to this program.
        var isTyping = _isRenaming || FromHandle(GetFocus()) is TextBoxBase;
        Action? action = keyData switch
        {
            Keys.Control | Keys.O => OpenArchive,
            Keys.Control | Keys.F when _listing is not null => _search.Focus,
            Keys.Escape when !_isRenaming && (_search.Focused || _found.Length > 0) => EndSearch,
            _ when isTyping => null,
            Keys.Control | Keys.E when _extract.Enabled => Extract,
            Keys.Control | Keys.C when _list.SelectedIndices.Count > 0 => CopySelected,
            Keys.Control | Keys.V when ClipboardFiles.Any => Paste,
            Keys.Control | Keys.Shift | Keys.N when CanChange => MakeFolder,
            Keys.F2 when CanChange => StartRenaming,
            Keys.Delete when _delete.Enabled => DeleteSelected,
            Keys.Back => GoUp,
            Keys.Control | Keys.A => SelectAll,
            _ => null,
        };
        if (action is null) return base.ProcessCmdKey(ref msg, keyData);
        Guard(action);
        return true;
    }

    /// <summary>The menu of the right mouse button, and of the key for it. False if there is nothing to put in it.</summary>
    private bool FillMenu()
    {
        _menu.Items.Clear();
        if (_listing is null) return false;
        var rows = SelectedRows();
        if (rows is [var only])
        {
            Add(T("Open"), ActivateItem, T("Enter"));
            if (_found.Length > 0) Add(T("Show in its folder"), () => ShowInFolder(only), "");
        }
        Add(rows.Count > 0 ? T("Extract...") : T("Extract everything..."), Extract, T("Ctrl") + "+E");
        if (rows.Count > 0) Add(T("Copy"), CopySelected, T("Ctrl") + "+C");
        if (!CanChange) return true;
        _menu.Items.Add(new ToolStripSeparator());
        if (rows.Count == 0)
        {
            Add(T("New folder..."), MakeFolder, $"{T("Ctrl")}+{T("Shift")}+N");
            if (ClipboardFiles.Any) Add(T("Paste"), Paste, T("Ctrl") + "+V");
        }
        if (rows.Count == 1) Add(T("Rename"), StartRenaming, "F2");
        if (rows.Count > 0) Add(T("Delete"), DeleteSelected, T("Del"));
        return true;

        void Add(string text, Action action, string key) => _menu.Items.Add(new ToolStripMenuItem(text, null, (_, _) => Guard(action)) { ShortcutKeyDisplayString = key });
    }

    // ---- Opening and browsing ----

    private bool CanChange => _listing?.CanModify == true;

    private void OpenArchive()
    {
        using var dialog = new OpenFileDialog { Filter = OpenFilter };
        if (dialog.ShowDialog(this) == DialogResult.OK) Load_(dialog.FileName);
    }

    /// <param name="select">The path of an item to select afterwards.</param>
    private void Load_(string path, string? password = null, string? select = null)
    {
        ArchiveListing? listing = null;
        try
        {
            if (!PasswordDialog.Retry(ref password, pw => ProgressDialog.Run(this, T("Opening"), (_, token) => listing = ArchiveReader.List(path, pw, token)), AskPassword)) return;
        }
        catch (ArchiveException ex)
        {
            if (Repairing.Offer(this, path, ex.Message) is { } repaired) Load_(repaired);
            return;
        }
        var isSame = path == _archive;
        (_archive, _password, _listing, _previewed) = (path, password, listing, null);
        if (!isSame) (_search.Text, _found) = ("", "");
        if (!isSame || !_listing!.Items.Any(i => i.Path.StartsWith(_folder, StringComparison.Ordinal))) _folder = "";
        ShowRows(select);
    }

    private void ShowRows(string? select = null)
    {
        _rows = _listing is null ? [] : Rows.Sort(_found.Length > 0 ? Rows.Matching(_listing.Items, _found) : Rows.InFolder(_listing.Items, _folder), _sortColumn, _sortDescending);
        _hint.Visible = _listing is null;
        _split.Visible = _listing is not null;
        _list.SelectedIndices.Clear();
        ShowFolderColumn(_found.Length > 0);
        _list.VirtualListSize = _rows.Count;
        _list.Invalidate();
        var index = select is null ? -1 : _rows.ToList().FindIndex(r => r.Path == select);
        if (index >= 0) _list.SelectedIndices.Add(index);
        if (_rows.Count > 0) _list.EnsureVisible(Math.Max(0, index));
        if (index >= 0) _list.FocusedItem = _list.Items[index];
        ShowLocation();
        Text = _archive is null ? "PackIt" : $"{Path.GetFileName(_archive)} - PackIt";
        UpdateState();
    }

    private ListViewItem ToItem(Row row)
    {
        var (icon, type) = _icons.Get(row.Name, row.IsFolder);
        return new ListViewItem([row.Name, row.IsFolder ? "" : FormatSize(row.Size), row.IsFolder || row.Packed == 0 ? "" : FormatSize(row.Packed),
            FormatTime(row.Modified), type, row.Method, row.Folder.Replace("/", " › ")]) { ImageIndex = _icons.Images.Images.IndexOfKey(icon) };
    }

    /// <summary>Results come from different folders, so then there is a column that tells from which.</summary>
    private void ShowFolderColumn(bool isSearch)
    {
        if (isSearch == _list.Columns.Contains(_folderColumn)) return;
        if (!isSearch)
        {
            _list.Columns.Remove(_folderColumn);
            if (_sortColumn == Rows.Folder) (_sortColumn, _sortDescending) = (Rows.Name, false);
            return;
        }
        _folderColumn.Width = LogicalToDeviceUnits(220);
        _list.Columns.Add(_folderColumn);
        _folderColumn.DisplayIndex = 1;
    }

    /// <summary>Shows where in the archive this is. If that is too long, the folders in the middle make room.</summary>
    private void ShowLocation()
    {
        const string between = "  ›  ";
        if (_archive is null) { _location.Text = ""; return; }
        if (_found.Length > 0) { _location.Text = T($"Search results in {Path.GetFileName(_archive)}"); return; }
        List<string> parts = [Path.GetFileName(_archive), .. _folder.Split('/', StringSplitOptions.RemoveEmptyEntries)];
        _location.ToolTipText = string.Join(between, parts);
        var space = _nav.DisplayRectangle.Width - _up.Width - _search.Width - LogicalToDeviceUnits(24);
        while (parts.Count > 2 && TextRenderer.MeasureText(string.Join(between, parts), _nav.Font).Width > space)
        {
            if (parts[1] != "…") parts[1] = "…";
            else if (parts.Count > 3) parts.RemoveAt(2);
            else break;
        }
        _location.Text = string.Join(between, parts);
    }

    private void GoUp()
    {
        if (_found.Length > 0) { EndSearch(); return; }
        if (_folder.Length == 0) return;
        var left = _folder.TrimEnd('/');
        _folder = _folder[..(_folder.LastIndexOf('/', _folder.Length - 2) + 1)];
        ShowRows(left);
    }

    private void ActivateItem()
    {
        if (SelectedRows() is not [var row]) return;
        if (row.IsFolder)
        {
            (_search.Text, _found, _folder) = ("", "", row.Path + "/");
            ShowRows();
            return;
        }
        if (Runnable.Contains(Path.GetExtension(row.Name)) && Messages.Show(this,
                T($"{row.Name} can run code on your computer. Open it only if you trust where this archive came from."),
                StockIconId.Warning, T("Open"), T("Cancel")) != T("Open")) return;

        var temp = TempFolders.Make();
        var result = RunExtract(temp, [row.Path], ExistingFilePolicy.Overwrite);
        if (result is null or { Errors.Count: > 0 })
        {
            TempFolders.Discard(temp);
            if (result is not null) ShowResult(result, "");
            return;
        }
        var file = Directory.EnumerateFiles(temp).FirstOrDefault()
            // Another program changed the archive, or a virus scanner took the file away.
            ?? throw (result.Processed == 0 ? ArchiveReader.NotThere(row.Path) : new FileNotFoundException(T($"File not found: {row.Name}")));
        // Edits to this copy are not written back, so make that obvious.
        File.SetAttributes(file, FileAttributes.ReadOnly);
        TempFolders.Remember(temp);
        Process.Start(new ProcessStartInfo(file) { UseShellExecute = true })?.Dispose();
    }

    /// <summary>Finds the next name that starts with this, for somebody who types it while the list has the focus.</summary>
    private int FindByStart(string text, int start)
    {
        for (var i = 0; i < _rows.Count; i++)
        {
            var index = (start + i) % _rows.Count;
            if (_rows[index].Name.StartsWith(text, StringComparison.CurrentCultureIgnoreCase)) return index;
        }
        return -1;
    }

    // ---- Searching ----

    private void Search()
    {
        _searchSoon.Stop();
        var text = _search.Text.Trim();
        if (_listing is null || text == _found) return;
        _found = text;
        ShowRows();
    }

    private void EndSearch()
    {
        (_search.Text, _found) = ("", "");
        _searchSoon.Stop();
        ShowRows();
        _list.Focus();
    }

    private void ShowInFolder(Row row)
    {
        (_search.Text, _found) = ("", "");
        _searchSoon.Stop();
        _folder = row.Folder.Length == 0 ? "" : row.Folder + "/";
        ShowRows(row.Path);
        _list.Focus();
    }

    private void FocusList()
    {
        _list.Focus();
        if (_rows.Count == 0 || _list.SelectedIndices.Count > 0) return;
        _list.SelectedIndices.Add(0);
        _list.FocusedItem = _list.Items[0];
    }

    // ---- Preview ----

    private void SetUpPreview()
    {
        // These need the final size of the window.
        (_split.Panel1MinSize, _split.Panel2MinSize) = (LogicalToDeviceUnits(220), LogicalToDeviceUnits(160));
        _split.SplitterDistance = _split.Width * 62 / 100;
        ShowPreviewPane(Settings.ShowPreview);
    }

    private void SwitchPreview()
    {
        Settings.ShowPreview = !_showPreview.Checked;
        ShowPreviewPane(!_showPreview.Checked);
    }

    private void ShowPreviewPane(bool show)
    {
        _showPreview.Checked = show;
        _split.Panel2Collapsed = !show;
        _previewed = null;
        ShowPreview();
    }

    private void ShowPreview()
    {
        if (!_showPreview.Checked || _listing is null || _isChanging) return;
        var (row, archive, password) = (_list.SelectedIndices.Count == 1 && SelectedRows() is [{ IsFolder: false } only] ? only : null, _archive!, _password);
        if (row?.Path == _previewed && row is not null) return;
        _previewed = row?.Path;
        if (row is null) _preview.Clear(T("Select a picture or a text to see it here"));
        else _preview.Show(row.Name, FormatSize(row.Size), (most, token) => ArchiveReader.ReadStart(archive, row.Path, most, password, token));
    }

    // ---- Taking files out: extracting, dragging and copying ----

    private void Extract()
    {
        var paths = SelectedPaths();
        using var dialog = new ExtractDialog(ArchiveNames.FolderFor(_archive!),
            paths.Count == 0 ? T("everything") : paths.Count == 1 ? $"\"{Path.GetFileName(paths[0])}\"" : T(paths.Count, "{0:N0} selected item", "{0:N0} selected items"));
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var result = RunExtract(dialog.Destination, paths.Count == 0 ? null : paths, dialog.Existing);
        if (result is null) return;
        var done = T(result.Processed, "Extracted {0:N0} file", "Extracted {0:N0} files");
        ShowResult(result, result.Skipped > 0 ? $"{done}   |   {T($"Skipped: {result.Skipped:N0}")}" : done);
        if (dialog.OpenWhenDone) Process.Start(new ProcessStartInfo(dialog.Destination) { UseShellExecute = true })?.Dispose();
    }

    /// <summary>Extracts everything, or the chosen items without the folders that they are in.</summary>
    private OperationResult? RunExtract(string destination, IReadOnlyCollection<string>? paths, ExistingFilePolicy existing)
    {
        OperationResult? result = null;
        var archive = _archive!;
        PasswordDialog.Retry(ref _password, pw => ProgressDialog.Run(this, T("Extracting"), (p, t) => result = ArchiveReader.Extract(
            archive, destination, pw, paths, existing, "", p, t, mergeSameFolder: paths is null, withoutFolders: paths is not null)), AskPassword);
        return result;
    }

    /// <summary>Lets the user drag the selection to another program. The files are only extracted once they are dropped.</summary>
    private void DragOut()
    {
        var rows = SelectedRows();
        if (rows.Count == 0) return;
        var folder = TempFolders.Make(forDragging: true);
        // Other programs want to know the names before the files are there.
        var files = new DataObject();
        files.SetFileDropList([.. rows.Select(r => Path.Combine(folder, r.Name))]);
        var (effect, isDropped) = (DragDropEffects.None, false);
        Exception? problem = null;

        void Feedback(object? sender, GiveFeedbackEventArgs e) => effect = e.Effect;
        void Continue(object? sender, QueryContinueDragEventArgs e)
        {
            if (e.Action != DragAction.Drop || effect == DragDropEffects.None || isDropped) return;
            isDropped = true;
            try
            {
                if (MakeCopies(rows, folder)) files.SetFileDropList([.. Directory.GetFileSystemEntries(folder)]);
                else e.Action = DragAction.Cancel;
            }
            catch (Exception ex) when (Messages.IsForUser(ex)) { (problem, e.Action) = (ex, DragAction.Cancel); } // told once the mouse is free again
        }

        _isDraggingOut = true;
        _list.GiveFeedback += Feedback;
        _list.QueryContinueDrag += Continue;
        try { _list.DoDragDrop(files, DragDropEffects.Copy); }
        finally
        {
            _isDraggingOut = false;
            _list.GiveFeedback -= Feedback;
            _list.QueryContinueDrag -= Continue;
        }
        if (problem is not null) Messages.ShowError(this, problem);
    }

    /// <summary>Extracts to a temporary folder, for another program to take from there. Returns false if there is nothing to take.</summary>
    private bool MakeCopies(List<Row> rows, string folder)
    {
        OperationResult? result = null;
        try { result = RunExtract(folder, [.. rows.Select(r => r.Path)], ExistingFilePolicy.KeepBoth); }
        finally { if (result is null) TempFolders.Discard(folder); }
        if (result is null) return false;
        TempFolders.Remember(folder);
        if (result.Errors.Count > 0) BeginInvoke(() => ShowResult(result, ""));
        return Directory.EnumerateFileSystemEntries(folder).Any();
    }

    private void CopySelected()
    {
        var folder = TempFolders.Make(forDragging: true);
        if (!MakeCopies(SelectedRows(), folder)) return;
        try { ClipboardFiles.Set(Directory.GetFileSystemEntries(folder)); }
        catch { TempFolders.Discard(folder); throw; }
        _status.Text = T("Copied. You can paste the files now, for example in File Explorer.");
    }

    private void Paste()
    {
        if (ClipboardFiles.Get() is { Length: > 0 } files) HandleDrop(files);
    }

    // ---- Changing the archive ----

    private void HandleDrop(string[] files)
    {
        if (CanChange)
        {
            string add = T("Add to this archive"), separately = T("Open or compress"), archive = Path.GetFileName(_archive!);
            var answer = Messages.Show(this, files.Length == 1
                    ? T($"Add {Path.GetFileName(Path.TrimEndingDirectorySeparator(files[0]))} to {archive}, or treat it separately?")
                    : T($"Add {files.Length:N0} items to {archive}, or treat them separately?"),
                StockIconId.Help, add, separately, T("Cancel"));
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
        using var dialog = new OpenFileDialog { Multiselect = true, Filter = T("All files") + "|*.*", Title = T("Choose files to compress") };
        if (dialog.ShowDialog(this) == DialogResult.OK) then(dialog.FileNames);
    }

    private void PickFolder(Action<string[]> then)
    {
        using var dialog = new FolderBrowserDialog { Multiselect = true, UseDescriptionForTitle = true, Description = T("Choose folders to compress") };
        if (dialog.ShowDialog(this) == DialogResult.OK) then(dialog.SelectedPaths);
    }

    private void CreateZip(string[] files)
    {
        if (MenuActions.CreateZip(this, files) is { } zip) Load_(zip.Path, zip.Password);
    }

    private void AddToZip(string[] files)
    {
        using var dialog = new ZipDialog(_listing!, files);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        // While results are shown, nobody can see which folder this is, so they go to the top.
        var (path, folder, options) = (_archive!, _found.Length > 0 ? "" : _folder, dialog.Options);
        if (!Change(T("Adding"), (pw, p, t) => ZipBuilder.Add(path, files, folder, options, p, t, pw))) return;
        (_search.Text, _found, _folder) = ("", "", folder);
        Load_(path, options.Password ?? _password);
    }

    private void DeleteSelected()
    {
        var (path, paths) = (_archive!, SelectedPaths());
        if (paths.Count == 0) return;
        var question = paths.Count == 1 ? T($"Permanently delete \"{Path.GetFileName(paths[0])}\" from {Path.GetFileName(path)}?")
            : T($"Permanently delete {paths.Count:N0} items from {Path.GetFileName(path)}?");
        if (Messages.Show(this, question, StockIconId.Warning, T("Delete"), T("Cancel")) != T("Delete")) return;
        if (Change(T("Deleting"), (pw, p, t) => ZipBuilder.Delete(path, paths, p, t, pw))) Load_(path, _password);
    }

    private void MakeFolder()
    {
        // As with adding files.
        var (archive, parent) = (_archive!, _found.Length > 0 ? "" : _folder);
        var taken = Rows.InFolder(_listing!.Items, parent).Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (NameDialog.Ask(this, T("New folder"), SafePath.MakeUnique(T("New folder"), taken.Contains)) is not { } name) return;
        if (!Change(T("Making a folder"), (pw, p, t) => ZipBuilder.MakeFolder(archive, parent + name, p, t, pw))) return;
        (_search.Text, _found, _folder) = ("", "", parent);
        Load_(archive, _password, parent + name);
    }

    private void StartRenaming()
    {
        const int getTextBox = 0x1018, select = 0xB1;
        if (SelectedRows() is not [var row]) return;
        _list.LabelEdit = true; // only now, or a slow double-click would start it too
        _list.Items[_list.SelectedIndices[0]].BeginEdit();
        // As in File Explorer, typing replaces the name but not the extension.
        var length = row.IsFolder ? 0 : Path.GetFileNameWithoutExtension(row.Name).Length;
        SendMessage(SendMessage(_list.Handle, getTextBox, 0, 0), select, 0, length > 0 ? length : -1);
    }

    private void AfterRenaming(object? sender, LabelEditEventArgs e)
    {
        e.CancelEdit = true; // the list shows the new name once the archive has it
        var (row, name) = (_rows[e.Item], e.Label?.Trim());
        BeginInvoke(() =>
        {
            _isRenaming = _list.LabelEdit = false;
            if (name is not null && name != row.Name) Guard(() => Rename(row, name));
        });
    }

    private void Rename(Row row, string name)
    {
        if (!SafePath.IsValidName(name)) throw new ArchiveException(SafePath.InvalidName);
        var (archive, path) = (_archive!, row.Folder.Length == 0 ? name : $"{row.Folder}/{name}");
        if (Change(T("Renaming"), (pw, p, t) => ZipBuilder.Rename(archive, row.Path, path, p, t, pw))) Load_(archive, _password, path);
    }

    /// <summary>Changes the archive, and asks for its password if that takes one. Returns false if the user gave up.</summary>
    private bool Change(string title, Action<string?, IProgress<ProgressInfo>, CancellationToken> work)
    {
        // While the preview reads the archive, it cannot be replaced. Selecting another file meanwhile does not start it again.
        _isChanging = true;
        var reading = _preview.Stop();
        var isDone = false;
        try
        {
            return isDone = PasswordDialog.Retry(ref _password, pw => ProgressDialog.Run(this, title, (progress, token) =>
            {
                reading.Wait(token);
                work(pw, progress, token);
            }), AskPassword);
        }
        finally
        {
            _isChanging = false;
            if (!isDone)
            {
                _previewed = null;
                ShowPreview();
            }
        }
    }

    private void TestArchive()
    {
        OperationResult? result = null;
        var archive = _archive!;
        PasswordDialog.Retry(ref _password, pw => ProgressDialog.Run(this, T("Testing"), (p, t) => result = ArchiveReader.Test(archive, pw, p, t)), AskPassword);
        if (result is null) return;
        if (result.Errors.Count == 0)
        {
            ShowResult(result, T(result.Processed, "No problems found in {0:N0} file", "No problems found in {0:N0} files"));
            Messages.Show(this, _status.Text!, StockIconId.Info);
            return;
        }
        _status.Text = T("This archive is damaged");
        if (Repairing.Offer(this, archive, Messages.Describe(result.Errors)) is { } repaired) Load_(repaired);
    }

    // ---- Options ----

    private void ShowOptions()
    {
        var now = new Choices(_rightClick.IsEnabled, _dragging.IsEnabled, _sendTo.IsEnabled, _fileType.IsEnabled, _commandLine.IsEnabled, _updates.IsEnabled, Settings.DarkMode, Texts.Chosen);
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
        if (chosen.CommandLine != now.CommandLine) Guard(() => Switch(chosen.CommandLine, _commandLine.Enable, _commandLine.Disable));
        if (chosen.Updates != now.Updates) Guard(() => _updates.IsEnabled = chosen.Updates);
        ShowUpdate();
        if (chosen with { DarkMode = now.DarkMode, Language = now.Language, SendTo = now.SendTo, CommandLine = now.CommandLine, Updates = now.Updates } != now) RightClickMenu.TellExplorer();
        _status.Text = T("Your options were saved");

        if (chosen.FileType && !now.FileType && FileType.ProgramInUse() is { } program && !string.Equals(program, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            Messages.Show(this, T("You chose another program for .packit files earlier, and Windows keeps to that choice.\n\nTo change it, right-click a .packit file in File Explorer, choose Open with > Choose another app, pick PackIt, and choose Always."), StockIconId.Info);

        if (chosen.DarkMode == now.DarkMode && chosen.Language == now.Language) return;
        Settings.DarkMode = chosen.DarkMode;
        Texts.Chosen = chosen.Language;
        Texts.Refresh();
        FollowSettings();

        static void Switch(bool on, Action enable, Action disable) => (on ? enable : disable)();
    }

    /// <summary>Makes the window again if its colours or language are no longer right. It gets them when it is made.</summary>
    private void FollowSettings()
    {
        // While another window is open in front of this one, it waits until this one is used again.
        if (IsDisposed || !CanFocus || Reopen || (Settings.IsDark == _isDark && Texts.Language == _language)) return;
        Reopen = true;
        Close();
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        BeginInvoke(FollowSettings);
    }

    protected override void WndProc(ref Message m)
    {
        const int settingChanged = 0x1A;
        base.WndProc(ref m);
        if (m.Msg == settingChanged && IsHandleCreated) BeginInvoke(FollowSettings);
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
        _status.Text = result.Errors.Count == 0 ? success : T(result.Errors.Count, "{0:N0} file failed", "{0:N0} files failed");
        if (result.Errors.Count > 0) Messages.ShowProblems(this, result.Errors);
    }

    private List<Row> SelectedRows() => _list.SelectedIndices.Count == _rows.Count ? [.. _rows] : [.. _list.SelectedIndices.Cast<int>().Where(i => i < _rows.Count).Select(i => _rows[i])];

    private List<string> SelectedPaths() => [.. SelectedRows().Select(r => r.Path)];

    /// <summary>Selects everything with one message. One for each line would take long in a large archive.</summary>
    private void SelectAll()
    {
        const int setItemState = 0x102B, all = -1;
        var state = new ItemState { State = ItemState.Selected, Mask = ItemState.Selected };
        SendMessage(_list.Handle, setItemState, all, ref state);
        UpdateStateSoon();
    }

    // Selecting many lines reports each by itself, and each time all of them would be counted again.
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
        var selected = _list.SelectedIndices.Count;
        _extract.Enabled = _test.Enabled = _search.Enabled = _showPreview.Enabled = _listing is not null;
        _add.Enabled = CanChange;
        _delete.Enabled = CanChange && selected > 0;
        _up.Enabled = _folder.Length > 0 || _found.Length > 0;
        if (_listing is null) { _status.Text = T("Ready"); return; }
        var files = _listing.Items.Where(i => !i.IsDirectory).ToList();
        string[] parts = [
            selected > 0 ? T($"Selected: {selected:N0}") : "",
            _found.Length > 0 ? T($"Found: {_rows.Count:N0}") : "",
            _listing.Format,
            $"{T(files.Count, "{0:N0} file", "{0:N0} files")}, {FormatSize(ArchiveItem.TotalSize(files))}",
            files.Any(f => f.IsEncrypted) ? T("password protected") : "",
            CanChange ? "" : T("cannot be changed"),
        ];
        _status.Text = string.Join("   |   ", parts.Where(p => p.Length > 0));
        ShowPreview();
    }

    private static string FormatTime(DateTime? time)
    {
        try { return time?.ToString("g") ?? ""; }
        catch (ArgumentOutOfRangeException) { return time!.Value.ToString("g", System.Globalization.CultureInfo.InvariantCulture); } // not every calendar goes that far
    }

    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{bytes} B" : $"{value:0.0} {units[unit]}";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _searchSoon.Dispose();
            _menu.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>LVITEM of Windows, of which only the state is used here.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ItemState
    {
        public const uint Selected = 2;
        public uint Fields;
        public int Index, SubIndex;
        public uint State, Mask;
        public nint Text;
        public int TextLength, Image;
        public nint Param;
        public int Indent, Group;
        public uint ColumnCount;
        public nint Columns, ColumnFormats;
        public int GroupIndex;
    }

    [DllImport("user32.dll")]
    private static extern nint GetFocus();

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, int message, nint wParam, ref ItemState state);
}
