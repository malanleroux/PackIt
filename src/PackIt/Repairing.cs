using PackIt.Core;

namespace PackIt;

/// <summary>Offers to save what is still intact in a damaged archive.</summary>
internal static class Repairing
{
    /// <summary>Tells what is wrong, and repairs the archive if the user wants to. Returns the new archive, or null if there is none.</summary>
    public static string? Offer(IWin32Window owner, string archive, string problem)
    {
        string repair = T("Repair");
        if (!ArchiveRepair.IsPossible(archive))
        {
            Messages.Show(owner, problem, StockIconId.Error);
            return null;
        }
        var target = ArchiveRepair.NameFor(archive);
        var question = T($"PackIt can put everything that is still intact into a new archive, {Path.GetFileName(target)}. The damaged one stays as it is.");
        if (Messages.Show(owner, $"{problem}\n\n{question}", StockIconId.Error, repair, T("Close")) != repair) return null;

        RepairResult? result = null;
        if (!ProgressDialog.Run(owner, T("Repairing"), (progress, token) => result = ArchiveRepair.Repair(archive, target, progress, token))) return null;
        const int limit = 10;
        List<string> lines = [T(result!.Saved, "{0:N0} file was saved.", "{0:N0} files were saved.")];
        if (result.Lost.Count > 0)
        {
            lines.Add("\n" + T(result.Lost.Count, "{0:N0} file was damaged and is lost:", "{0:N0} files were damaged and are lost:"));
            lines.AddRange(result.Lost.Take(limit));
            if (result.Lost.Count > limit) lines.Add("...");
        }
        if (result.Warning is { } warning) lines.Add("\n" + warning);
        Messages.Show(owner, string.Join("\n", lines), result.Lost.Count == 0 && result.Warning is null ? StockIconId.Info : StockIconId.Warning);
        return target;
    }
}
