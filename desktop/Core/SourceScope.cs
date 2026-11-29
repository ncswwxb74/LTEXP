namespace LTEXP.Desktop.Core;

internal sealed record SourceScope(string Source, IReadOnlyList<string> Selection)
{
    public static IReadOnlyList<SourceScope> FromPaths(IEnumerable<string> paths)
    {
        var fullPaths = paths.Select(path =>
        {
            if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Choose files or folders with full Windows paths.");
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (fullPaths.Length == 0) throw new ArgumentException("Choose at least one file or folder.");

        return fullPaths.GroupBy(path => Path.TrimEndingDirectorySeparator(Path.GetPathRoot(path)!), StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase).Select(group =>
            {
                if (group.Contains(group.Key, StringComparer.OrdinalIgnoreCase))
                    return new SourceScope(Path.GetPathRoot(group.First())!, []);

                var pathSet = group.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var selected = group.Where(path => !Ancestors(path).Any(pathSet.Contains))
                    .Order(StringComparer.OrdinalIgnoreCase).ToArray();
                var ancestor = Ancestors(selected[0]).First(parent => selected.All(path => Within(parent, path)));
                var relative = selected.Select(path => Path.GetRelativePath(ancestor, path).Replace('\\', '/')).ToArray();
                return new SourceScope(ancestor, Array.AsReadOnly(relative));
            }).ToArray();
    }

    private static IEnumerable<string> Ancestors(string path)
    {
        for (string? parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent)) yield return parent;
    }

    private static bool Within(string ancestor, string path)
    {
        var relative = Path.GetRelativePath(ancestor, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
