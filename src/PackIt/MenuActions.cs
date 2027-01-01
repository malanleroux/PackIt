using System.Diagnostics;
using PackIt.Core;

namespace PackIt;

/// <summary>Carries out the entries of the right-click menu, each in a small window of its own. The main window stays closed.</summary>
internal static class MenuActions
{
    private delegate OperationResult Work(string archive, string? password, ProgressDialog window, IProgress<ProgressInfo> progress, CancellationToken token);

    public static void Run(string command, string[] files)
    {
        switch (command)
        {
            case MenuEntry.Add: CreateZip(null, files); break;
            case MenuEntry.AddToNamedZip: AddToNamedZip(files, ".zip"); break;
            case MenuEntry.AddToNamedPackIt: AddToNamedZip(files, ArchiveNames.PackItExtension); break;
            case MenuEntry.Extract: ExtractWithOptions(files); break;
            case MenuEntry.ExtractHere: Extract(files, archive => Path.GetDirectoryName(archive)!, mergeSameFolder: false, existing: null); break;
            case MenuEntry.UnPackIt: Extract(files[1..], _ => files[0], mergeSameFolder: false, existing: null); break;
            case MenuEntry.ExtractToFolder: Extract(files, FoldersFor(files), mergeSameFolder: true, existing: null); break;
            case MenuEntry.Test: ForEach(T("Testing"), files, (archive, password, _, progress, token) => ArchiveReader.Test(archive, password, progress, token),
                count => T($"No problems found in {(files.Length == 1 ? Path.GetFileName(files[0]) : T(files.Length, "{0:N0} archive", "{0:N0} archives"))} ({T(count, "{0:N0} file", "{0:N0} files")})")); break;
            default: throw new ArgumentException($"PackIt does not know the option {command}.");
        }
    }

    /// <summary>Asks where and how, then makes the zip. Returns nothing if it was cancelled.</summary>
    public static (string Path, string? Password)? CreateZip(IWin32Window? owner, string[] files)
    {
        using var dialog = new ZipDialog(SafePath.MakeUnique(ArchiveNames.ZipFor(files), Path.Exists), files);
        if (dialog.ShowOver(owner) != DialogResult.OK) return null;
        var (path, options, first) = (dialog.ZipPath, dialog.Options, dialog.FirstFile);
        return ProgressDialog.Run(owner, T("Compressing"), (progress, token) => ZipBuilder.Create(path, files, options, progress, token))
            ? (first, options.Password) : null;
    }

    private static void AddToNamedZip(string[] files, string extension) => ProgressDialog.Run(null, T("Compressing"), (window, progress, token) =>
    {
        var zip = ArchiveNames.ZipToAddTo(files, extension);
        // Another one may be making this same zip right now. Then add to that, instead of replacing it.
        using var turn = ZipTurn.Take(zip, progress, token);
        if (!File.Exists(zip))
        {
            ZipBuilder.Create(zip, files, null, progress, token);
            return;
        }
        var options = new ZipOptions();
        // In a zip with a password, files added without one would be readable by anyone. So ask, as the main window does.
        var listing = ArchiveReader.List(zip, null, token);
        if (listing.Items.Any(i => i.IsEncrypted))
        {
            options = window.Ask(owner =>
            {
                using var dialog = new ZipDialog(listing, files);
                return dialog.ShowOver(owner) == DialogResult.OK ? dialog.Options : null;
            }) ?? throw new OperationCanceledException();
        }
        ZipBuilder.Add(zip, files, "", options, progress, token);
    });

    private static void ExtractWithOptions(string[] archives)
    {
        var single = archives.Length == 1;
        using var dialog = new ExtractDialog(single ? ArchiveNames.FolderFor(archives[0]) : Path.GetDirectoryName(archives[0])!,
            single ? $"\"{Path.GetFileName(archives[0])}\"" : T($"{archives.Length:N0} archives, each to its own folder"));
        if (dialog.ShowOver(null) != DialogResult.OK) return;
        var destination = dialog.Destination;
        var done = Extract(archives, single ? _ => destination : FoldersFor(archives, destination), mergeSameFolder: true, dialog.Existing);
        if (done && dialog.OpenWhenDone) Process.Start(new ProcessStartInfo(destination) { UseShellExecute = true })?.Dispose();
    }

    private static Func<string, string> FoldersFor(string[] archives, string? inside = null)
    {
        var folders = ArchiveNames.FoldersFor(archives, inside);
        return archive => folders[archive];
    }

    /// <param name="existing">What to do with files that already exist; null asks as soon as there is one.</param>
    private static bool Extract(string[] archives, Func<string, string> folderFor, bool mergeSameFolder, ExistingFilePolicy? existing) =>
        ForEach(T("Extracting"), archives, (archive, password, window, progress, token) => ArchiveReader.Extract(
            archive, folderFor(archive), password, null, existing ?? ExistingFilePolicy.KeepBoth, "", progress, token, mergeSameFolder,
            existing is not null ? null : file => (existing = window.Ask(owner => Messages.AskAboutExisting(owner, file))).Value));

    /// <summary>Works through archives in one window. A damaged one does not stop the others. Returns false if cancelled.</summary>
    private static bool ForEach(string title, string[] archives, Work work, Func<int, string>? success = null) => ProgressDialog.Run(null, title, (window, progress, token) =>
    {
        string? password = null; // kept for the next archive, because several often share one
        var count = 0;
        var problems = new List<string>();
        for (var i = 0; i < archives.Length; i++)
        {
            var archive = archives[i];
            var name = Path.GetFileName(archive);
            window.SetTitle(archives.Length == 1 ? $"{title} {name}" : T($"{title} {name} ({i + 1} of {archives.Length})"));
            var isFromBefore = password is not null;
            try
            {
                OperationResult? result = null;
                if (!PasswordDialog.Retry(ref password, pw => { result = work(archive, pw, window, progress, token); return true; },
                        message =>
                        {
                            if (isFromBefore) message = T("This archive has another password than the one before, or it is damaged.");
                            isFromBefore = false;
                            return window.Ask(owner => PasswordDialog.Ask(owner, $"{name}\n\n{message}"));
                        }))
                    throw new OperationCanceledException();
                count += result!.Processed;
                problems.AddRange(result.Errors.Select(e => archives.Length == 1 ? e : $"{name}: {e}"));
            }
            catch (OperationCanceledException) when (problems.Count > 0)
            {
                window.Tell(owner => Messages.ShowProblems(owner, problems)); // those of the archives before this one
                throw;
            }
            catch (Exception ex) when (Messages.IsForUser(ex))
            {
                problems.Add($"{name}: {ex.Message}");
            }
        }
        if (problems.Count > 0) window.Tell(owner => Messages.ShowProblems(owner, problems));
        else if (success is not null) window.Tell(owner => Messages.Show(owner, success(count), StockIconId.Info));
    });
}
