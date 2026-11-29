using System.Collections.Immutable;

namespace LTEXP.Archive.Planning;

internal static class Rules
{
    public static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    public static void Id(Guid id) => Require(id != Guid.Empty, "An ID cannot be empty.");

    public static void Path(string path, bool allowRoot = false)
    {
        Require(path is not null && (path.Length != 0 || allowRoot), "Missing relative path.");
        if (path == "") return;
        Require(path!.Split('/').All(part => part.Length != 0 && part is not "." and not ".." &&
            !part.Any(c => c is '\\' or ':' or '\0')), $"Invalid relative path: {path}");
    }

    public static string Parent(string path) => path[..Math.Max(0, path.LastIndexOf('/'))];

    public static IEnumerable<string> Ancestors(string path)
    {
        while (path.Length != 0)
        {
            path = Parent(path);
            yield return path;
        }
    }

    public static void Times(FileTimes? times) => Require(times is { Created: >= 0, Modified: >= 0, Accessed: >= 0 },
        "An entry requires all three UTC FILETIME values.");

    public static bool IsHash(string? hash) => hash is { Length: 64 } &&
        hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static void Streams<T>(ImmutableArray<T> streams, Func<T, string> name, Func<T, long> length)
    {
        Require(!streams.IsDefaultOrEmpty && streams.All(s => s is not null), "Missing file stream inventory.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var stream in streams)
        {
            string n = name(stream);
            Require(n is not null && n.IndexOfAny(['/', '\\', ':', '\0']) < 0 &&
                names.Add(n) && length(stream) >= 0, "Invalid or duplicate file stream.");
        }
        Require(names.Contains(""), "Missing unnamed data stream.");
    }

    public static void EntryFields(string path, EntryKind kind, FileTimes? times, string? link, string? skip)
    {
        Path(path, allowRoot: kind == EntryKind.Directory);
        Require(Enum.IsDefined(kind), "Unknown entry kind.");
        if (kind != EntryKind.Skipped || times is not null) Times(times);
        Require(kind is EntryKind.SymbolicLink or EntryKind.Junction
            ? !string.IsNullOrEmpty(link) && !link.Contains('\0') : link is null, "Invalid link target.");
        Require(kind == EntryKind.Skipped ? !string.IsNullOrWhiteSpace(skip) : skip is null, "Invalid skip reason.");
    }

    public static void Tree(IEnumerable<(string Path, EntryKind Kind)> entries)
    {
        var paths = new Dictionary<string, EntryKind>(StringComparer.Ordinal);
        foreach (var (path, kind) in entries) Require(paths.TryAdd(path, kind), $"Duplicate path: {path}");
        Require(paths.TryGetValue("", out var root) && root == EntryKind.Directory, "Missing root directory.");
        foreach (var path in paths.Keys.Where(p => p.Length != 0))
            Require(paths.TryGetValue(Parent(path), out var kind) && kind == EntryKind.Directory,
                $"Missing directory parent for {path}");
    }

    public static void ScopePaths(BackupScope scope, IEnumerable<(string Path, EntryKind Kind)> entries)
    {
        var selected = scope.Selection.ToHashSet(StringComparer.Ordinal);
        var parents = selected.SelectMany(Ancestors).ToHashSet(StringComparer.Ordinal);
        foreach (var (path, kind) in entries)
            Require(scope.Includes(path, kind == EntryKind.Directory, selected, parents), $"Path outside scope: {path}");
    }
}
