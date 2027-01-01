using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PackIt.Core;

namespace PackIt.Cli;

/// <summary>
/// The window of a file that unpacks itself. It uses Windows directly, because the windows of .NET would make each of these files many
/// times larger.
/// </summary>
internal sealed unsafe class ExtractorWindow
{
    private const int ExtractButton = 1, CancelButton = 2, FolderBox = 10, BrowseButton = 11, PasswordBox = 12, ProgressBar = 13, StatusText = 14, Label = 15; // the first two also stand for Enter and Esc

    private static ExtractorWindow _only = null!; // Windows calls a function that belongs to no object

    private readonly string _archive;
    private readonly string _title;
    private readonly bool _hasPassword;
    private readonly nint _window;
    private readonly Dictionary<int, (nint Handle, int X, int Y, int Width, int Height)> _controls = [];
    private readonly int _height;
    private CancellationTokenSource? _stop;
    private bool _closeAfterStop;
    private nint _font;

    public static int Run(string archive)
    {
        CoInitializeEx(0, 2);
        var title = Path.GetFileNameWithoutExtension(archive);
        try
        {
            var items = ArchiveReader.List(archive).Items;
            _only = new ExtractorWindow(archive, title, items.Any(i => i.IsEncrypted));
            return _only.Show();
        }
        catch (Exception ex) when (ex is ArchiveException or IOException or UnauthorizedAccessException)
        {
            MessageBox(0, ex.Message, title, 0x10);
            return 1;
        }
    }

    private ExtractorWindow(string archive, string title, bool hasPassword)
    {
        (_archive, _title, _hasPassword) = (archive, title, hasPassword);
        _only = this;
        var module = GetModuleHandle(null);
        var icon = LoadIcon(module, 32512);
        fixed (char* name = "PackItExtractor")
        {
            var kind = new WindowClass
            {
                Size = sizeof(WindowClass), Procedure = &OnMessage, Module = module, Icon = icon, SmallIcon = icon,
                Cursor = LoadCursor(0, 32512), Background = 15 + 1, Name = name, // the colour of a dialog
            };
            RegisterClassEx(&kind);
        }
        const int captionSystemMenuMinimize = 0x00CA0000, clipChildren = 0x02000000, asWindowsLikes = unchecked((int)0x80000000);
        _window = CreateWindowEx(0, "PackItExtractor", title, captionSystemMenuMinimize | clipChildren, asWindowsLikes, asWindowsLikes, 480, 200, 0, 0, module, 0);

        const int tab = 0x10000, border = 0x200, scrolls = 0x80, secret = 0x20, isDefault = 1, smooth = 1, endDots = 0x4000;
        var y = 16;
        Add(Label, "STATIC", T("Extract the files to:"), 0, 0, 16, y, 448, 18);
        Add(FolderBox, "EDIT", Path.Combine(Path.GetDirectoryName(archive)!, title), tab | scrolls, border, 16, y += 22, 350, 25);
        Add(BrowseButton, "BUTTON", T("Browse..."), tab, 0, 374, y - 1, 90, 27);
        y += 36;
        if (hasPassword)
        {
            Add(Label + 1, "STATIC", T("Password:"), 0, 0, 16, y, 448, 18);
            Add(PasswordBox, "EDIT", "", tab | scrolls | secret, border, 16, y += 22, 350, 25);
            y += 36;
        }
        Add(ProgressBar, "msctls_progress32", "", smooth, 0, 16, y, 448, 14);
        Add(StatusText, "STATIC", "", endDots, 0, 16, y + 20, 448, 18);
        Add(ExtractButton, "BUTTON", T("Extract"), tab | isDefault, 0, 276, y += 48, 90, 27);
        Add(CancelButton, "BUTTON", T("Cancel"), tab, 0, 374, y, 90, 27);
        _height = y + 27 + 16;
        ShowWindow(_controls[ProgressBar].Handle, 0);
        Arrange(GetDpiForWindow(_window), null);
        SetFocus(_controls[hasPassword ? PasswordBox : ExtractButton].Handle);
    }

    private void Add(int id, string kind, string text, int style, int extended, int x, int y, int width, int height)
    {
        const int childVisible = 0x50000000;
        _controls[id] = (CreateWindowEx(extended, kind, text, childVisible | style, 0, 0, 0, 0, _window, id, 0, 0), x, y, width, height);
    }

    /// <summary>Gives everything its place, for a screen with this many dots per inch.</summary>
    private void Arrange(int dpi, Area* place)
    {
        int Scale(int size) => (int)Math.Round(size * dpi / 96.0);
        var style = (int)GetWindowLongPtr(_window, -16);
        var frame = new Area { Right = Scale(480), Bottom = Scale(_height) };
        AdjustWindowRectExForDpi(&frame, style, false, 0, dpi);
        var (width, height) = (frame.Right - frame.Left, frame.Bottom - frame.Top);
        const int noZOrder = 4, noActivate = 0x10;
        if (place is not null) SetWindowPos(_window, 0, place->Left, place->Top, width, height, noZOrder | noActivate);
        else
        {
            var screen = new ScreenInfo { Size = sizeof(ScreenInfo) };
            GetMonitorInfo(MonitorFromWindow(_window, 2), &screen);
            SetWindowPos(_window, 0, (screen.Work.Left + screen.Work.Right - width) / 2, (screen.Work.Top + screen.Work.Bottom - height) / 2, width, height, noZOrder | noActivate);
        }

        var old = _font;
        _font = CreateFont(-Scale(12), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        foreach (var (handle, x, y, w, h) in _controls.Values)
        {
            SendMessage(handle, 0x30, _font, 1);
            SetWindowPos(handle, 0, Scale(x), Scale(y), Scale(w), Scale(h), noZOrder | noActivate);
        }
        if (old != 0) DeleteObject(old);
    }

    private int Show()
    {
        ShowWindow(_window, 1);
        Message message;
        while (GetMessage(&message, 0, 0, 0) > 0)
        {
            if (IsDialogMessage(_window, &message)) continue;
            TranslateMessage(&message);
            DispatchMessage(&message);
        }
        return (int)message.WParam;
    }

    private string TextOf(int id)
    {
        var handle = _controls[id].Handle;
        var text = new char[GetWindowTextLength(handle) + 1];
        fixed (char* start = text) return new string(start, 0, GetWindowText(handle, start, text.Length));
    }

    private const int ProgressMessage = 0x8001, DoneMessage = 0x8002;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint OnMessage(nint window, int message, nint wParam, nint lParam)
    {
        const int destroy = 2, close = 0x10, command = 0x111, colourOfText = 0x138, dpiChanged = 0x2E0, getDefaultButton = 0x400;
        var me = _only;
        if (me is null || me._window != window) return DefWindowProc(window, message, wParam, lParam);
        switch (message)
        {
            case command when (int)wParam is ExtractButton: me.Extract(); return 0;
            case command when (int)wParam is CancelButton: me.Cancel(); return 0;
            case command when (int)wParam is BrowseButton: me.Browse(); return 0;
            case getDefaultButton: return 0x534B << 16 | ExtractButton; // what Enter presses
            case close: me.Cancel(); return 0;
            case destroy: PostQuitMessage(0); return 0;
            case dpiChanged: me.Arrange((int)wParam & 0xFFFF, (Area*)lParam); return 0;
            case colourOfText: SetBkMode(wParam, 1); return GetSysColorBrush(15);
            case ProgressMessage: SendMessage(me._controls[ProgressBar].Handle, 0x402, wParam, 0); return 0;
            case DoneMessage: me.Done(); return 0;
            default: return DefWindowProc(window, message, wParam, lParam);
        }
    }

    private void Cancel()
    {
        if (_stop is null) DestroyWindow(_window);
        else
        {
            _closeAfterStop = true;
            _stop.Cancel();
        }
    }

    private void EnableAll(bool enable)
    {
        foreach (var id in (int[])[FolderBox, BrowseButton, PasswordBox, ExtractButton])
            if (_controls.TryGetValue(id, out var control)) EnableWindow(control.Handle, enable);
        ShowWindow(_controls[ProgressBar].Handle, enable ? 0 : 5);
    }

    private void Say(string text) => SetWindowText(_controls[StatusText].Handle, text);

    private int Ask(string text, int kind) => MessageBox(_window, text, _title, kind);

    private OperationResult? _result;
    private Exception? _failure;
    private string _folder = "";

    private void Extract()
    {
        if (_stop is not null) return;
        string? password = null;
        try
        {
            var typed = Environment.ExpandEnvironmentVariables(TextOf(FolderBox).Trim().Trim('"'));
            if (typed.Length == 0) throw new IOException(T("Choose a folder."));
            _folder = Path.GetFullPath(typed, Path.GetDirectoryName(_archive)!);
            if (_hasPassword && (password = TextOf(PasswordBox)).Length == 0) throw new IOException(T("Type the password."));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            Ask(ex.Message, 0x30);
            return;
        }
        _stop = new();
        EnableAll(false);
        Say(T("Extracting..."));
        var token = _stop.Token;
        new Thread(() =>
        {
            (_result, _failure) = (null, null);
            try { _result = ArchiveReader.Extract(_archive, _folder, password, progress: new Percentage(_window), token: token, ask: AskAboutExisting); }
            catch (Exception ex) { _failure = ex; }
            PostMessage(_window, DoneMessage, 0, 0);
        }).Start();
    }

    private ExistingFilePolicy AskAboutExisting(string file)
    {
        const int yesNoCancel = 3, question = 0x20, yes = 6, no = 7;
        return Ask(T($"{file} already exists.\n\nReplace the files that are there already? If you choose No, both are kept."), yesNoCancel | question) switch
        {
            yes => ExistingFilePolicy.Overwrite,
            no => ExistingFilePolicy.KeepBoth,
            _ => throw new OperationCanceledException(),
        };
    }

    private void Done()
    {
        _stop = null;
        EnableAll(true);
        Say("");
        if (_failure is OperationCanceledException)
        {
            if (_closeAfterStop) DestroyWindow(_window);
            else Say(T("Stopped."));
            return;
        }
        if (_failure is not null)
        {
            Ask(_failure.Message, 0x10);
            _closeAfterStop = false;
            if (_failure is ArchivePasswordException) SetFocus(_controls[PasswordBox].Handle);
            return;
        }
        if (_result!.Errors.Count > 0) Ask(string.Join("\n", _result.Errors.Take(15)), 0x30);
        // The files are what the user wants to see now.
        if (_result.Processed > 0) Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{_folder}\""))?.Dispose();
        if (_result.Errors.Count == 0) DestroyWindow(_window);
    }

    private sealed class Percentage(nint window) : IProgress<ProgressInfo>
    {
        private int _last = -1;

        public void Report(ProgressInfo value)
        {
            var percent = value.BytesTotal > 0 ? (int)Math.Clamp(value.BytesDone * 100 / value.BytesTotal, 0, 100) : 0;
            if (percent == _last) return;
            _last = percent;
            PostMessage(window, ProgressMessage, percent, 0);
        }
    }

    /// <summary>Shows the window in which Windows lets the user choose a folder.</summary>
    private void Browse()
    {
        Guid dialogClass = new("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7"), dialogType = new("d57c7288-d4ad-4768-be02-9d969532d960");
        nint dialog, item;
        if (CoCreateInstance(&dialogClass, 0, 1, &dialogType, &dialog) != 0) return;
        try
        {
            const int onlyFolders = 0x20, realFolders = 0x40;
            ((delegate* unmanaged<nint, int, int>)Function(dialog, 9))(dialog, onlyFolders | realFolders);
            if (((delegate* unmanaged<nint, nint, int>)Function(dialog, 3))(dialog, _window) != 0) return;
            if (((delegate* unmanaged<nint, nint*, int>)Function(dialog, 20))(dialog, &item) != 0) return;
            char* path;
            if (((delegate* unmanaged<nint, uint, char**, int>)Function(item, 5))(item, 0x80058000, &path) == 0)
            {
                SetWindowText(_controls[FolderBox].Handle, new string(path));
                Marshal.FreeCoTaskMem((nint)path);
            }
            Marshal.Release(item);
        }
        finally { Marshal.Release(dialog); }

        static nint Function(nint thing, int number) => (*(nint**)thing)[number];
    }

    private struct Area { public int Left, Top, Right, Bottom; }
    private struct ScreenInfo { public int Size; public Area Whole, Work; public int Flags; }
    private struct Message { public nint Window; public int Number; public nint WParam, LParam; public int Time, X, Y, Private; }

    private struct WindowClass
    {
        public int Size, Style;
        public delegate* unmanaged[Stdcall]<nint, int, nint, nint, nint> Procedure;
        public int ClassExtra, WindowExtra;
        public nint Module, Icon, Cursor, Background;
        public char* Menu, Name;
        public nint SmallIcon;
    }

    [DllImport("user32", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)] private static extern int MessageBox(nint owner, string text, string title, int kind);
    [DllImport("user32", EntryPoint = "RegisterClassExW")] private static extern short RegisterClassEx(WindowClass* kind);
    [DllImport("user32", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(int extended, string kind, string text, int style, int x, int y, int width, int height, nint parent, nint id, nint module, nint data);
    [DllImport("user32", EntryPoint = "DefWindowProcW")] private static extern nint DefWindowProc(nint window, int message, nint wParam, nint lParam);
    [DllImport("user32")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32")] private static extern bool ShowWindow(nint window, int how);
    [DllImport("user32")] private static extern bool EnableWindow(nint window, bool enable);
    [DllImport("user32")] private static extern nint SetFocus(nint window);
    [DllImport("user32", EntryPoint = "GetMessageW")] private static extern int GetMessage(Message* message, nint window, int first, int last);
    [DllImport("user32", EntryPoint = "IsDialogMessageW")] private static extern bool IsDialogMessage(nint window, Message* message);
    [DllImport("user32")] private static extern bool TranslateMessage(Message* message);
    [DllImport("user32", EntryPoint = "DispatchMessageW")] private static extern nint DispatchMessage(Message* message);
    [DllImport("user32", EntryPoint = "SendMessageW")] private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);
    [DllImport("user32", EntryPoint = "PostMessageW")] private static extern bool PostMessage(nint window, int message, nint wParam, nint lParam);
    [DllImport("user32")] private static extern void PostQuitMessage(int result);
    [DllImport("user32", EntryPoint = "GetWindowTextLengthW")] private static extern int GetWindowTextLength(nint window);
    [DllImport("user32", EntryPoint = "GetWindowTextW")] private static extern int GetWindowText(nint window, char* text, int size);
    [DllImport("user32", EntryPoint = "SetWindowTextW", CharSet = CharSet.Unicode)] private static extern bool SetWindowText(nint window, string text);
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int what);
    [DllImport("user32")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, int flags);
    [DllImport("user32")] private static extern int GetDpiForWindow(nint window);
    [DllImport("user32")] private static extern bool AdjustWindowRectExForDpi(Area* area, int style, bool hasMenu, int extended, int dpi);
    [DllImport("user32")] private static extern nint MonitorFromWindow(nint window, int otherwise);
    [DllImport("user32", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(nint monitor, ScreenInfo* info);
    [DllImport("user32", EntryPoint = "LoadIconW")] private static extern nint LoadIcon(nint module, nint id);
    [DllImport("user32", EntryPoint = "LoadCursorW")] private static extern nint LoadCursor(nint module, nint id);
    [DllImport("user32")] private static extern nint GetSysColorBrush(int colour);
    [DllImport("gdi32", EntryPoint = "CreateFontW", CharSet = CharSet.Unicode)]
    private static extern nint CreateFont(int height, int width, int a, int b, int weight, int italic, int underline, int strike, int set, int c, int d, int quality, int pitch, string name);
    [DllImport("gdi32")] private static extern int SetBkMode(nint context, int mode);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint thing);
    [DllImport("kernel32", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("ole32")] private static extern int CoInitializeEx(nint reserved, int kind);
    [DllImport("ole32")] private static extern int CoCreateInstance(Guid* kind, nint outer, int context, Guid* type, nint* result);
}
