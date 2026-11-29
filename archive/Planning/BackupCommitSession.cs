using System.Collections.Immutable;

namespace LTEXP.Archive.Planning;

public sealed record WrittenStream(string Name, long Length, string Sha256, long DataOffset = 0);
public sealed record WrittenFile(string Path, SourceEntry AfterWrite, ImmutableArray<WrittenStream> Streams);
public sealed record WriteReceipt(Guid UnitId, Guid VolumeId, long StoredBytes, ImmutableArray<WrittenFile> Files);
public sealed record CompletionDraft(BackupManifest Manifest, CompletionMarker Marker);

public sealed class SourceChangedException(ImmutableArray<string> paths)
    : IOException($"Source changed since planning: {string.Join(", ", paths)}")
{
    public ImmutableArray<string> Paths { get; } = paths;
}

// One writer owns a session and supplies observations from the source and the indexed volume.
public sealed class BackupCommitSession : IDisposable
{
    private readonly BackupPlan plan;
    private readonly BackupHistory history;
    private readonly IReadOnlyDictionary<string, SourceEntry> originals;
    private readonly Dictionary<Guid, VolumeManifest> checkpoints = [];
    private readonly Dictionary<Guid, VolumeSeal> seals = [];
    private readonly List<CommittedUnit> pending = [];
    private Guid? pendingVolume;
    private int committed;
    private CompletionDraft? draft;
    private bool closed;

    public BackupCommitSession(BackupPlan plan, BackupHistory history)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(history);
        Rules.Require(!plan.RequiredFull, "A successful full backup is required first.");
        this.plan = plan;
        this.history = history;
        originals = plan.Source.ToDictionary(e => e.Path, StringComparer.Ordinal);
        history.Acquire(plan.Scope, plan.BatchId, plan.PreviousBatchId);
    }

    public int CommittedUnitCount => committed;
    public int StagedUnitCount => pending.Count;
    public WriteUnit? NextUnit => committed + pending.Count < plan.Units.Length ? plan.Units[committed + pending.Count] : null;

    public PlacementPreview EstimateRemaining(IEnumerable<VolumeBudget> volumes)
    {
        EnsureEditing();
        return BackupPlanner.Place(plan.Units.Skip(committed + pending.Count).ToImmutableArray(), volumes, plan.Options);
    }

    public void Stage(WriteReceipt receipt)
    {
        EnsureEditing();
        ArgumentNullException.ThrowIfNull(receipt);
        Rules.Id(receipt.VolumeId);
        var unit = NextUnit;
        Rules.Require(unit is not null && receipt.UnitId == unit.Id, "Receipt is not for the next write unit.");
        Rules.Require(pendingVolume is null || pendingVolume == receipt.VolumeId, "Seal staged units before changing volumes.");
        Rules.Require(!receipt.Files.IsDefault && receipt.Files.Length == unit!.Files.Length, "Incomplete file receipt.");
        var receipts = receipt.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var changed = ImmutableArray.CreateBuilder<string>();
        var files = ImmutableArray.CreateBuilder<CommittedFile>();
        foreach (var file in unit!.Files)
        {
            Rules.Require(receipts.TryGetValue(file.Path, out var written) && !written.Streams.IsDefault &&
                written.Streams.Length == file.Streams.Length, $"Incomplete stream receipt for {file.Path}.");
            var after = BackupPlanner.NormalizeEntry(written!.AfterWrite, plan.Comparison);
            bool sourceChanged = !BackupPlanner.SameObservation(originals[file.Path], after, plan.Comparison);
            var actual = written.Streams.ToDictionary(s => s.Name, StringComparer.Ordinal);
            var streams = ImmutableArray.CreateBuilder<ArchivedStream>();
            foreach (var expected in file.Streams)
            {
                Rules.Require(actual.TryGetValue(expected.Name, out var stream) && Rules.IsHash(stream.Sha256),
                    $"Missing stream write hash for {file.Path}.");
                if (stream!.Length != expected.Length || (expected.ExpectedSha256 is not null && stream.Sha256 != expected.ExpectedSha256))
                    sourceChanged = true;
                bool tar = unit.Layout == ArchiveLayout.PaxTar;
                streams.Add(new(stream.Name, stream.Length, stream.Sha256,
                    new(receipt.VolumeId, unit.Id, unit.Layout, tar ? unit.TarTapePath! : expected.StoragePath,
                        tar ? expected.StoragePath : null, stream.DataOffset, stream.Length)));
            }
            if (sourceChanged) changed.Add(file.Path);
            files.Add(new(file.Path, new(file.VersionId, plan.BatchId, streams.ToImmutable())));
        }
        if (changed.Count != 0) throw new SourceChangedException(changed.ToImmutable());
        var staged = new CommittedUnit(unit.Id, receipt.StoredBytes, files.ToImmutable());
        ManifestCodec.Validate(new VolumeManifest(ManifestCodec.CurrentVersion, plan.BatchId, receipt.VolumeId, plan.FingerprintSha256, [staged]));
        pending.Add(staged);
        pendingVolume = receipt.VolumeId;
    }

    public VolumeManifest PrepareVolume(Guid volumeId)
    {
        EnsureEditing();
        Rules.Id(volumeId);
        Rules.Require(pendingVolume is null || pendingVolume == volumeId, "Staged units belong to a different volume.");
        Rules.Require(pending.Count != 0 || checkpoints.ContainsKey(volumeId) || committed == plan.Units.Length,
            "An empty checkpoint can only be used as a completion volume.");
        var prior = checkpoints.GetValueOrDefault(volumeId)?.Units ?? [];
        return new(ManifestCodec.CurrentVersion, plan.BatchId, volumeId, plan.FingerprintSha256, prior.AddRange(pending));
    }

    public void ConfirmVolume(Guid volumeId, IndexReceipt index)
    {
        var volume = PrepareVolume(volumeId);
        VerifyVolume(volume, ManifestCodec.Encode(volume), index);
        committed += pending.Count;
        pending.Clear();
        pendingVolume = null;
    }

    // Replay each indexed checkpoint in journal order after recreating the same plan.
    public void ResumeVolume(ReadOnlyMemory<byte> volumeBytes, IndexReceipt index)
    {
        EnsureEditing();
        Rules.Require(pending.Count == 0, "Clear staged writes before resuming from an index.");
        var volume = ManifestCodec.DecodeVolume(volumeBytes);
        Rules.Require(volume.BatchId == plan.BatchId && volume.PlanSha256 == plan.FingerprintSha256,
            "Checkpoint belongs to a different batch or write plan.");
        var prior = checkpoints.GetValueOrDefault(volume.VolumeId)?.Units ?? [];
        Rules.Require(volume.Units.Length >= prior.Length, "Checkpoint omits previously committed units.");
        // Compare exact prior unit content by encoding the prefix with the same schema.
        if (!prior.IsEmpty)
        {
            var prefix = volume with { Units = volume.Units.Take(prior.Length).ToImmutableArray() };
            Rules.Require(ManifestCodec.Encode(prefix).AsSpan().SequenceEqual(ManifestCodec.Encode(checkpoints[volume.VolumeId])),
                "Checkpoint changed previously committed units.");
        }
        int added = volume.Units.Length - prior.Length;
        Rules.Require(added <= plan.Units.Length - committed && (added != 0 || prior.Length != 0 || committed == plan.Units.Length),
            "Checkpoint is out of order or has unexpected units.");
        for (int offset = 0; offset < added; offset++) ValidatePlannedUnit(volume.Units[prior.Length + offset], plan.Units[committed + offset]);
        VerifyVolume(volume, volumeBytes.Span, index);
        committed += added;
    }

    private static void ValidatePlannedUnit(CommittedUnit actual, WriteUnit planned)
    {
        Rules.Require(actual.UnitId == planned.Id && actual.Files.Length == planned.Files.Length, "Checkpoint differs from the plan.");
        for (int i = 0; i < planned.Files.Length; i++)
        {
            var expectedFile = planned.Files[i];
            var file = actual.Files[i];
            Rules.Require(file.Path == expectedFile.Path && file.Version.Id == expectedFile.VersionId &&
                file.Version.Streams.Length == expectedFile.Streams.Length, "Checkpoint differs from the planned file.");
            for (int j = 0; j < expectedFile.Streams.Length; j++)
            {
                var expected = expectedFile.Streams[j];
                var stream = file.Version.Streams[j];
                Rules.Require(stream.Name == expected.Name && stream.Length == expected.Length &&
                    stream.Location.Layout == planned.Layout && (expected.ExpectedSha256 is null || stream.Sha256 == expected.ExpectedSha256),
                    "Checkpoint differs from the planned stream.");
            }
        }
    }

    private void VerifyVolume(VolumeManifest volume, ReadOnlySpan<byte> bytes, IndexReceipt index)
    {
        var observed = VerifiedIndex.Read(index, volume.VolumeId);
        string hash = ManifestCodec.Sha256(bytes);
        observed.Match(ManifestCodec.VolumePath(plan.BatchId), bytes.Length, hash);
        if (seals.TryGetValue(volume.VolumeId, out var existing))
            Rules.Require(index.Generation > existing.IndexGeneration ||
                (index.Generation == existing.IndexGeneration && hash == existing.ManifestSha256), "Stale index generation.");
        foreach (var unit in volume.Units)
        {
            var streams = unit.Files.SelectMany(f => f.Version.Streams);
            var first = streams.First().Location;
            if (first.Layout == ArchiveLayout.PaxTar) observed.Match(first.TapePath, unit.StoredBytes);
            else foreach (var stream in streams) observed.Match(stream.Location.TapePath, stream.Length);
        }
        checkpoints[volume.VolumeId] = volume;
        seals[volume.VolumeId] = new(volume.VolumeId, hash, index.Generation);
    }

    public void DiscardStaged()
    {
        EnsureEditing();
        pending.Clear();
        pendingVolume = null;
    }

    public CompletionDraft PrepareCompletion(Guid volumeId, IEnumerable<SourceEntry> finalObservation)
    {
        EnsureEditing();
        Rules.Require(committed == plan.Units.Length && seals.ContainsKey(volumeId), "All units and the completion volume must be sealed.");
        var changes = plan.FindSourceChanges(finalObservation);
        if (!changes.IsEmpty) throw new SourceChangedException(changes);
        var written = checkpoints.Values.SelectMany(v => v.Units).SelectMany(u => u.Files)
            .ToDictionary(f => f.Path, f => f.Version, StringComparer.Ordinal);
        var entries = plan.Source.Select(e => new ManifestEntry(e.Path, e.Kind, e.Times,
            e.Kind != EntryKind.File ? null : plan.Reused.GetValueOrDefault(e.Path) ?? written[e.Path],
            e.LinkTarget, e.SkipReason)).ToImmutableArray();
        var manifest = new BackupManifest(ManifestCodec.CurrentVersion, plan.BatchId, plan.Scope, plan.Mode,
            plan.Layout, plan.Comparison, plan.BaselineBatchId, plan.PreviousBatchId, volumeId, entries);
        var usedVolumes = written.Values.Select(f => f.Streams[0].Location.VolumeId).Append(volumeId).ToHashSet();
        var marker = new CompletionMarker(ManifestCodec.CurrentVersion, plan.BatchId, volumeId,
            ManifestCodec.Sha256(ManifestCodec.Encode(manifest)), seals.Values.Where(s => usedVolumes.Contains(s.VolumeId)).OrderBy(s => s.VolumeId).ToImmutableArray());
        draft = new(manifest, marker);
        return draft;
    }

    public CompletedBackup ConfirmCompletion(IndexReceipt index)
    {
        ObjectDisposedException.ThrowIf(closed, this);
        Rules.Require(draft is not null, "Prepare the completion records first.");
        var prepared = draft!;
        Rules.Require(index.Generation > seals[prepared.Marker.VolumeId].IndexGeneration,
            "Completion records require a newer verified index generation.");
        var completed = CompletedBackup.OpenFromIndex(ManifestCodec.Encode(prepared.Manifest), ManifestCodec.Encode(prepared.Marker), index);
        history.Advance(completed, plan.PreviousBatchId);
        Dispose();
        return completed;
    }

    private void EnsureEditing()
    {
        ObjectDisposedException.ThrowIf(closed, this);
        Rules.Require(draft is null, "The completion records have already been prepared.");
    }

    public void Dispose()
    {
        if (closed) return;
        closed = true;
        history.Release(plan.Scope, plan.BatchId);
    }
}


