using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace LTEXP.Archive.Planning;

public enum BackupMode { Full, Incremental, Differential }
public enum ArchiveLayout { PaxTar, LooseFiles }
public enum ComparisonMode { Quick, Strict }
public enum EntryKind { Directory, File, SymbolicLink, Junction, Skipped }
public enum ChangeKind { Added, Modified, Unchanged, Deleted, Skipped, MetadataChanged }

// Values are UTC Windows FILETIME ticks, preserving the full 100 ns resolution.
public sealed record FileTimes(long Created, long Modified, long Accessed);
public sealed record SourceStream(string Name, long Length, string? Sha256 = null);
public sealed record SourceEntry(string Path, EntryKind Kind, FileTimes? Times = null,
    ImmutableArray<SourceStream> Streams = default, string? LinkTarget = null,
    string? SkipReason = null, uint HardLinkCount = 1);

public sealed record BackupScope(string Id, string SourceKey, ImmutableArray<string> Selection)
{
    public static BackupScope Create(string sourceKey, IEnumerable<string> selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceKey);
        if (sourceKey.Contains('\0')) throw new ArgumentException("Source key contains NUL", nameof(sourceKey));
        var ordered = selection.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray();
        if (ordered.IsEmpty) throw new ArgumentException("Select at least one path. Use an empty path for the whole source.");
        var canonical = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in ordered)
        {
            Rules.Path(path, allowRoot: true);
            if (!Rules.Ancestors(path).Any(canonical.Contains)) canonical.Add(path);
        }
        var paths = ordered.Where(canonical.Contains).ToImmutableArray();
        return new BackupScope(Ids.Hash(sourceKey + "\0" + string.Join("\0", paths)), sourceKey, paths);
    }

    internal bool Includes(string path, bool directory, IReadOnlySet<string> selected,
        IReadOnlySet<string> selectionParents) => selected.Contains(path) ||
        Rules.Ancestors(path).Any(selected.Contains) || (directory && selectionParents.Contains(path));
}

public sealed record DataLocation(Guid VolumeId, Guid UnitId, ArchiveLayout Layout, string TapePath,
    string? MemberPath, long DataOffset, long Length);
public sealed record ArchivedStream(string Name, long Length, string Sha256, DataLocation Location);
public sealed record FileVersion(string Id, Guid WrittenInBatch, ImmutableArray<ArchivedStream> Streams);
public sealed record ManifestEntry(string Path, EntryKind Kind, FileTimes? Times, FileVersion? Version = null,
    string? LinkTarget = null, string? SkipReason = null);

public sealed record BackupManifest(int FormatVersion, Guid BatchId, BackupScope Scope, BackupMode Mode,
    ArchiveLayout Layout, ComparisonMode Comparison, Guid? BaselineBatchId, Guid? PreviousBatchId,
    Guid CompletionVolumeId, ImmutableArray<ManifestEntry> Entries);

public sealed record CommittedFile(string Path, FileVersion Version);
public sealed record CommittedUnit(Guid UnitId, long StoredBytes, ImmutableArray<CommittedFile> Files);
public sealed record VolumeManifest(int FormatVersion, Guid BatchId, Guid VolumeId, string PlanSha256,
    ImmutableArray<CommittedUnit> Units);
public sealed record VolumeSeal(Guid VolumeId, string ManifestSha256, ulong IndexGeneration);
public sealed record CompletionMarker(int FormatVersion, Guid BatchId, Guid VolumeId,
    string ManifestSha256, ImmutableArray<VolumeSeal> VolumeSeals);

public sealed record VolumeBudget(Guid VolumeId, long AvailableBytes, long ReservedBytes);
public sealed record PlannerOptions(long TargetPackBytes = 4L * 1024 * 1024 * 1024,
    int MaxPackMembers = 10_000, int LooseFilesPerCommit = 100, long EstimatedPaxHeaderBytes = 4096);
public sealed record EntryChange(string Path, ChangeKind Change);
public sealed record PlannedStream(string Name, long Length, string? ExpectedSha256, string StoragePath);
public sealed record PlannedFile(string Path, string VersionId, ImmutableArray<PlannedStream> Streams);
public sealed record WriteUnit(Guid Id, ArchiveLayout Layout, string? TarTapePath,
    long EstimatedBytes, ImmutableArray<PlannedFile> Files);
public sealed record VolumeAssignment(Guid UnitId, Guid? VolumeId);
public sealed record PlacementIssue(Guid UnitId, bool ExceedsEverySelectedVolume);
public sealed record CommitPoint(Guid VolumeId, ImmutableArray<Guid> UnitIds);
public sealed record PlacementPreview(ImmutableArray<VolumeAssignment> Assignments,
    ImmutableArray<PlacementIssue> Unplaced, ImmutableArray<CommitPoint> IndexCommitPoints,
    ImmutableArray<Guid> WriteVolumes, Guid? EstimatedCompletionVolume, int EstimatedVolumeChanges);

internal static class Ids
{
    public static string Hash(string text) => Hash(Encoding.UTF8.GetBytes(text));
    public static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    public static string File(Guid batch, string path) => Hash($"{batch:N}\0{path}");
    public static Guid Unit(Guid batch, ArchiveLayout layout, string firstPath) =>
        new(Convert.FromHexString(Hash($"{batch:N}\0{layout}\0{firstPath}")[..32]), bigEndian: true);
}

