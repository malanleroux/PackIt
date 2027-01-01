using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Text;
using PackIt.Core;

namespace PackIt;

/// <summary>Reads, writes and deletes the .lnk files of Windows. Virus scanners look at new ones, so this waits for them.</summary>
[SupportedOSPlatform("windows")]
internal static class Shortcut
{
    public static void Save(string shortcut, string program, string arguments, string description) => BusyFile.Retry(() => Use(link =>
    {
        link.SetPath(program);
        link.SetArguments(arguments);
        link.SetDescription(description);
        ((IPersistFile)link).Save(shortcut, true);
    }));

    public static void Delete(string shortcut) => BusyFile.Retry(() => File.Delete(shortcut));

    public static string TargetOf(string shortcut)
    {
        var path = new StringBuilder(1024);
        BusyFile.Retry(() => Use(link =>
        {
            ((IPersistFile)link).Load(shortcut, 0);
            link.GetPath(path, path.Capacity, 0, 0);
        }));
        return path.ToString();
    }

    private static void Use(Action<IShellLink> use)
    {
        var link = (IShellLink)new ShellLink();
        try { use(link); }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    // Every method up to the last one used must be listed, in this order.
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLink
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, nint findData, uint flags);
        void GetIDList(out nint list);
        void SetIDList(nint list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int length);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string path);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int length);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int command);
        void SetShowCmd(int command);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(nint window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }
}
