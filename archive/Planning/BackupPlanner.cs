using System.Collections.Immutable;

namespace LTEXP.Archive.Planning;

public sealed class BackupPlan
{
    internal BackupPlan(Guid batchId, BackupScope scope, BackupMode mode, ArchiveLayout layout,
        ComparisonMode comparison, ScopeHistory history, BackupManifest? baseline, PlannerOptions options,
        ImmutableArray<SourceEntry> source, ImmutableArray<EntryChange> changes,
        ImmutableDictionary<string, FileVersion> reused, ImmutableArray<WriteUnit> units,
        PlacementPreview placement)
    {
        BatchId = batchId;
        Scope = scope;
        Mode = mode;
        Layout = layout;
        Comparison = comparison;
        PreviousBatchId = history.Latest?.BatchId;
        BaselineBatchId = baseline?.BatchId;
        RequiredFull = mode != BackupMode.Full && baseline is null;
        Options = options;
        Source = source;
        Changes = changes;
        Reused = reused;
        Units = units;
        Placement = placement;
        FingerprintSha256 = ManifestCodec.PlanFingerprint(this);
        HistoricalVolumes = reused.Values.SelectMany(f => f.Streams).Select(s => s.Location.VolumeId)
            .Distinct().Order().ToImmutableArray();
    }

    public Guid BatchId { get; }
    public string FingerprintSha256 { get; }
    public BackupScope Scope { get; }
    public BackupMode Mode { get; }
    public ArchiveLayout Layout { get; }
    public ComparisonMode Comparison { get; }
    public Guid? PreviousBatchId { get; }
    public Guid? BaselineBatchId { get; }
    public bool RequiredFull { get; }
    public PlannerOptions Options { get; }
    public ImmutableArray<SourceEntry> Source { get; }
    public ImmutableArray<EntryChange> Changes { get; }
    public ImmutableDictionary<string, FileVersion> Reused { get; }
    public ImmutableArray<WriteUnit> Units { get; }
    public PlacementPreview Placement { get; }
    public ImmutableArray<Guid> HistoricalVolumes { get; }

    public PlacementPreview EstimatePlacement(IEnumerable<VolumeBudget> volumes) =>
        BackupPlanner.Place(Units, volumes, Options);

    public ImmutableArray<string> FindSourceChanges(IEnumerable<SourceEntry> observed)
    {
        var current = BackupPlanner.Normalize(Scope, Comparison, observed).ToDictionary(e => e.Path, StringComparer.Ordinal);
        var changed = ImmutableArray.CreateBuilder<string>();
        foreach (var original in Source)
            if (!current.Remove(original.Path, out var entry) || !BackupPlanner.SameObservation(original, entry, Comparison))
                changed.Add(original.Path);
        changed.AddRange(current.Keys);
        return changed.Order(StringComparer.Ordinal).ToImmutableArray();
    }
}

public static class BackupPlanner
{
    public static BackupPlan Plan(Guid batchId, BackupScope scope, BackupMode mode, ArchiveLayout layout,
        ComparisonMode comparison, IEnumerable<SourceEntry> source, BackupHistory history,
        IEnumerable<VolumeBudget> volumes, PlannerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(history);
        Rules.Id(batchId);
        ManifestCodec.Validate(scope);
        Rules.Require(Enum.IsDefined(mode) && Enum.IsDefined(layout) && Enum.IsDefined(comparison), "Invalid planning mode.");
        options ??= new();
        if (options.TargetPackBytes <= 0 || options.MaxPackMembers <= 0 || options.LooseFilesPerCommit <= 0 ||
            options.EstimatedPaxHeaderBytes < 512 || options.EstimatedPaxHeaderBytes % 512 != 0)
            throw new ArgumentOutOfRangeException(nameof(options));

        var scopeHistory = history.ForScope(scope, batchId);
        var baseline = mode switch
        {
            BackupMode.Incremental => scopeHistory.Latest,
            BackupMode.Differential => scopeHistory.LatestFull,
            _ => null
        };
        var comparisonTree = baseline ?? (mode == BackupMode.Full ? scopeHistory.Latest : null);
        var previous = (comparisonTree?.Entries ?? []).ToDictionary(e => e.Path, StringComparer.Ordinal);
        var entries = Normalize(scope, comparison, source);
        var changes = ImmutableArray.CreateBuilder<EntryChange>();
        var reused = ImmutableDictionary.CreateBuilder<string, FileVersion>(StringComparer.Ordinal);
        var writes = ImmutableArray.CreateBuilder<PlannedFile>();
        foreach (var entry in entries)
        {
            previous.Remove(entry.Path, out var old);
            var change = Classify(entry, old, comparison);
            changes.Add(new(entry.Path, change));
            if (entry.Kind != EntryKind.File) continue;
            if (baseline is not null && change is ChangeKind.Unchanged or ChangeKind.MetadataChanged)
            {
                reused.Add(entry.Path, old!.Version!);
                continue;
            }
            if (mode != BackupMode.Full && baseline is null) continue;
            var versionId = Ids.File(batchId, entry.Path);
            writes.Add(new(entry.Path, versionId, entry.Streams.Select(s =>
            {
                string payload = StoragePaths.Payload(entry.Path, versionId, s.Name);
                return new PlannedStream(s.Name, s.Length, s.Sha256,
                    layout == ArchiveLayout.PaxTar ? payload : StoragePaths.Loose(batchId, payload));
            }).ToImmutableArray()));
        }
        changes.AddRange(previous.Keys.Select(p => new EntryChange(p, ChangeKind.Deleted)));
        ArgumentNullException.ThrowIfNull(volumes);
        var budgets = volumes.ToArray();
        ValidateBudgets(budgets);
        long maxUsable = budgets.Select(v => Math.Max(0, v.AvailableBytes - v.ReservedBytes)).DefaultIfEmpty().Max();
        var packOptions = maxUsable > 0 ? options with { TargetPackBytes = Math.Min(maxUsable, options.TargetPackBytes) } : options;
        var units = Pack(batchId, layout, packOptions, writes);
        return new BackupPlan(batchId, scope, mode, layout, comparison, scopeHistory, baseline, options,
            entries, changes.OrderBy(c => c.Path, StringComparer.Ordinal).ToImmutableArray(), reused.ToImmutable(), units,
            Place(units, budgets, options));
    }

    internal static ImmutableArray<SourceEntry> Normalize(BackupScope scope, ComparisonMode comparison,
        IEnumerable<SourceEntry> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var entries = ImmutableArray.CreateBuilder<SourceEntry>();
        foreach (var entry in source) entries.Add(NormalizeEntry(entry, comparison));
        Rules.Tree(entries.Select(e => (e.Path, e.Kind)));
        Rules.ScopePaths(scope, entries.Select(e => (e.Path, e.Kind)));
        return entries.OrderBy(e => e.Path, StringComparer.Ordinal).ToImmutableArray();
    }

    internal static SourceEntry NormalizeEntry(SourceEntry entry, ComparisonMode comparison)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Rules.EntryFields(entry.Path, entry.Kind, entry.Times, entry.LinkTarget, entry.SkipReason);
        if (entry.Kind == EntryKind.File)
        {
            Rules.Require(entry.HardLinkCount != 0, "File link count must be positive.");
            if (entry.HardLinkCount > 1)
                return entry with { Kind = EntryKind.Skipped, Streams = [], SkipReason = "multipleHardLinks" };
            Rules.Streams(entry.Streams, s => s.Name, s => s.Length);
            foreach (var stream in entry.Streams)
                Rules.Require((comparison == ComparisonMode.Quick && stream.Sha256 is null) || Rules.IsHash(stream.Sha256),
                    $"Invalid or missing source SHA-256 for {entry.Path}.");
            return entry with { Streams = entry.Streams.OrderBy(s => s.Name, StringComparer.Ordinal).ToImmutableArray() };
        }
        Rules.Require(entry.Streams.IsDefaultOrEmpty, "Only files have data streams.");
        return entry with { Streams = [] };
    }

    private static ChangeKind Classify(SourceEntry entry, ManifestEntry? old, ComparisonMode comparison)
    {
        if (entry.Kind == EntryKind.Skipped) return ChangeKind.Skipped;
        if (old is null) return ChangeKind.Added;
        if (old.Kind != entry.Kind || old.LinkTarget != entry.LinkTarget) return ChangeKind.Modified;
        if (entry.Kind == EntryKind.File)
        {
            if (comparison == ComparisonMode.Quick && old.Times!.Modified != entry.Times!.Modified)
                return ChangeKind.Modified;
            var historicalStreams = old.Version!.Streams.ToDictionary(s => s.Name, StringComparer.Ordinal);
            if (historicalStreams.Count != entry.Streams.Length || entry.Streams.Any(s =>
                !historicalStreams.TryGetValue(s.Name, out var previous) || previous.Length != s.Length ||
                (s.Sha256 is not null && s.Sha256 != previous.Sha256)))
                return ChangeKind.Modified;
        }
        return entry.Times == old.Times ? ChangeKind.Unchanged : ChangeKind.MetadataChanged;
    }

    internal static bool SameObservation(SourceEntry before, SourceEntry after, ComparisonMode comparison)
    {
        // A content read can update access time. Preserve the scan's access time instead.
        if (before.Path != after.Path || before.Kind != after.Kind || before.Times?.Created != after.Times?.Created ||
            before.Times?.Modified != after.Times?.Modified || before.LinkTarget != after.LinkTarget ||
            before.SkipReason != after.SkipReason || before.HardLinkCount != after.HardLinkCount ||
            before.Streams.Length != after.Streams.Length) return false;
        for (int i = 0; i < before.Streams.Length; i++)
        {
            var left = before.Streams[i];
            var right = after.Streams[i];
            if (left.Name != right.Name || left.Length != right.Length ||
                ((comparison == ComparisonMode.Strict || left.Sha256 is not null) && left.Sha256 != right.Sha256))
                return false;
        }
        return true;
    }

    private static ImmutableArray<WriteUnit> Pack(Guid batch, ArchiveLayout layout, PlannerOptions options,
        IEnumerable<PlannedFile> files)
    {
        var units = ImmutableArray.CreateBuilder<WriteUnit>();
        var pending = ImmutableArray.CreateBuilder<PlannedFile>();
        long size = 1024;
        long members = 0;
        string? directory = null;
        void Flush()
        {
            if (pending.Count == 0) return;
            var id = Ids.Unit(batch, layout, pending[0].Path);
            units.Add(new(id, layout, StoragePaths.Tar(batch, id), size, pending.ToImmutable()));
            pending.Clear();
            members = 0;
            size = 1024;
        }

        foreach (var file in files.OrderBy(f => Rules.Parent(f.Path), StringComparer.Ordinal)
                     .ThenBy(f => f.Path, StringComparer.Ordinal))
        {
            if (layout == ArchiveLayout.LooseFiles)
            {
                units.Add(new(Ids.Unit(batch, layout, file.Path), layout, null,
                    file.Streams.Sum(s => s.Length), [file]));
                continue;
            }

            string parent = Rules.Parent(file.Path);
            long estimate = file.Streams.Sum(s => checked(s.Length + (512 - s.Length % 512) % 512 + options.EstimatedPaxHeaderBytes));
            Rules.Require(file.Streams.Length <= options.MaxPackMembers,
                $"The streams of {file.Path} exceed the member limit for one TAR pack.");
            if (directory != parent || estimate > options.TargetPackBytes - size ||
                members + file.Streams.Length > options.MaxPackMembers)
                Flush();
            directory = parent;
            pending.Add(file);
            size = checked(size + estimate);
            members += file.Streams.Length;
        }
        Flush();
        return units.ToImmutable();
    }

    private static void ValidateBudgets(IEnumerable<VolumeBudget> budgets)
    {
        var unique = new HashSet<Guid>();
        foreach (var volume in budgets)
            Rules.Require(volume is not null && volume.VolumeId != Guid.Empty && unique.Add(volume.VolumeId) &&
                volume.AvailableBytes >= 0 && volume.ReservedBytes >= 0, "Invalid or duplicate volume budget.");
    }

    internal static PlacementPreview Place(ImmutableArray<WriteUnit> units, IEnumerable<VolumeBudget> volumes,
        PlannerOptions options)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        var budgets = volumes.ToArray();
        ValidateBudgets(budgets);
        var usable = budgets.Select(v => Math.Max(0, v.AvailableBytes - v.ReservedBytes)).ToArray();
        long largest = usable.Length == 0 ? 0 : usable.Max();
        var assignments = ImmutableArray.CreateBuilder<VolumeAssignment>();
        var issues = ImmutableArray.CreateBuilder<PlacementIssue>();
        var points = ImmutableArray.CreateBuilder<CommitPoint>();
        int index = 0;
        long remaining = usable.FirstOrDefault();
        bool placementStopped = false;
        foreach (var unit in units)
        {
            int next = index;
            while (next < budgets.Length && unit.EstimatedBytes > (next == index ? remaining : usable[next])) next++;
            if (placementStopped || next == budgets.Length)
            {
                placementStopped = true;
                assignments.Add(new(unit.Id, null));
                issues.Add(new(unit.Id, budgets.Length != 0 && unit.EstimatedBytes > largest));
                continue;
            }
            if (next != index) remaining = usable[next];
            index = next;
            remaining -= unit.EstimatedBytes;
            assignments.Add(new(unit.Id, budgets[index].VolumeId));
        }
        var writeVolumes = ImmutableArray.CreateBuilder<Guid>();
        foreach (var group in assignments.Where(a => a.VolumeId is not null).GroupBy(a => a.VolumeId!.Value))
        {
            writeVolumes.Add(group.Key);
            var groupSize = units[0].Layout == ArchiveLayout.PaxTar ? 1 : options.LooseFilesPerCommit;
            points.AddRange(group.Select(a => a.UnitId).Chunk(groupSize).Select(chunk =>
                new CommitPoint(group.Key, chunk.ToImmutableArray())));
        }
        Guid? completion = issues.Count != 0 || budgets.Length == 0 ? null :
            writeVolumes.Count == 0 ? budgets[0].VolumeId : writeVolumes[^1];
        return new(assignments.ToImmutable(), issues.ToImmutable(), points.ToImmutable(),
            writeVolumes.ToImmutable(), completion, Math.Max(0, writeVolumes.Count - 1));
    }
}


