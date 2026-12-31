using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32;
using PackIt.Core;

namespace PackIt;

/// <summary>
/// PackIt's own submenu in Explorer's right-click menu, or "Un-PackIt" in the menu that appears after dragging files with the right
/// mouse button. Each is turned on and off by itself. Explorer shows them by loading a small helper DLL. Turning it on saves that
/// DLL in the user's profile and registers it for this user only, so no administrator rights are needed. Turning it off removes
/// both again.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class RightClickMenu(RegistryKey classes, string folder, byte[] helper, string exePath, bool forDragging = false) : IExplorerOption
{
    private const string HelperFiles = "PackIt.Menu.*.dll";
    private const string EntryKey = @"AllFilesystemObjects\shellex\ContextMenuHandlers\PackIt"; // files, folders, and a mixture of both
    private const string DragEntryKey = @"Directory\shellex\DragDropHandlers\PackIt", DriveEntryKey = @"Drive\shellex\DragDropHandlers\PackIt"; // what files are dropped on
    private readonly string[] _entryKeys = forDragging ? [DragEntryKey, DriveEntryKey] : [EntryKey];
    // Every version has its own id too. Explorer would otherwise go on using the old helper until it restarts.
    private readonly string _id = new Guid(SHA256.HashData([.. helper, (byte)(forDragging ? 1 : 0)]).AsSpan(0, 16)).ToString("B");

    // The checksum gives every version its own name. Explorer may still be using the previous one, which can then not be replaced.
    private readonly string _helperPath = Path.Combine(folder, $"PackIt.Menu.{Convert.ToHexString(SHA256.HashData(helper))[..8]}.dll");

    private string? RegisteredId => Read(_entryKeys[0]);
    private static string ClassKeyOf(string? id) => $@"CLSID\{id}";
    private static string ServerKeyOf(string? id) => $@"CLSID\{id}\InprocServer32";

    public static RightClickMenu ForThisUser(bool forDragging = false, string? exePath = null)
    {
        using var stream = typeof(RightClickMenu).Assembly.GetManifestResourceStream("PackIt.Menu.dll")!;
        var helper = new byte[stream.Length];
        stream.ReadExactly(helper);
        return new(Registry.CurrentUser.CreateSubKey(@"Software\Classes"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PackIt"), helper, exePath ?? Environment.ProcessPath!, forDragging);
    }

    public bool IsEnabled => RegisteredId is not null;

    public string? Program => IsEnabled ? Read(ClassKeyOf(RegisteredId), MenuEntry.ProgramValue) : null;

    public void Enable()
    {
        Directory.CreateDirectory(folder);
        if (!File.Exists(_helperPath) || !File.ReadAllBytes(_helperPath).AsSpan().SequenceEqual(helper)) File.WriteAllBytes(_helperPath, helper);
        var previous = RegisteredId;
        Write(ClassKeyOf(_id), "PackIt right-click menu", (MenuEntry.ProgramValue, exePath));
        if (forDragging) Write(ClassKeyOf(_id), "PackIt right-click menu", (MenuEntry.DraggingValue, "yes"));
        Write(ServerKeyOf(_id), _helperPath, ("ThreadingModel", "Apartment"));
        foreach (var key in _entryKeys) Write(key, _id);
        if (previous != _id) DeleteClass(previous);
        DeleteUnusedHelpers();
    }

    public void Disable()
    {
        DeleteClass(RegisteredId);
        foreach (var entry in _entryKeys)
        {
            classes.DeleteSubKey(entry, throwOnMissingSubKey: false);
            // The keys around the entry are shared with other programs, so they go only if nothing is left in them.
            for (var key = Path.GetDirectoryName(entry); !string.IsNullOrEmpty(key) && IsEmpty(key); key = Path.GetDirectoryName(key))
                classes.DeleteSubKey(key, throwOnMissingSubKey: false);
        }
        DeleteUnusedHelpers();
    }

    /// <summary>
    /// Keeps the entry working after PackIt.exe was moved or replaced by a newer version. When the entry is off, deletes files
    /// that Explorer was still using when it was turned off. Returns whether the entry was changed.
    /// </summary>
    public bool Refresh()
    {
        if (!IsEnabled)
        {
            DeleteUnusedHelpers();
            return false;
        }
        var program = Program;
        var isOurs = string.Equals(program, exePath, StringComparison.OrdinalIgnoreCase);
        var isCurrent = _entryKeys.All(key => Read(key) == _id) && Read(ServerKeyOf(_id)) == _helperPath && File.Exists(_helperPath);
        if (File.Exists(program) && (!isOurs || isCurrent)) return false;
        Enable();
        return true;
    }

    /// <summary>
    /// For when PackIt is uninstalled and cannot try again later. Files that Explorer still uses cannot be deleted, but they can
    /// be moved to the folder for temporary files.
    /// </summary>
    public void RemoveLeftovers() => DeleteUnusedHelpers(moveIfInUse: true);

    /// <summary>Makes Explorer notice the change at once.</summary>
    public static void TellExplorer()
    {
        const int associationsChanged = 0x08000000;
        SHChangeNotify(associationsChanged, 0, 0, 0);
    }

    private string? Read(string key, string? name = null)
    {
        using var opened = classes.OpenSubKey(key);
        return opened?.GetValue(name) as string;
    }

    private void Write(string key, string value, params ReadOnlySpan<(string Name, string Value)> more)
    {
        using var opened = classes.CreateSubKey(key);
        opened.SetValue(null, value);
        foreach (var (name, text) in more) opened.SetValue(name, text);
    }

    /// <summary>Deletes a registration, but only one that PackIt made. An empty id would mean those of all programs.</summary>
    private void DeleteClass(string? id)
    {
        if (Guid.TryParse(id, out _) && Read(ClassKeyOf(id), MenuEntry.ProgramValue) is not null) classes.DeleteSubKeyTree(ClassKeyOf(id));
    }

    private bool IsEmpty(string key)
    {
        using var opened = classes.OpenSubKey(key);
        return opened is { SubKeyCount: 0, ValueCount: 0 };
    }

    /// <summary>The submenu and the entry for dragging use the same file, so it stays for as long as either is on.</summary>
    private void DeleteUnusedHelpers(bool moveIfInUse = false)
    {
        if (!Directory.Exists(folder)) return;
        string?[] used = [Read(ServerKeyOf(Read(EntryKey))), Read(ServerKeyOf(Read(DragEntryKey)))];
        foreach (var file in Directory.GetFiles(folder, HelperFiles).Where(f => !used.Contains(f, StringComparer.OrdinalIgnoreCase)))
        {
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use by Explorer. Refresh tries again.
                if (!moveIfInUse) continue;
                try { File.Move(file, Path.Combine(Path.GetTempPath(), $"PackIt-old-{Guid.NewGuid():N}.dll")); }
                catch (Exception again) when (again is IOException or UnauthorizedAccessException) { }
            }
        }
        if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int what, uint flags, nint first, nint second);
}
