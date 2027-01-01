namespace PackIt.Core;

/// <summary>What is to change in an archive. It means the same for every type of archive.</summary>
/// <param name="NewPath">Gets the path of an existing item, as <see cref="ArchiveItem.Path"/> gives it, and returns the path that it
/// should have: the same one, another one, or null to leave the item out.</param>
/// <param name="Added">Files and folders that are added. An item that they replace has to be left out by <paramref name="NewPath"/>.</param>
internal sealed record Changes(Func<string, string?> NewPath, IReadOnlyList<InputFile> Added)
{
    /// <summary>Whether an item that is left out goes because a folder that it is in goes as a whole.</summary>
    public Func<string, bool> GoesWithFolder { get; init; } = _ => false;
}
