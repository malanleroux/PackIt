using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using PackIt.Core;

namespace PackIt;

/// <summary>
/// Lets the user type "packit" in a terminal. The small program for that is inside PackIt.exe. Turning this on puts it in a folder of
/// its own, and that folder in the PATH of this user, where Windows looks for programs.
/// </summary>
/// <param name="environment">The registry key with the variables of the user.</param>
/// <param name="tool">The contents of the small program.</param>
[SupportedOSPlatform("windows")]
internal sealed class CommandLine(RegistryKey environment, string folder, Func<Stream> tool, string exePath) : IExplorerOption
{
    private const string Variable = "Path";
    private readonly string _tool = Path.Combine(folder, "packit.exe"), _owner = Path.Combine(folder, "belongs-to.txt");

    public static CommandLine ForThisUser(string? exePath = null) => new(
        Registry.CurrentUser.CreateSubKey("Environment"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PackIt", "Command line"),
        OpenTool, exePath ?? Environment.ProcessPath!);

    /// <summary>The small program, which also unpacks the archives that unpack themselves.</summary>
    public static Stream OpenTool() => typeof(CommandLine).Assembly.GetManifestResourceStream("packit.exe")!;

    private string[] Folders => (environment.GetValue(Variable, "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "").Split(';');

    private bool IsOurs(string entry) => Path.TrimEndingDirectorySeparator(entry.Trim()).Equals(folder, StringComparison.OrdinalIgnoreCase);

    public bool IsEnabled => File.Exists(_tool) && Folders.Any(IsOurs);

    public string? Program => IsEnabled && File.Exists(_owner) ? File.ReadAllText(_owner) : null;

    public void Enable()
    {
        // Several windows that open right after an update all want to do this.
        using var others = new Mutex(false, "PackIt command line");
        try { others.WaitOne(); }
        catch (AbandonedMutexException) { /* one of them was ended by force. Now it is our turn. */ }
        try { PutInPlace(); }
        finally { others.ReleaseMutex(); }
    }

    private void PutInPlace()
    {
        Directory.CreateDirectory(folder);
        if (!IsCurrent)
        {
            try
            {
                using (var from = tool())
                using (var to = File.Create(Unfinished)) from.CopyTo(to);
                try { BusyFile.Retry(() => File.Move(Unfinished, _tool, overwrite: true)); }
                catch (Exception ex) when (IsBusy(ex))
                {
                    var old = MoveAside();
                    try { BusyFile.Retry(() => File.Move(Unfinished, _tool)); }
                    catch { File.Move(old, _tool); throw; }
                }
            }
            finally { BusyFile.DeleteTemporary(Unfinished); }
        }
        if (!File.Exists(_owner) || File.ReadAllText(_owner) != exePath) File.WriteAllText(_owner, exePath);
        if (!Folders.Any(IsOurs)) SetFolders([.. Folders.SkipLast(Folders[^1].Length == 0 ? 1 : 0), folder]);
    }

    public void Disable()
    {
        // If this fails, the rest stays too, so that it can be tried again.
        try { BusyFile.Retry(() => { if (File.Exists(_tool)) File.Delete(_tool); }); }
        catch (Exception ex) when (IsBusy(ex)) { MoveAside(); }
        if (Folders.Any(IsOurs)) SetFolders([.. Folders.Where(f => !IsOurs(f))]);
        if (!Directory.Exists(folder)) return;
        File.Delete(Unfinished);
        File.Delete(_owner);
        if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }

    private string Unfinished => _tool + ".new";

    private static bool IsBusy(Exception ex) => ex is IOException or UnauthorizedAccessException;

    /// <summary>While a command is still running, its program cannot be deleted or replaced, but it can be moved.</summary>
    private string MoveAside()
    {
        var old = TempFolders.ForOldProgram(".exe");
        File.Move(_tool, old);
        return old;
    }

    /// <summary>After PackIt was replaced by a newer version or moved, does the same with the small program.</summary>
    public void Refresh()
    {
        if (!IsEnabled) return;
        var program = Program;
        var isOurs = string.Equals(program, exePath, StringComparison.OrdinalIgnoreCase);
        if (!File.Exists(program) || (isOurs && !IsCurrent)) Enable();
    }

    private bool IsCurrent
    {
        get
        {
            if (!File.Exists(_tool)) return false;
            using var ours = tool();
            using var there = new FileStream(_tool, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (ours.Length != there.Length) return false;
            byte[] a = new byte[64 * 1024], b = new byte[a.Length];
            for (int read; (read = ours.ReadAtLeast(a, a.Length, throwOnEndOfStream: false)) > 0;)
                if (there.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) != read || !a.AsSpan(0, read).SequenceEqual(b.AsSpan(0, read))) return false;
            return true;
        }
    }

    private void SetFolders(string[] folders)
    {
        // Other entries may hold variables such as %USERPROFILE%, which only work in this kind of value.
        var kind = environment.GetValueNames().Contains(Variable, StringComparer.OrdinalIgnoreCase) ? environment.GetValueKind(Variable) : RegistryValueKind.ExpandString;
        environment.SetValue(Variable, string.Join(';', folders), kind);
        // Terminals that are opened from now on should see it.
        const int everyone = 0xFFFF, settingChanged = 0x1A, notIfHung = 2;
        SendMessageTimeout(everyone, settingChanged, 0, "Environment", notIfHung, 1000, out _);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeout(nint window, int message, nint wParam, string lParam, int flags, int timeout, out nint result);
}
