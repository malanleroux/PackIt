namespace PackIt.Core;

/// <summary>Turns untrusted names from an archive into paths that cannot leave the destination folder.</summary>
public static class SafePath
{
    private static readonly char[] Invalid = ['<', '>', ':', '"', '|', '?', '*'];

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Returns a relative '/'-separated path, or an empty string if nothing usable remains.</summary>
    public static string Normalize(string? archiveName)
    {
        var parts = (archiveName ?? "").Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count > 0 && parts[0].Length == 2 && parts[0][1] == ':' && char.IsAsciiLetter(parts[0][0]))
            parts.RemoveAt(0);
        return string.Join('/', parts.Where(p => p is not ("." or "..")).Select(CleanSegment));
    }

    /// <summary>Whether Windows allows this as the name of one file or folder.</summary>
    public static bool IsValidName(string name) => name.Length > 0 && !name.Contains('/') && Normalize(name) == name;

    public static string InvalidName => T("Windows does not allow this name. It cannot be empty, end with a dot or a space, or contain any of these characters: \\ / : * ? \" < > |");

    private static string CleanSegment(string segment)
    {
        var chars = segment.Select(c => c < 32 || Invalid.Contains(c) ? '_' : c).ToArray();
        var clean = new string(chars);
        // Windows silently drops trailing dots and spaces, which could make two names collide.
        var trimmed = clean.TrimEnd('.', ' ');
        clean = trimmed + new string('_', clean.Length - trimmed.Length);
        return Reserved.Contains(clean.Split('.')[0].TrimEnd()) ? "_" + clean : clean;
    }

    public static string Combine(string destination, string normalizedPath)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        var full = Path.GetFullPath(Path.Combine(root, normalizedPath.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new ArchiveException($"Blocked unsafe path in archive: {normalizedPath}");
        return full;
    }

    /// <summary>"report.txt" becomes "report (2).txt", and so on, until <paramref name="taken"/> says it is free.</summary>
    public static string MakeUnique(string path, Func<string, bool> taken)
    {
        if (!taken(path)) return path;
        var slash = path.LastIndexOfAny(['/', '\\']);
        var dir = path[..(slash + 1)];
        var name = path[(slash + 1)..];
        var ext = Path.GetExtension(name);
        if (name.EndsWith(".tar" + ext, StringComparison.OrdinalIgnoreCase) && ext.Length > 0) ext = name[^(4 + ext.Length)..];
        var stem = name[..^ext.Length];
        for (var i = 2; ; i++)
        {
            var candidate = $"{dir}{stem} ({i}){ext}";
            if (!taken(candidate)) return candidate;
        }
    }
}
