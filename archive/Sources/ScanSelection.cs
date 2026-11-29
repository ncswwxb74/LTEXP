using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace LTEXP.Archive.Sources;

internal sealed record ScanSelection(string[]? Paths, ScanSelection.Branch? Root)
{
    internal sealed class Branch
    {
        internal SortedDictionary<string, Branch> Children { get; } = new(StringComparer.Ordinal);
        internal bool Entire { get; set; }
    }

    internal static ScanSelection Create(IReadOnlyList<string>? selection, CancellationToken token)
    {
        if (selection is null) return new(null, null);
        if (selection.Count == 0)
            throw new ArgumentException("Select at least one path, or pass null to scan the entire root.", nameof(selection));

        var paths = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string path in selection)
        {
            token.ThrowIfCancellationRequested();
            if (path is null || (path.Length != 0 && path.Split('/').Any(part => !SourcePaths.IsSafeComponent(part))))
                throw new ArgumentException($"Unsafe relative selection path: '{path}'.", nameof(selection));
            paths.Add(path);
        }
        if (paths.Contains("")) return new([""], null);

        var canonical = new List<string>();
        var root = new Branch();
        foreach (string path in paths)
        {
            token.ThrowIfCancellationRequested();
            var branch = root;
            foreach (string part in path.Split('/'))
            {
                if (branch.Entire) break;
                if (!branch.Children.TryGetValue(part, out var child))
                    branch.Children.Add(part, child = new());
                branch = child;
            }
            if (branch.Entire) continue;
            branch.Entire = true;
            canonical.Add(path);
        }
        return new(canonical.ToArray(), root);
    }
}
