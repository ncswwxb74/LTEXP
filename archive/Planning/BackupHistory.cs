using System.Collections.Immutable;

namespace LTEXP.Archive.Planning;

public enum IndexCommitOutcome { Committed, PreviouslyVerified, Uncertain, Failed }
public sealed record IndexedObject(string TapePath, long Length, string? Sha256 = null);
public sealed record IndexReceipt(Guid VolumeId, ulong Generation, IndexCommitOutcome Outcome,
    ImmutableArray<IndexedObject> Objects);

public sealed class CompletedBackup
{
    private CompletedBackup(BackupManifest manifest, CompletionMarker marker, string markerSha256)
    {
        Manifest = manifest;
        Marker = marker;
        MarkerSha256 = markerSha256;
    }

    public BackupManifest Manifest { get; }
    public CompletionMarker Marker { get; }
    public string MarkerSha256 { get; }

    public VolumeManifest VerifyVolumeManifest(ReadOnlyMemory<byte> volumeBytes)
    {
        var volume = ManifestCodec.DecodeVolume(volumeBytes);
        var seal = Marker.VolumeSeals.SingleOrDefault(s => s.VolumeId == volume.VolumeId);
        Rules.Require(volume.BatchId == Manifest.BatchId && seal?.ManifestSha256 == ManifestCodec.Sha256(volumeBytes.Span),
            "Volume manifest does not match a completion seal.");
        var expected = Manifest.Entries.Where(e => e.Version?.WrittenInBatch == Manifest.BatchId &&
            e.Version.Streams[0].Location.VolumeId == volume.VolumeId).ToDictionary(e => e.Path, StringComparer.Ordinal);
        foreach (var file in volume.Units.SelectMany(u => u.Files))
            Rules.Require(expected.Remove(file.Path, out var entry) && entry.Version!.Id == file.Version.Id &&
                entry.Version.Streams.SequenceEqual(file.Version.Streams), "Volume manifest differs from the completed tree.");
        Rules.Require(expected.Count == 0, "Volume manifest omits files from the completed tree.");
        return volume;
    }

    public static CompletedBackup OpenFromIndex(ReadOnlyMemory<byte> manifestBytes, ReadOnlyMemory<byte> markerBytes,
        IndexReceipt index)
    {
        var manifest = ManifestCodec.DecodeBackup(manifestBytes);
        var marker = ManifestCodec.DecodeCompletion(markerBytes);
        string manifestHash = ManifestCodec.Sha256(manifestBytes.Span);
        string markerHash = ManifestCodec.Sha256(markerBytes.Span);
        Rules.Require(marker.BatchId == manifest.BatchId && marker.VolumeId == manifest.CompletionVolumeId &&
            marker.ManifestSha256 == manifestHash, "Completion marker does not match the batch manifest.");
        var finalSeal = marker.VolumeSeals.Single(s => s.VolumeId == marker.VolumeId);
        var observed = VerifiedIndex.Read(index, marker.VolumeId);
        Rules.Require(index.Generation > finalSeal.IndexGeneration, "Completion index predates the volume seal.");
        observed.Match(ManifestCodec.BackupPath(marker.BatchId), manifestBytes.Length, manifestHash);
        observed.Match(ManifestCodec.CompletionPath(marker.BatchId), markerBytes.Length, markerHash);
        observed.Match(ManifestCodec.VolumePath(marker.BatchId), null, finalSeal.ManifestSha256);
        var writeVolumes = manifest.Entries.Where(e => e.Version?.WrittenInBatch == manifest.BatchId)
            .Select(e => e.Version!.Streams[0].Location.VolumeId).Append(marker.VolumeId).ToHashSet();
        Rules.Require(writeVolumes.SetEquals(marker.VolumeSeals.Select(v => v.VolumeId)), "Completion seals do not match the write volumes.");
        return new(manifest, marker, markerHash);
    }
}

internal sealed class VerifiedIndex
{
    private readonly Dictionary<string, IndexedObject> objects = new(StringComparer.Ordinal);

    public static VerifiedIndex Read(IndexReceipt receipt, Guid expectedVolume)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        Rules.Require(receipt.VolumeId == expectedVolume && receipt.Generation > 0 &&
            receipt.Outcome is IndexCommitOutcome.Committed or IndexCommitOutcome.PreviouslyVerified &&
            !receipt.Objects.IsDefault, "Index commit is not verified for the expected volume.");
        var index = new VerifiedIndex();
        foreach (var item in receipt.Objects)
        {
            Rules.Require(item is { Length: >= 0 } && item.TapePath is not null, "Invalid indexed object.");
            Rules.Require(index.objects.TryAdd(item!.TapePath!, item), "Duplicate indexed object.");
        }
        return index;
    }

    public void Match(string path, long? length, string? hash = null) => Rules.Require(
        objects.TryGetValue(path, out var item) && (length is null || item.Length == length) &&
        (hash is null || item.Sha256 == hash), $"Index evidence does not match {path}.");
}

public sealed record ScopeHistory(BackupManifest? Latest, BackupManifest? LatestFull);

// Load verified completed batches from the local catalog at startup. Persist successful updates in the catalog.
public sealed class BackupHistory
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, CompletedBackup> batches = [];
    private readonly Dictionary<string, List<CompletedBackup>> scopes = new(StringComparer.Ordinal);

    private readonly Dictionary<string, Guid> active = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> activeBatches = [];

    internal void Acquire(BackupScope scope, Guid batch, Guid? expectedPrevious)
    {
        lock (gate)
        {
            Rules.Require(!active.ContainsKey(scope.Id) && !activeBatches.Contains(batch) && !batches.ContainsKey(batch),
                "A writer already owns this scope or batch ID.");
            Rules.Require(ReadScope(scope.Id).Latest?.BatchId == expectedPrevious, "The plan's scope history is stale.");
            active.Add(scope.Id, batch);
            activeBatches.Add(batch);
        }
    }

    internal void Release(BackupScope scope, Guid batch)
    {
        lock (gate)
        {
            if (active.GetValueOrDefault(scope.Id) != batch) return;
            active.Remove(scope.Id);
            activeBatches.Remove(batch);
        }
    }

    public ScopeHistory ForScope(BackupScope scope)
    {
        ManifestCodec.Validate(scope);
        lock (gate) return ReadScope(scope.Id);
    }

    internal ScopeHistory ForScope(BackupScope scope, Guid newBatch)
    {
        lock (gate)
        {
            Rules.Require(!batches.ContainsKey(newBatch), "Batch ID already exists in history.");
            return ReadScope(scope.Id);
        }
    }

    // A completion volume can be imported on its own. A missing predecessor terminates history traversal.
    public void Import(CompletedBackup completed)
    {
        ArgumentNullException.ThrowIfNull(completed);
        lock (gate)
        {
            Rules.Require(!active.ContainsKey(completed.Manifest.Scope.Id) && !activeBatches.Contains(completed.Manifest.BatchId),
                "Cannot import into an active scope or batch ID.");
            Add(completed);
        }
    }

    internal void Advance(CompletedBackup completed, Guid? expectedPrevious)
    {
        lock (gate)
        {
            var manifest = completed.Manifest;
            if (batches.TryGetValue(manifest.BatchId, out var existing) && existing.MarkerSha256 == completed.MarkerSha256)
                return;
            Rules.Require(ReadScope(manifest.Scope.Id).Latest?.BatchId == expectedPrevious,
                "The scope history advanced while this batch was running.");
            Add(completed);
        }
    }

    private void Add(CompletedBackup completed)
    {
        var manifest = completed.Manifest;
        if (batches.TryGetValue(manifest.BatchId, out var existing))
        {
            Rules.Require(existing.MarkerSha256 == completed.MarkerSha256, "Conflicting completed batch ID.");
            return;
        }
        if (!scopes.TryGetValue(manifest.Scope.Id, out var scope)) scope = [];
        Rules.Require(!scope.Any(b => b.Manifest.PreviousBatchId == manifest.PreviousBatchId), "Forked scope history.");
        foreach (Guid? reference in new[] { manifest.PreviousBatchId, manifest.BaselineBatchId })
            if (reference is Guid id && batches.TryGetValue(id, out var ancestor))
            {
                Rules.Require(ancestor.Manifest.Scope.Id == manifest.Scope.Id, "Cross-scope history reference.");
                if (manifest.Mode == BackupMode.Differential && id == manifest.BaselineBatchId)
                    Rules.Require(ancestor.Manifest.Mode == BackupMode.Full, "Differential baseline is not full.");
            }
        foreach (var dependent in batches.Values.Where(b => b.Manifest.PreviousBatchId == manifest.BatchId ||
                     b.Manifest.BaselineBatchId == manifest.BatchId))
        {
            Rules.Require(dependent.Manifest.Scope.Id == manifest.Scope.Id, "Cross-scope history reference.");
            if (dependent.Manifest.Mode == BackupMode.Differential && dependent.Manifest.BaselineBatchId == manifest.BatchId)
                Rules.Require(manifest.Mode == BackupMode.Full, "Differential baseline is not full.");
        }
        for (var cursor = manifest.PreviousBatchId; cursor is Guid id;)
        {
            Rules.Require(id != manifest.BatchId, "Cyclic scope history.");
            cursor = batches.TryGetValue(id, out var ancestor) ? ancestor.Manifest.PreviousBatchId : null;
        }
        batches.Add(manifest.BatchId, completed);
        scopes[manifest.Scope.Id] = scope;
        scope.Add(completed);
    }

    private ScopeHistory ReadScope(string scopeId)
    {
        if (!scopes.TryGetValue(scopeId, out var scope)) return new(null, null);
        var parentIds = scope.Select(b => b.Manifest.PreviousBatchId).ToHashSet();
        var heads = scope.Where(b => !parentIds.Contains(b.Manifest.BatchId)).Take(2).ToArray();
        Rules.Require(heads.Length == 1, "Scope history has disconnected heads. Load the missing batch chain before planning.");
        var head = heads[0].Manifest;
        for (BackupManifest? cursor = head; cursor is not null;)
        {
            if (cursor.Mode == BackupMode.Full) return new(head, cursor);
            if (cursor.Mode == BackupMode.Differential && cursor.BaselineBatchId is Guid full &&
                batches.TryGetValue(full, out var baseline)) return new(head, baseline.Manifest);
            cursor = cursor.PreviousBatchId is Guid id && batches.TryGetValue(id, out var prior) ? prior.Manifest : null;
        }
        return new(head, null);
    }
}



