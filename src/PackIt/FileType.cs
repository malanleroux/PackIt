using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;
using PackIt.Core;

namespace PackIt;

/// <summary>Makes .packit files open in PackIt and show its icon. This is registered for this user only.</summary>
[SupportedOSPlatform("windows")]
internal sealed class FileType(RegistryKey classes, string exePath) : IExplorerOption
{
    private const string ExtensionKey = ArchiveNames.PackItExtension, TypeKey = "PackIt.Archive", CommandKey = TypeKey + @"\shell\open\command";

    public static FileType ForThisUser(string? exePath = null) => new(Registry.CurrentUser.CreateSubKey(@"Software\Classes"), exePath ?? Environment.ProcessPath!);

    public bool IsEnabled => Read(ExtensionKey) == TypeKey;

    public string? Program => IsEnabled ? Read(CommandKey)?.Split('"').ElementAtOrDefault(1) : null;

    public void Enable()
    {
        Write(TypeKey, T("PackIt archive"));
        Write(TypeKey + @"\DefaultIcon", $"\"{exePath}\",0");
        Write(CommandKey, $"\"{exePath}\" \"%1\"");
        Write(ExtensionKey, TypeKey);
    }

    public void Disable()
    {
        classes.DeleteSubKeyTree(TypeKey, throwOnMissingSubKey: false);
        if (!IsEnabled) return;
        bool isEmpty;
        using (var key = classes.OpenSubKey(ExtensionKey, writable: true)!)
        {
            key.DeleteValue("");
            isEmpty = key is { SubKeyCount: 0, ValueCount: 0 };
        }
        // Another program may have added something of its own.
        if (isEmpty) classes.DeleteSubKey(ExtensionKey);
    }

    /// <summary>If PackIt.exe was moved, points the files at its new place. Returns whether that was needed.</summary>
    public bool RepairAfterMove()
    {
        if (!IsEnabled || File.Exists(Program)) return false;
        Enable();
        return true;
    }

    /// <summary>The program that Windows really uses. A choice made with "Open with > Always" counts for more than this registration.</summary>
    public static string? ProgramInUse()
    {
        const int executable = 2;
        var path = new StringBuilder(1024);
        var length = path.Capacity;
        return AssocQueryString(0, executable, ExtensionKey, null, path, ref length) == 0 ? path.ToString() : null;
    }

    [DllImport("shlwapi.dll", EntryPoint = "AssocQueryStringW", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryString(uint flags, int what, string extension, string? verb, StringBuilder result, ref int length);

    private string? Read(string key)
    {
        using var opened = classes.OpenSubKey(key);
        return opened?.GetValue(null) as string;
    }

    private void Write(string key, string value)
    {
        using var opened = classes.CreateSubKey(key);
        opened.SetValue(null, value);
    }
}
