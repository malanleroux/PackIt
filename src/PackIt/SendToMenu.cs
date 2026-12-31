using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using PackIt.Core;

namespace PackIt;

/// <summary>
/// PackIt's entry in Explorer's right-click "Send to" menu. Windows builds that menu from the shortcuts in a folder that
/// belongs to the user, so turning it on creates one shortcut and turning it off deletes it. Nothing else is touched.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class SendToMenu(string folder, string exePath) : IExplorerOption
{
    /// <summary>The first argument when files come from this menu. "Open with" passes only the file.</summary>
    public const string Argument = "--send-to";

    private readonly string _shortcut = Path.Combine(folder, "PackIt.lnk");

    public static SendToMenu ForThisUser(string? exePath = null) =>
        new(Environment.GetFolderPath(Environment.SpecialFolder.SendTo, Environment.SpecialFolderOption.Create), exePath ?? Environment.ProcessPath!);

    public bool IsEnabled => File.Exists(_shortcut);

    public string? Program => IsEnabled ? Shortcut.TargetOf(_shortcut) : null;

    public void Enable()
    {
        try
        {
            BusyFile.Retry(() => Shortcut.Save(_shortcut, exePath, Argument, "Pack files or open an archive with PackIt"));
        }
        catch (COMException ex)
        {
            throw new IOException($"Windows could not add PackIt to the Send to menu. ({ex.Message})", ex);
        }
    }

    public void Disable() => BusyFile.Retry(() => File.Delete(_shortcut));

    /// <summary>If PackIt.exe was moved since the entry was made, points the entry at its new place.</summary>
    public void RepairAfterMove()
    {
        if (IsEnabled && !File.Exists(Program)) Enable();
    }
}
