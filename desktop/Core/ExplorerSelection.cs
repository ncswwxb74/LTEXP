using System.Globalization;
using System.Text.Json;
using LTEXP.Archive.Planning;

namespace LTEXP.Desktop.Core;

internal static class ExplorerSelection
{
    internal sealed record Source(string Path, bool IsDirectory, long? Size, long? StagedBytes,
        FileTimes? Times, bool CanCopy, ulong? FileUid);

    internal static IReadOnlyList<DragEntry> FromIndex(TapeIndex index, IEnumerable<string> selection) => Create(selection,
        index.Entries.Select(entry => new Source(entry.TapePath[1..], entry.IsFolder, entry.Size, entry.Size,
            null, entry.IsFolder || entry.Size is not null, entry.FileUid)));

    internal static IReadOnlyList<DragEntry> Create(IEnumerable<string> selection, IEnumerable<Source> source)
    {
        var selected = selection.ToHashSet(StringComparer.Ordinal);
        if (selected.Count == 0) throw new ArgumentException("Select files or directories first.");
        var unresolved = new HashSet<string>(selected, StringComparer.Ordinal);
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<DragEntry>();
        foreach (var entry in source.OrderBy(entry => entry.Path, StringComparer.Ordinal))
        {
            unresolved.Remove(entry.Path);
            string? root = null;
            for (string path = entry.Path; path.Length > 0; path = ManifestBrowser.Parent(path))
                if (selected.Contains(path)) root = path;
            if (root is null) continue;
            if (!entry.CanCopy) throw new InvalidDataException($"Explorer cannot copy {entry.Path}. The entry has no restorable file content.");

            int parentLength = ManifestBrowser.Parent(root).Length;
            var name = entry.Path[(parentLength == 0 ? 0 : parentLength + 1)..];
            if (name.Length >= 260 || name.Split('/').Any(part => !IsWindowsName(part)))
                throw new InvalidDataException($"Explorer cannot represent this path: {name}");
            var shell = name.Replace('/', '\\');
            if (!aliases.Add(shell)) throw new InvalidDataException($"The selected items share an Explorer path: {shell}");
            result.Add(new DragEntry(entry.Path, shell, entry.IsDirectory, entry.Size ?? 0,
                entry.StagedBytes ?? 0, entry.Times, entry.FileUid));
        }
        if (unresolved.Count != 0) throw new InvalidDataException($"The selection is missing from the archive: {unresolved.First()}");
        return result.AsReadOnly();
    }

    public static (Guid Volume, ulong Generation) TapeIdentity(TapeIndex index)
    {
        if (!Guid.TryParse(index.Volume, out var volume) || volume == Guid.Empty ||
            !ulong.TryParse(index.Generation, NumberStyles.None, CultureInfo.InvariantCulture, out var generation))
            throw new InvalidDataException("Tape restore needs an LTFS index with a valid volume UUID and generation number.");
        return (volume, generation);
    }

    public static byte[] TapeRanges((Guid Volume, ulong Generation) identity, IEnumerable<DragEntry> entries) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            volumeUuid = identity.Volume,
            generation = identity.Generation,
            ranges = entries.Where(entry => !entry.IsDirectory).Select(entry => new
            {
                path = "/" + entry.ManifestPath,
                offset = 0L,
                length = entry.Size,
                output = entry.ManifestPath,
                fileUid = entry.FileUid
            }).ToArray()
        });

    private static bool IsWindowsName(string name)
    {
        if (name.Length == 0 || name.EndsWith(' ') || name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "123456789¹²³".Contains(stem[3]));
    }
}
