using PackIt.Core;

namespace PackIt.Cli;

/// <summary>The user typed something that PackIt does not understand. The help explains how to do it.</summary>
internal sealed class UsageException(string message) : ArgumentException(message);

/// <summary>What the user typed, taken apart: a command, what it is about, and options.</summary>
internal sealed class Arguments
{
    private const string To = "--to", Into = "--into", Level = "--level", Method = "--method", Encryption = "--encryption", Password = "--password",
        PasswordFrom = "--password-from", Existing = "--existing", Split = "--split", Quiet = "--quiet", Json = "--json";

    private static readonly string[] WithValue = [To, Into, Level, Method, Encryption, PasswordFrom, Existing, Split], AsksForHelp = ["--help", "-h", "-?", "/?"];

    private static readonly (string Name, string[] Short, string[] Options)[] Commands =
    [
        ("add", ["a"], [Into, Level, Method, Encryption, Password, PasswordFrom, Split, Quiet]),
        ("extract", ["x"], [To, Existing, Password, PasswordFrom, Quiet]),
        ("list", ["l"], [Json, Password, PasswordFrom]),
        ("test", ["t"], [Password, PasswordFrom, Quiet]),
        ("delete", ["d"], [Password, PasswordFrom, Quiet]),
        ("rename", ["rn"], [Password, PasswordFrom, Quiet]),
        ("repair", ["r"], [To, Quiet]),
        ("help", ["h"], []),
        ("version", ["--version"], []),
    ];

    private readonly Dictionary<string, string> _options = [];

    /// <summary>The full name of the command.</summary>
    public string Command { get; }

    /// <summary>The archive and the files or items, in the order they were typed.</summary>
    public List<string> Names { get; } = [];

    public Arguments(string[] args)
    {
        if (args.TakeWhile(a => a != "--").Any(AsksForHelp.Contains)) { Command = "help"; return; }
        var command = Commands.FirstOrDefault(c => c.Name.Equals(args[0], StringComparison.OrdinalIgnoreCase) || c.Short.Contains(args[0].ToLowerInvariant()));
        Command = command.Name ?? throw new UsageException(T($"PackIt does not know the command {args[0]}."));
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--") { Names.AddRange(args[(i + 1)..].Select(Repair)); break; }
            if (!args[i].StartsWith('-') || args[i] == "-") { Names.Add(Repair(args[i])); continue; }

            var (name, value) = args[i].Split('=', 2) is [var left, var right] ? (left, right) : (args[i], null);
            // Repeating what came after it would put the password in a log.
            if (value is not null && name == Password) throw new UsageException(T("Do not type the password itself. Other programs can see what is on a command line. PackIt asks for it after --password."));
            if (!Commands.Any(c => c.Options.Contains(name))) throw new UsageException(T($"PackIt does not know the option {name}. If it is the name of a file, type -- before the first file."));
            if (!command.Options.Contains(name)) throw new UsageException(T($"The option {name} does not work with the command {Command}."));
            if (!WithValue.Contains(name))
            {
                if (value is not null) throw new UsageException(T($"The option {name} does not take a value."));
            }
            else if (value is null)
            {
                if (i + 1 == args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)) throw new UsageException(T($"The option {name} needs a value."));
                value = args[++i];
            }
            if (value?.Length == 0) throw new UsageException(T($"The option {name} needs a value."));
            if (!_options.TryAdd(name, Repair(value ?? ""))) throw new UsageException(T($"The option {name} can be used only once."));
        }
    }

    public string? Destination => _options.GetValueOrDefault(To);
    public string? FolderInArchive => _options.GetValueOrDefault(Into);
    public string? PasswordSource => _options.GetValueOrDefault(PasswordFrom);
    /// <summary>The size of the files to cut a new archive into, or 0.</summary>
    public long PartSize => !_options.TryGetValue(Split, out var typed) ? 0
        : SplitFiles.ParseSize(typed) ?? throw new UsageException(T($"The option {Split} needs a size such as 20MB or 4GB, not {typed}."));

    public bool AskPassword => _options.ContainsKey(Password);
    public bool IsQuiet => _options.ContainsKey(Quiet);
    public bool IsJson => _options.ContainsKey(Json);

    /// <summary>The choices are the names of the values in the code, so new ones are known here at once.</summary>
    public TEnum? LevelAs<TEnum>() where TEnum : struct, Enum => Choice<TEnum>(Level);
    public TEnum? MethodAs<TEnum>() where TEnum : struct, Enum => Choice<TEnum>(Method);

    public const string NoEncryption = "none";

    /// <summary>Whether the user wants files without a password, also beside others that have one.</summary>
    public bool IsWithoutEncryption => NoEncryption.Equals(_options.GetValueOrDefault(Encryption), StringComparison.OrdinalIgnoreCase);
    public TEnum? EncryptionAs<TEnum>() where TEnum : struct, Enum => IsWithoutEncryption ? null : Choice<TEnum>(Encryption, NoEncryption);

    /// <summary>One of some words, or null if the option was left out.</summary>
    public string? ExistingAs(params string[] words) => _options.TryGetValue(Existing, out var typed) ? Find(Existing, typed, words) : null;

    /// <summary>"Aes256, ZipCrypto" as it is typed: "aes256, zipcrypto".</summary>
    public static string[] WordsFor<TEnum>() where TEnum : struct, Enum => [.. Enum.GetNames<TEnum>().Select(n => n.ToLowerInvariant())];

    private TEnum? Choice<TEnum>(string option, params string[] more) where TEnum : struct, Enum =>
        _options.TryGetValue(option, out var typed) ? Enum.Parse<TEnum>(Find(option, typed, [.. WordsFor<TEnum>(), .. more]), ignoreCase: true) : null;

    private static string Find(string option, string typed, string[] words) =>
        words.FirstOrDefault(w => w.Equals(typed, StringComparison.OrdinalIgnoreCase))
        ?? throw new UsageException(T($"The option {option} cannot be {typed}. Choose one of these: {string.Join(", ", words)}."));

    /// <summary>
    /// Windows turns "D:\My files\" into D:\My files" because \" stands for a quote there. No file has a quote in its name, so this is
    /// what happened.
    /// </summary>
    private static string Repair(string path)
    {
        if (path.EndsWith('"')) path = path[..^1] + '\\';
        return !path.Contains('"') ? path : throw new UsageException(T($"Leave out the \\ just before a closing quote. Windows takes everything after it for the same name: {path}"));
    }
}
