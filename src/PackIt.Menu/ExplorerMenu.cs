using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Microsoft.Win32;
using PackIt.Core;

namespace PackIt.Menu;

/// <summary>
/// The "PackIt" submenu, or "Un-PackIt" when files are dragged with the right mouse button. Explorer makes one of these each time. It runs inside Explorer, so it only looks at names
/// and starts PackIt.exe. Exceptions never reach Explorer: the generated COM code turns them into error codes.
/// </summary>
[GeneratedComClass]
internal sealed unsafe partial class ExplorerMenu(string registration) : IShellExtInit, IContextMenu
{
    private const int Ok = 0, No = 1;

    private string[] _files = [];
    private string? _droppedOn;
    private IReadOnlyList<MenuEntry> _entries = [];

    private bool IsForDragging { get; } = Registry.GetValue(registration, MenuEntry.DraggingValue, null) is not null;

    private string? Program => Registry.GetValue(registration, MenuEntry.ProgramValue, null) as string;

    public static string RegistrationOf(Guid id) => $@"HKEY_CURRENT_USER\Software\Classes\CLSID\{id:B}";

    /// <summary>Receives the selected files and, when they are dragged, the folder they were dropped on.</summary>
    public void Initialize(nint folder, nint data, nint progId)
    {
        _files = data == 0 ? [] : SelectedFiles(data);
        _droppedOn = IsForDragging && folder != 0 ? PathOf(folder) : null;
    }

    /// <summary>Adds the submenu or entry. Returns how many of the offered ids it took.</summary>
    public int QueryContextMenu(nint menu, uint position, uint firstId, uint lastId, uint flags)
    {
        const uint defaultOnly = 0x1, noVerbs = 0x8;
        if ((flags & (defaultOnly | noVerbs)) != 0 || IsAlreadyIn(menu) || Program is not { } program || !(IsOnNetwork(program) || File.Exists(program))) return 0;
        if (IsForDragging)
        {
            // Not everything that accepts files is a folder on a disk.
            _entries = _droppedOn is null ? [] : EntriesFor(MenuEntry.ForDragged);
            if (_entries.Count == 0 || firstId > lastId) return 0;
            fixed (char* text = _entries[0].Text)
            {
                var item = new Native.MenuItem
                {
                    Size = (uint)sizeof(Native.MenuItem), Fields = Native.HasId | Native.HasText | Native.HasBitmap,
                    Id = firstId, Text = text, Bitmap = MenuIcon.ForCurrentScreen(),
                };
                return Native.InsertMenuItem(menu, position, true, &item) ? 1 : 0;
            }
        }
        // For one shortcut, Windows asks again with the file or folder that it points to, which is what the user means.
        if (_files is [var only] && PointsToFile(only)) return 0;
        Texts.Refresh(); // File Explorer stays open for days, and the language may have been changed since the last time
        var entries = EntriesFor(MenuEntry.For);
        if (entries.Count == 0 || firstId + entries.Count > lastId) return 0;

        var submenu = Native.CreatePopupMenu();
        for (var i = 0; i < entries.Count; i++) Native.AppendMenu(submenu, 0, firstId + (nuint)i, entries[i].Text.Replace("&", "&&"));
        fixed (char* title = "PackIt")
        {
            var item = new Native.MenuItem
            {
                Size = (uint)sizeof(Native.MenuItem), Fields = Native.HasId | Native.HasSubmenu | Native.HasText | Native.HasBitmap,
                Id = firstId + (uint)entries.Count, Submenu = submenu, Text = title, Bitmap = MenuIcon.ForCurrentScreen(),
            };
            if (!Native.InsertMenuItem(menu, position, true, &item))
            {
                Native.DestroyMenu(submenu);
                return 0;
            }
        }
        _entries = entries;
        return entries.Count + 1;
    }

    /// <summary>A server that does not answer would hold up the menu for seconds. After a moment, the names alone have to do.</summary>
    private IReadOnlyList<MenuEntry> EntriesFor(Func<IReadOnlyList<string>, bool, IReadOnlyList<MenuEntry>> make)
    {
        const int longest = 500; // milliseconds
        var files = _files;
        if (files.Length == 0 || !IsOnNetwork(files[0])) return make(files, true);
        var looking = Task.Run(() => make(files, true));
        return looking.Wait(longest) ? looking.Result : make(files, false);
    }

    private static bool IsOnNetwork(string path)
    {
        const uint network = 4;
        return path.StartsWith(@"\\", StringComparison.Ordinal) || Native.GetDriveType(Path.GetPathRoot(path) + "") == network;
    }

    /// <summary>
    /// Windows can ask more than once for the same menu. If a shortcut is the first of several files, it asks for all of them and
    /// then for only what that shortcut points to.
    /// </summary>
    private bool IsAlreadyIn(nint menu)
    {
        const int longest = 16;
        const uint byPosition = 0x400;
        var ours = IsForDragging ? "Un-PackIt" : "PackIt";
        var text = stackalloc char[longest];
        for (var i = Native.GetMenuItemCount(menu) - 1; i >= 0; i--)
        {
            var length = Native.GetMenuString(menu, (uint)i, text, longest, byPosition);
            if (new ReadOnlySpan<char>(text, Math.Max(length, 0)).SequenceEqual(ours) && (IsForDragging || Native.GetSubMenu(menu, i) != 0)) return true;
        }
        return false;
    }

    /// <summary>Carries out an entry, which is given by its number or, by some programs, by its name.</summary>
    public void InvokeCommand(nint request)
    {
        var info = (Native.InvokeInfo*)request;
        var entry = info->Verb >> 16 == 0
            ? _entries.ElementAtOrDefault((int)info->Verb)
            : _entries.FirstOrDefault(e => VerbOf(e) == Marshal.PtrToStringAnsi(((Native.InvokeInfo*)request)->Verb));
        // The error tells Explorer that this command belongs to another program.
        if (entry is null || Program is not { } program) throw new ArgumentException();

        var list = FileList.Save(_droppedOn is null ? _files : [_droppedOn, .. _files]);
        // Windows itself tells the user if this fails.
        if (Native.ShellExecute(info->Window, null, program, $"{entry.Command} {FileList.Argument} \"{list}\"", null, 1) <= 32) File.Delete(list);
    }

    /// <summary>Tells the name of an entry, for programs that work with names.</summary>
    public int GetCommandString(nuint id, uint kind, nint reserved, nint text, uint length)
    {
        const uint name = 0, exists = 2, unicode = 4;
        var entry = _entries.ElementAtOrDefault((int)id);
        if ((kind & ~unicode) == exists) return entry is null ? No : Ok;
        if (entry is null || (kind & ~unicode) != name || length == 0) throw new ArgumentException();
        var verb = VerbOf(entry);
        if (verb.Length >= length) throw new ArgumentException();
        for (var i = 0; i <= verb.Length; i++)
        {
            var c = i < verb.Length ? verb[i] : '\0';
            if ((kind & unicode) != 0) ((char*)text)[i] = c;
            else ((byte*)text)[i] = (byte)c;
        }
        return Ok;
    }

    private static string VerbOf(MenuEntry entry) => "PackIt" + entry.Command;

    /// <summary>
    /// Whether this is a shortcut to a file or folder, so that Windows asks again. Others lead to a drive, a library, an app, or
    /// something that is gone.
    /// </summary>
    private static bool PointsToFile(string file)
    {
        if (!Path.GetExtension(file.AsSpan()).Equals(".lnk", StringComparison.OrdinalIgnoreCase)) return false;
        const int longest = 1024;
        const uint inThisProcess = 1, madeByInstaller = 0x1000;
        Guid shellLink = new("00021401-0000-0000-C000-000000000046"), linkId = new("000214F9-0000-0000-C000-000000000046"), fileId = new("0000010B-0000-0000-C000-000000000046"),
            dataListId = new("45E2B4AE-B1C3-11D0-B92F-00A0C90312E1");
        if (Native.CoCreateInstance(&shellLink, 0, inThisProcess, &linkId, out var link) != Ok) return false;
        try
        {
            if (Marshal.QueryInterface(link, in fileId, out var persist) != Ok) return false;
            try
            {
                // The sixth method of IPersistFile is Load.
                fixed (char* name = file)
                    if (((delegate* unmanaged<nint, char*, uint, int>)(*(void***)persist)[5])(persist, name, 0) != Ok) return false;
            }
            finally { Marshal.Release(persist); }
            if (Marshal.QueryInterface(link, in dataListId, out var dataList) == Ok)
            {
                // The fourth method of IShellLinkDataList is GetFlags. Windows Installer looks up the target of its own shortcuts.
                uint flags = 0;
                var result = ((delegate* unmanaged<nint, uint*, int>)(*(void***)dataList)[6])(dataList, &flags);
                Marshal.Release(dataList);
                if (result == Ok && (flags & madeByInstaller) != 0) return false;
            }
            // The first method of IShellLink is GetPath.
            var path = stackalloc char[longest];
            *path = '\0';
            if (((delegate* unmanaged<nint, char*, int, nint, uint, int>)(*(void***)link)[3])(link, path, longest, 0, 0) != Ok) return false;
            var target = new string(path);
            // A server that does not answer would hold up the menu, so what is on one is not looked at.
            return Path.GetDirectoryName(target) is { Length: > 0 } && !target.EndsWith(".library-ms", StringComparison.OrdinalIgnoreCase)
                && (IsOnNetwork(target) || Path.Exists(target));
        }
        finally { Marshal.Release(link); }
    }

    private static string? PathOf(nint folder)
    {
        const int longest = 32768;
        var path = new char[longest];
        fixed (char* start = path)
            return Native.SHGetPathFromIDListEx(folder, start, longest, 0) != 0 && *start != '\0' ? new string(start) : null;
    }

    private static string[] SelectedFiles(nint data)
    {
        var format = new Native.DataFormat { Format = Native.FileNames, Aspect = 1, Index = -1, Medium = Native.InMemory };
        Native.DataMedium medium;
        // The first method of IDataObject is GetData. It fails for things that are not files, such as printers.
        var getData = (delegate* unmanaged<nint, Native.DataFormat*, Native.DataMedium*, int>)(*(void***)data)[3];
        if (getData(data, &format, &medium) != Ok) return [];
        try
        {
            var block = (byte*)Native.GlobalLock(medium.Handle);
            if (block == null) return [];
            try
            {
                var header = (Native.DropHeader*)block;
                if (header->IsUnicode == 0) return [];
                // The names follow each other, each with a zero after it, and an empty one ends the list. Windows has a function
                // that returns them one by one, but it starts at the beginning every time, which takes seconds for 10,000 files.
                var names = new ReadOnlySpan<char>(block + header->NamesOffset, (int)((Native.GlobalSize(medium.Handle) - header->NamesOffset) / sizeof(char)));
                var end = names.IndexOf("\0\0");
                var files = (end < 0 ? names : names[..end]).ToString().Split('\0', StringSplitOptions.RemoveEmptyEntries);
                // Very long paths arrive as short names such as "HOLIDA~1.NUP". The full one is needed for the menu's texts.
                for (var i = 0; i < files.Length; i++)
                    if (files[i].Contains('~')) files[i] = Path.GetFullPath(files[i]);
                return files;
            }
            finally { Native.GlobalUnlock(medium.Handle); }
        }
        finally { Native.ReleaseStgMedium(&medium); }
    }
}
