namespace LTEXP.Archive.Planning;

public static class BackupSelectionPaths
{
    // The root may only be a common ancestor, e.g. C:\ for two selected folders.
    // Only actual selections are traversed by the source scanner.
    public static string? FindOverlap(string sourceRoot, IReadOnlyList<string> selection, string history)
    {
        string root = Path.GetFullPath(sourceRoot);
        string historyPath = Path.GetFullPath(history);
        if (selection.Count == 0) return Overlaps(root, historyPath) ? root : null;
        foreach (var relative in selection)
        {
            string selected = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (Overlaps(selected, historyPath)) return selected;
        }
        return null;
    }

    private static bool Overlaps(string first, string second) => Within(first, second) || Within(second, first);

    private static bool Within(string parent, string child)
    {
        string relative = Path.GetRelativePath(parent, child);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
