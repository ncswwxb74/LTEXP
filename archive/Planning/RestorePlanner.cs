using System.Collections.Immutable;

namespace LTEXP.Archive.Planning;

public sealed record RestoreRead(string Path, string VersionId, ArchivedStream Stream);
public sealed record RestoreVolume(Guid VolumeId, ImmutableArray<RestoreRead> Reads);
public sealed record RestorePlan(ImmutableArray<ManifestEntry> Entries,
    ImmutableArray<ManifestEntry> DirectoryCreationOrder, ImmutableArray<ManifestEntry> DirectoryTimeOrder,
    ImmutableArray<RestoreVolume> Volumes, ImmutableArray<Guid> MissingVolumes,
    ImmutableArray<string> MissingPaths, ImmutableArray<string> UnavailableFiles);

public static class RestorePlanner
{
    public static RestorePlan Plan(CompletedBackup backup, IEnumerable<string>? selection = null,
        IEnumerable<Guid>? availableVolumes = null)
    {
        ArgumentNullException.ThrowIfNull(backup);
        var manifest = backup.Manifest;
        var paths = manifest.Entries.ToDictionary(e => e.Path, StringComparer.Ordinal);
        var requested = (selection ?? [""]).ToHashSet(StringComparer.Ordinal);
        foreach (var path in requested) Rules.Path(path, allowRoot: true);
        var missing = requested.Where(p => !paths.ContainsKey(p)).Order(StringComparer.Ordinal).ToImmutableArray();
        requested.ExceptWith(missing);
        var selectedParents = requested.SelectMany(Rules.Ancestors).ToHashSet(StringComparer.Ordinal);
        var available = availableVolumes?.ToHashSet();
        var selected = manifest.Entries.Where(e => requested.Contains(e.Path) || selectedParents.Contains(e.Path) ||
                Rules.Ancestors(e.Path).Any(requested.Contains))
            .OrderBy(e => e.Path, StringComparer.Ordinal).ToImmutableArray();
        var directories = selected.Where(e => e.Kind == EntryKind.Directory)
            .OrderBy(e => e.Path.Length == 0 ? 0 : 1 + e.Path.Count(c => c == '/'))
            .ThenBy(e => e.Path, StringComparer.Ordinal).ToImmutableArray();
        var groups = selected.Where(e => e.Version is not null)
            .SelectMany(e => e.Version!.Streams.Select(s => new RestoreRead(e.Path, e.Version.Id, s)))
            .GroupBy(read => read.Stream.Location.VolumeId).OrderBy(g => g.Key)
            .Select(g => new RestoreVolume(g.Key, g.OrderBy(r => r.Stream.Location.TapePath, StringComparer.Ordinal)
                .ThenBy(r => r.Stream.Location.DataOffset).ToImmutableArray())).ToImmutableArray();
        var missingVolumes = groups.Where(g => available is not null && !available.Contains(g.VolumeId)).ToArray();
        return new(selected, directories, directories.Reverse().ToImmutableArray(), groups,
            missingVolumes.Select(g => g.VolumeId).ToImmutableArray(), missing,
            missingVolumes.SelectMany(g => g.Reads).Select(r => r.Path).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToImmutableArray());
    }
}
