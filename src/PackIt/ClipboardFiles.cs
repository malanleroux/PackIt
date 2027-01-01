using System.Collections.Specialized;
using System.Runtime.InteropServices;
using PackIt.Core;

namespace PackIt;

/// <summary>Files that were copied in PackIt or in another program. Any program can hold the clipboard for a while, and then nobody else gets to it.</summary>
internal static class ClipboardFiles
{
    private static ArchiveException IsBusy(Exception? inner = null) => new(T("Another program is using the clipboard. Try again."), inner);

    /// <summary>Whether there are any. If that cannot be found out, there are none.</summary>
    public static bool Any
    {
        get
        {
            try { return Clipboard.ContainsFileDropList(); }
            catch (ExternalException) { return false; }
        }
    }

    public static string[] Get()
    {
        try { return [.. Clipboard.GetFileDropList().Cast<string>()]; }
        catch (ExternalException ex) { throw IsBusy(ex); }
    }

    /// <summary>Puts files on the clipboard. Windows does not tell when that fails, so this looks whether they are there.</summary>
    public static void Set(string[] files)
    {
        var list = new StringCollection();
        list.AddRange(files);
        try { Clipboard.SetFileDropList(list); }
        catch (ExternalException ex) { throw IsBusy(ex); }
        if (!Get().Intersect(files, StringComparer.OrdinalIgnoreCase).Any()) throw IsBusy();
    }
}
