using System.Globalization;
using System.Text;
using PackIt.Core;

namespace PackIt.Cli;

/// <summary>Carries out one command line.</summary>
internal sealed class Commands(Terminal terminal, CancellationToken token)
{
    /// <summary>What the program returns to whoever started it. With several archives, the highest one counts.</summary>
    public const int Fine = 0, Problems = 1, Failed = 2, NeedsPassword = 3, Stopped = 130;

    private const string Ask = "ask", Replace = "replace", Skip = "skip", Keep = "keep";

    private Arguments _arguments = null!;
    private string? _password;
    private bool _isGiven; // the password comes from a file or another program, so asking for another one is no use
    private ExistingFilePolicy? _existing;

    public int Run(string[] args)
    {
        if (args.Length == 0)
        {
            terminal.Say(Help.Text);
            return Failed;
        }
        return Guard(null, () =>
        {
            _arguments = new Arguments(args);
            switch (_arguments.Command)
            {
                case "help": terminal.Say(Help.Text); return Fine;
                case "version": terminal.Say(Help.Version); return Fine;
            }
            _password = GivenPassword();
            return _arguments.Command switch
            {
                "add" => Add(),
                "extract" => Extract(),
                "list" => List(),
                "test" => Test(),
                "delete" => Delete(),
                "repair" => Repair(),
                _ => Rename(),
            };
        });
    }

    /// <summary>Does something, and turns what goes wrong into a message and a number.</summary>
    /// <param name="name">The archive it is about, if there are several.</param>
    private int Guard(string? name, Func<int> work)
    {
        try { return work(); }
        catch (OperationCanceledException) when (name is null)
        {
            terminal.Complain(T("Stopped."));
            return Stopped;
        }
        catch (Exception ex) when (ex is ArchiveException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            terminal.Complain(name is null ? ex.Message : $"{name}: {ex.Message}");
            if (ex is UsageException) terminal.Complain(T("Type packit help to see what is possible."));
            return ex is ArchivePasswordException ? NeedsPassword : Failed;
        }
    }

    private int Add()
    {
        if (_arguments.Names is not [var typed, _, ..]) throw new UsageException(T("Type the name of an archive, and then the files and folders to add to it."));
        var archive = Path.GetFullPath(File.Exists(typed) ? typed : ArchiveNames.WithZipExtension(typed));
        var type = ArchiveNames.NewExtensionOf(archive);
        // Without this, "a.rar" would become "a.rar.packit".
        if (!File.Exists(typed) && ArchiveNames.IsArchive(typed) && ArchiveNames.NewExtensionOf(typed) is null && Path.GetExtension(typed).ToLowerInvariant() is not (".jar" or ".nupkg"))
            throw new ArchiveException(T($"PackIt cannot make this type of archive. Choose one of these: {string.Join(", ", ArchiveNames.NewExtensions)}."));
        if (Path.GetDirectoryName(archive) is { } parent && !Directory.Exists(parent)) throw new DirectoryNotFoundException(T($"The folder {parent} does not exist."));

        var files = Wildcards.OnDisk(_arguments.Names[1..], onlyFiles: false);
        var folder = (_arguments.FolderInArchive ?? "").Replace('\\', '/').Trim('/');
        if (SafePath.Normalize(folder) != folder) throw new UsageException(T($"A folder in an archive cannot be called {folder}."));

        // The others have one method and one way to encrypt, so a choice would be ignored.
        var (method, encryption) = (_arguments.MethodAs<PackMethod>(), _arguments.EncryptionAs<ZipEncryptionMethod>());
        if (type is ArchiveNames.SevenZipExtension or ArchiveNames.TarGzExtension)
        {
            if (method is not null) throw new UsageException(T($"The option --method does not work with {type} files."));
            if (encryption is not null) throw new UsageException(T($"The option --encryption does not work with {type} files."));
        }
        if (_arguments.IsWithoutEncryption && _password is not null) throw new UsageException(T("A password and --encryption none do not go together."));
        if (encryption is not null && _password is null) _password = AskNewPassword(null);

        var partSize = _arguments.PartSize;
        if (type == ArchiveNames.ProgramExtension && File.Exists(archive)) throw new ArchiveException(T($"{archive} exists already. A program that unpacks itself cannot be changed."));
        ThrowIfThere();

        // Another PackIt may be making this archive right now. Then this adds to it, instead of replacing it.
        using var turn = ZipTurn.Take(archive, terminal, token);
        ThrowIfThere();
        var exists = File.Exists(archive);
        if (exists && !_arguments.IsWithoutEncryption)
        {
            // Files without a password would be readable by anyone, which is easy to overlook beside files that have one.
            var hasPassword = WithPassword(archive, pw => ArchiveReader.List(archive, pw, token)).Items.Any(i => i.IsEncrypted);
            if (hasPassword && _password is null)
            {
                if (!terminal.CanAsk) throw new ArchivePasswordException(T("This archive has files with a password. Give the new files one with --password-from, or add them without with --encryption none."));
                _password = AskNewPassword(T("This archive has files with a password. Type one for the new files:"));
            }
        }
        var options = new ZipOptions(_arguments.LevelAs<ZipLevel>() ?? ZipLevel.Normal, _password, encryption ?? ZipEncryptionMethod.Aes256, method ?? PackMethod.Deflate, partSize,
            // This program is also what such a file starts with.
            () => new FileStream(Environment.ProcessPath!, FileMode.Open, FileAccess.Read, FileShare.Read));
        if (exists)
        {
            var added = ZipBuilder.Add(archive, files, folder, options, terminal, token, _password);
            return Finish(added, T($"Added to {archive}. Files: {added.Processed}"));
        }
        var made = ZipBuilder.Create(archive, files, options, terminal, token, folder);
        return Finish(made, T($"Made {(partSize > 0 ? SplitFiles.PartName(archive, 1) : archive)}. Files: {made.Processed}"));

        // Adding to a split archive is not possible, and replacing it is not what somebody who adds files expects.
        void ThrowIfThere()
        {
            if (partSize > 0 && new[] { archive, SplitFiles.PartName(archive, 1) }.FirstOrDefault(File.Exists) is { } there)
                throw new ArchiveException(T($"{there} exists already. Only a new archive can be split."));
        }
    }

    private int Repair()
    {
        if (_arguments.Names is not [var typed]) throw new UsageException(T("Type the name of the archive to repair."));
        var archive = OnlyOne(typed);
        var target = _arguments.Destination is { } to ? Path.GetFullPath(to) : ArchiveRepair.NameFor(archive);
        if (Path.Exists(target)) throw new ArchiveException(T($"{target} already exists."));
        var result = ArchiveRepair.Repair(archive, target, terminal, token);
        foreach (var lost in result.Lost) terminal.Complain(T($"Lost: {lost}"));
        if (result.Warning is { } warning) terminal.Complain(warning);
        if (_arguments.IsQuiet) terminal.ClearProgress();
        else terminal.Say(T($"Made {target}. Files: {result.Saved}"));
        return result.Lost.Count == 0 && result.Warning is null ? Fine : Problems;
    }

    private int Extract()
    {
        if (_arguments.Names is not [var typed, .. var items]) throw new UsageException(T("Type the name of the archive to extract."));
        var destination = Path.GetFullPath(_arguments.Destination ?? ".");
        var choice = _arguments.ExistingAs(Ask, Replace, Skip, Keep);
        if (choice == Ask && !terminal.CanAsk) throw new UsageException(T("Nobody can answer questions here. Choose replace, skip or keep for --existing."));
        _existing = choice switch
        {
            Replace => ExistingFilePolicy.Overwrite,
            Skip => ExistingFilePolicy.Skip,
            Keep => ExistingFilePolicy.KeepBoth,
            _ => terminal.CanAsk ? null : ExistingFilePolicy.KeepBoth,
        };
        return ForEach([typed], archive =>
        {
            var result = WithPassword(archive, pw =>
            {
                var paths = items.Count == 0 ? null : Wildcards.InArchive(ArchiveReader.List(archive, pw, token).Items, items);
                return ArchiveReader.Extract(archive, destination, pw, paths, _existing ?? ExistingFilePolicy.KeepBoth, "", terminal, token,
                    ask: _existing is null ? AskAboutExisting : null);
            });
            return (result, result.Skipped == 0 ? T($"Extracted to {destination}. Files: {result.Processed}")
                : T($"Extracted to {destination}. Files: {result.Processed}. Left out because they were there already: {result.Skipped}"));
        });
    }

    private ExistingFilePolicy AskAboutExisting(string file)
    {
        terminal.Complain(T($"{file} already exists."));
        var answer = terminal.AskKey(T("Files that are already there: r = replace them, s = skip them, k = keep both, Esc = stop"), "rsk", token) switch
        {
            'r' => ExistingFilePolicy.Overwrite,
            's' => ExistingFilePolicy.Skip,
            _ => ExistingFilePolicy.KeepBoth,
        };
        _existing = answer; // also for the next archive
        return answer;
    }

    private int Test()
    {
        if (_arguments.Names.Count == 0) throw new UsageException(T("Type the names of the archives to test."));
        return ForEach(_arguments.Names, archive =>
        {
            var result = WithPassword(archive, pw => ArchiveReader.Test(archive, pw, terminal, token));
            return (result, result.Errors.Count == 0 ? T($"{archive}: No problems found. Files: {result.Processed}")
                : T($"{archive}: This archive is damaged. Problems: {result.Errors.Count}. Files without problems: {result.Processed}"));
        });
    }

    private int List()
    {
        if (_arguments.Names is not [var typed, .. var names]) throw new UsageException(T("Type the name of the archive to list."));
        var archive = OnlyOne(typed);
        var listing = WithPassword(archive, pw => ArchiveReader.List(archive, pw, token));
        var items = listing.Items;
        if (names.Count > 0)
        {
            var selection = Wildcards.InArchive(items, names).ToHashSet(StringComparer.Ordinal);
            items = [.. items.Where(i => ArchiveReader.IsSelected(i.Path, selection))];
        }
        if (_arguments.IsJson) WriteJson(archive, listing, items);
        else WriteTable(archive, listing, items);
        terminal.Flush();
        return Fine;
    }

    /// <summary>The same in every language and time zone, and without separators in numbers: some of those are missing in old character sets.</summary>
    private void WriteTable(string archive, ArchiveListing listing, IReadOnlyList<ArchiveItem> items)
    {
        string[] titles = [T("Modified"), T("Size"), T("Packed"), T("Method"), T("Name")];
        static string Time(ArchiveItem i) => i.Modified?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "";
        static string Number(ArchiveItem i, long number) => i.IsDirectory ? "" : number.ToString(CultureInfo.InvariantCulture);
        int WidthOf(int column, Func<ArchiveItem, int> length) => Math.Max(titles[column].Length, items.Count == 0 ? 0 : items.Max(length));
        int[] widths = [WidthOf(0, i => Time(i).Length), WidthOf(1, i => Number(i, i.Size).Length), WidthOf(2, i => Number(i, i.CompressedSize).Length), WidthOf(3, i => i.Method.Length)];

        void Row(string time, string size, string packed, string method, string name) =>
            terminal.Write($"{time.PadRight(widths[0])}  {size.PadLeft(widths[1])}  {packed.PadLeft(widths[2])}  {method.PadRight(widths[3])}  {name}");
        Row(titles[0], titles[1], titles[2], titles[3], titles[4]);
        foreach (var i in items)
        {
            token.ThrowIfCancellationRequested();
            Row(Time(i), Number(i, i.Size), Number(i, i.CompressedSize), i.Method, i.IsDirectory ? i.Path + "/" : i.Path);
        }
        terminal.Write("");
        terminal.Write(T($"Type: {listing.Format}. Files: {items.Count(i => !i.IsDirectory)}. Folders: {items.Count(i => i.IsDirectory)}. Size: {ArchiveItem.TotalSize(items)}. Size of the archive: {new FileInfo(archive).Length}"));
    }

    private void WriteJson(string archive, ArchiveListing listing, IReadOnlyList<ArchiveItem> items)
    {
        terminal.Write($"{{\"archive\":{Json(archive)},\"type\":{Json(listing.Format)},\"items\":[");
        for (var i = 0; i < items.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var item = items[i];
            terminal.Write($"{{\"path\":{Json(item.Path)},\"isFolder\":{(item.IsDirectory ? "true" : "false")},\"size\":{item.Size},\"packed\":{item.CompressedSize},"
                + $"\"modified\":{Json(item.Modified?.ToString("s", CultureInfo.InvariantCulture))},\"isEncrypted\":{(item.IsEncrypted ? "true" : "false")},"
                + $"\"method\":{Json(item.Method)},\"crc32\":{Json(item.Crc?.ToString("X8", CultureInfo.InvariantCulture))}}}{(i < items.Count - 1 ? "," : "")}");
        }
        terminal.Write("]}");
    }

    /// <summary>Only ASCII, which every code page has. Half of a character, which Windows allows in names, survives as well.</summary>
    private static string Json(string? text)
    {
        if (text is null) return "null";
        var result = new StringBuilder("\"");
        foreach (var c in text)
        {
            if (c is '"' or '\\') result.Append('\\').Append(c);
            else if (c is >= ' ' and <= '~') result.Append(c);
            else result.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
        }
        return result.Append('"').ToString();
    }

    private int Delete()
    {
        if (_arguments.Names is not [var typed, _, ..]) throw new UsageException(T("Type the name of the archive, and then what to delete from it."));
        var archive = OnlyOne(typed);
        var result = WithPassword(archive, pw =>
        {
            var paths = Wildcards.InArchive(ArchiveReader.List(archive, pw, token).Items, _arguments.Names[1..]);
            return ZipBuilder.Delete(archive, paths, terminal, token, pw);
        });
        return Finish(result, T($"Deleted from {archive}. Files and folders: {result.Processed}"));
    }

    private int Rename()
    {
        if (_arguments.Names is not [var typed, var old, var wanted]) throw new UsageException(T("Type the name of the archive, the name of an item in it, and the new name."));
        var archive = OnlyOne(typed);
        var newPath = wanted.Replace('\\', '/').Trim('/');
        var result = WithPassword(archive, pw =>
        {
            var paths = Wildcards.InArchive(ArchiveReader.List(archive, pw, token).Items, [old]);
            if (paths.Count > 1) throw new ArchiveException(T($"More than one item fits {old}. Only one can be renamed at a time."));
            return ZipBuilder.Rename(archive, paths[0], newPath, terminal, token, pw);
        });
        return Finish(result, T($"Renamed in {archive}. Files and folders: {result.Processed}"));
    }

    private static string OnlyOne(string typed) =>
        Wildcards.OnDisk([typed], onlyFiles: true) is [var archive] ? archive : throw new ArchiveException(T($"More than one archive fits {typed}. Type the name of one."));

    /// <summary>Works through archives. A damaged one does not stop the others.</summary>
    private int ForEach(IEnumerable<string> typed, Func<string, (OperationResult Result, string Message)> work)
    {
        var archives = Wildcards.OnDisk(typed, onlyFiles: true);
        var worst = Fine;
        foreach (var archive in archives)
        {
            int Work()
            {
                var (result, message) = work(archive);
                return Finish(result, message);
            }
            worst = Math.Max(worst, archives.Count == 1 ? Work() : Guard(archive, Work));
        }
        return worst;
    }

    private int Finish(OperationResult result, string message)
    {
        foreach (var error in result.Errors) terminal.Complain(error);
        if (_arguments.IsQuiet) terminal.ClearProgress();
        else terminal.Say(message);
        return result.Errors.Count == 0 ? Fine : Problems;
    }

    /// <summary>The password that comes with the command line, or null.</summary>
    private string? GivenPassword()
    {
        if (_arguments.PasswordSource is not { } source)
            return !_arguments.AskPassword ? null : _arguments.Command == "add" ? AskNewPassword(null) : AskFor(T("Password:"));
        if (_arguments.AskPassword) throw new UsageException(T("Use either --password or --password-from."));
        // What someone types would be visible, so that is a question like any other.
        if (source == "-" && terminal.CanAsk) return AskFor(T("Password:"));
        _isGiven = true;
        if (source == "-") return PasswordFile.Read(terminal.Input(), terminal.InputEncoding, token);
        using var file = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return PasswordFile.Read(file, null, token);
    }

    private string AskFor(string question)
    {
        if (!terminal.CanAsk) throw new ArchivePasswordException(T("Nobody can type a password here. Use --password-from."));
        var password = terminal.AskPassword(question, token);
        return password.Length > 0 ? password : throw new ArchivePasswordException(T("The password is empty."));
    }

    /// <summary>Asks twice, because nobody can see a typing mistake.</summary>
    private string AskNewPassword(string? question)
    {
        while (true)
        {
            var password = AskFor(question ?? T("Password for the new files:"));
            if (terminal.AskPassword(T("Once more:"), token) == password) return password;
            terminal.Complain(T("The passwords are not the same. Try again."));
        }
    }

    /// <summary>Asks for the password if an archive has one, and again if it is wrong. It is kept for the next archive.</summary>
    private TResult WithPassword<TResult>(string archive, Func<string?, TResult> work)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return work(_password); }
            catch (ArchivePasswordException ex) when (!_isGiven && terminal.CanAsk && attempt <= 3)
            {
                terminal.Complain($"{archive}: {ex.Message}");
                _password = AskFor(T("Password:"));
            }
            catch (ArchivePasswordException ex) when (_password is null)
            {
                throw new ArchivePasswordException(T("This archive is password protected. Give the password with --password-from."), ex);
            }
        }
    }
}
