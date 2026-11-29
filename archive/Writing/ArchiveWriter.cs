using System.Buffers;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using LTEXP.Archive.Planning;

namespace LTEXP.Archive.Writing;

public static class ArchiveWriter
{
    public static string PlanBindingPath(Guid batchId) => $"/LTEXP/{batchId:N}/write-plan.json";

    private const int BufferSize = 128 * 1024;

    /// <summary>
    /// Writes or resumes a batch. Pass the same plan, history, and volumes in the original order.
    /// Add volumes at the end when additional space is needed. Source streams can be forward-only.
    /// The final source observer supplies a fresh inventory or returns the original inventory after validating it.
    /// </summary>
    public static async Task<ArchiveWriteResult> WriteAsync(BackupPlan plan, BackupHistory history,
        IReadOnlyList<IArchiveVolume> volumes, OpenArchiveSource openSource,
        Func<CancellationToken, ValueTask<IEnumerable<SourceEntry>>> observeSource,
        CancellationToken cancellationToken = default, ArchiveWriteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(volumes);
        ArgumentNullException.ThrowIfNull(openSource);
        ArgumentNullException.ThrowIfNull(observeSource);
        return await new Run(plan, history, volumes.ToArray(), openSource, observeSource, cancellationToken, options ?? new()).ExecuteAsync();
    }

    private sealed class Run(BackupPlan plan, BackupHistory history, IArchiveVolume[] volumes,
        OpenArchiveSource openSource, Func<CancellationToken, ValueTask<IEnumerable<SourceEntry>>> observeSource,
        CancellationToken ct, ArchiveWriteOptions options)
    {
        private readonly Dictionary<string, SourceEntry> sources = plan.Source.ToDictionary(x => x.Path, StringComparer.Ordinal);
        private string Root => $"/LTEXP/{plan.BatchId:N}";
        private string PlanPath => PlanBindingPath(plan.BatchId);
        private string ReceiptPath => ManifestCodec.VolumePath(plan.BatchId);
        private string ManifestPath => ManifestCodec.BackupPath(plan.BatchId);
        private string MarkerPath => ManifestCodec.CompletionPath(plan.BatchId);
        private readonly Dictionary<Guid, VolumeManifest> receipts = [];
        private readonly Dictionary<Guid, IndexReceipt> indexes = [];
        private string fingerprint = "";

        public async Task<ArchiveWriteResult> ExecuteAsync()
        {
            ct.ThrowIfCancellationRequested();
            if (volumes.Length == 0 || volumes.Any(v => v is null || v.VolumeId == Guid.Empty) ||
                volumes.Select(v => v.VolumeId).Distinct().Count() != volumes.Length)
                throw new ArgumentException("Supply one or more distinct, identified volumes.", nameof(volumes));
            if (options.FirstWritableVolumeIndex < 0 || options.FirstWritableVolumeIndex >= volumes.Length)
                throw new ArgumentOutOfRangeException(nameof(options));
            if (plan.RequiredFull) throw new InvalidOperationException("A successful full backup is required first.");
            ValidateLoosePaths();
            fingerprint = Fingerprint(plan);
            int? completedOn = await ReconcileAsync();
            if (completedOn is int completedIndex)
                return await RecoverCompletionAsync(volumes[completedIndex]);

            using var session = new BackupCommitSession(plan, history);
            int active = 0;
            for (int i = 0; i < volumes.Length; i++)
            {
                var volume = volumes[i];
                if (!receipts.TryGetValue(volume.VolumeId, out var receipt)) continue;
                session.ResumeVolume(ManifestCodec.Encode(receipt), indexes[volume.VolumeId]);
                active = i;
            }

            active = Math.Max(active, options.FirstWritableVolumeIndex);
            while (session.NextUnit is { } unit)
            {
                ct.ThrowIfCancellationRequested();
                if (active == volumes.Length) throw new ArchiveNeedsVolumeException(unit.Id);
                var volume = volumes[active];
                var length = ActualLength(unit);
                WriteReceipt? written = null;
                try
                {
                    var hasArtifacts = await HasPayloadArtifactsAsync(volume, unit);
                    if (hasArtifacts || await volume.GetAvailableBytesAsync(ct) >= length)
                    {
                        await BindPlanAsync(volume, active, hasArtifacts);
                        if (hasArtifacts) await DiscardIncompleteAsync(volume, unit);
                        if (await volume.GetAvailableBytesAsync(ct) >= length)
                            written = await WriteUnitAsync(volume, unit, length);
                    }
                }
                catch (ArchiveVolumeFullException) { }
                catch (IOException error) when (error.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027)) { }

                if (written is null)
                {
                    if (session.StagedUnitCount > 0) await CheckpointAsync(session, volume);
                    active++;
                    continue;
                }

                session.Stage(written);
                int interval = unit.Layout == ArchiveLayout.PaxTar ? 1 : plan.Options.LooseFilesPerCommit;
                if (session.StagedUnitCount == interval || session.NextUnit is null)
                    await CheckpointAsync(session, volume);
            }

            var final = volumes[active];
            await BindPlanAsync(final, active);
            if (!receipts.ContainsKey(final.VolumeId)) await CheckpointAsync(session, final);
            var draft = session.PrepareCompletion(final.VolumeId, await observeSource(ct));
            var manifestBytes = ManifestCodec.Encode(draft.Manifest);
            var markerBytes = ManifestCodec.Encode(draft.Marker);
            await PublishImmutableAsync(final, ManifestPath, manifestBytes, $"{Root}/pending/manifest");
            await PublishImmutableAsync(final, MarkerPath, markerBytes, $"{Root}/pending/complete");
            var index = await ReadCompletionIndexAsync(final, manifestBytes, markerBytes);
            return new(session.ConfirmCompletion(index), AlreadyCompleted: false,
                new(manifestBytes, markerBytes, ManifestCodec.Encode(receipts[final.VolumeId]), index));
        }

        private async Task<int?> ReconcileAsync()
        {
            int? completed = null;
            int nextUnit = 0;
            for (int i = 0; i < volumes.Length; i++)
            {
                var volume = volumes[i];
                var binding = await ReadOptionalAsync(volume, PlanPath);
                if (binding is not null) VerifyBinding(binding, i);
                var receiptBytes = await ReadOptionalAsync(volume, ReceiptPath);
                var markerLength = await volume.GetLengthAsync(MarkerPath, ct);
                if (receiptBytes is null && markerLength is null) continue;
                if (binding is null || receiptBytes is null || completed is not null)
                    throw new InvalidDataException("Incomplete or conflicting batch checkpoints.");
                var receipt = ManifestCodec.DecodeVolume(receiptBytes);
                if (receipt.BatchId != plan.BatchId || receipt.VolumeId != volume.VolumeId ||
                    !receiptBytes.AsSpan().SequenceEqual(ManifestCodec.Encode(receipt)))
                    throw new InvalidDataException("Volume checkpoint identity or encoding does not match this batch.");
                foreach (var unit in receipt.Units)
                {
                    if (nextUnit >= plan.Units.Length || plan.Units[nextUnit].Id != unit.UnitId)
                        throw new InvalidDataException("Volume checkpoints do not form a prefix of the plan in volume order.");
                    VerifyUnit(unit, plan.Units[nextUnit++]);
                }
                if (receipt.Units.IsEmpty && nextUnit != plan.Units.Length)
                    throw new InvalidDataException("An empty checkpoint is only valid on a completion volume.");
                // Directory publication may have survived a crash before its synthetic commit. Reconfirm it.
                var index = await ReadVolumeIndexAsync(volume, receipt, receiptBytes);
                indexes.Add(volume.VolumeId, index);
                receipts.Add(volume.VolumeId, receipt);
                options.ObserveCheckpoint?.Invoke(new(binding, receiptBytes, index));
                if (markerLength is not null) completed = i;
            }
            if (completed is not null && nextUnit != plan.Units.Length)
                throw new InvalidDataException("The completion marker has missing write units.");
            return completed;
        }

        private async Task<ArchiveWriteResult> RecoverCompletionAsync(IArchiveVolume volume)
        {
            var manifestBytes = await ReadRequiredAsync(volume, ManifestPath);
            var markerBytes = await ReadRequiredAsync(volume, MarkerPath);
            var marker = ManifestCodec.DecodeCompletion(markerBytes);
            if (marker.BatchId != plan.BatchId || marker.VolumeId != volume.VolumeId ||
                marker.ManifestSha256 != ManifestCodec.Sha256(manifestBytes) ||
                marker.VolumeSeals.Length != indexes.Count || marker.VolumeSeals.Any(seal =>
                    !indexes.TryGetValue(seal.VolumeId, out var index) || index.Generation < seal.IndexGeneration ||
                    index.Objects.Single(x => x.TapePath == ReceiptPath).Sha256 != seal.ManifestSha256))
                throw new InvalidDataException("Completion marker does not match the observed volume checkpoints.");
            var expected = RebuildManifest(volume.VolumeId);
            if (!manifestBytes.AsSpan().SequenceEqual(ManifestCodec.Encode(expected)))
                throw new InvalidDataException("Completed manifest does not match the plan and volume checkpoints.");
            var completionIndex = await ReadCompletionIndexAsync(volume, manifestBytes, markerBytes);
            var backup = CompletedBackup.OpenFromIndex(manifestBytes, markerBytes, completionIndex);
            history.Import(backup);
            return new(backup, AlreadyCompleted: true,
                new(manifestBytes, markerBytes, ManifestCodec.Encode(receipts[volume.VolumeId]), completionIndex));
        }

        private BackupManifest RebuildManifest(Guid finalVolume)
        {
            var written = receipts.Values.SelectMany(v => v.Units).SelectMany(u => u.Files)
                .ToDictionary(f => f.Path, f => f.Version, StringComparer.Ordinal);
            var entries = plan.Source.Select(entry => new ManifestEntry(entry.Path, entry.Kind, entry.Times,
                entry.Kind == EntryKind.File ? plan.Reused.GetValueOrDefault(entry.Path) ?? written[entry.Path] : null,
                entry.LinkTarget, entry.SkipReason)).ToImmutableArray();
            return new(ManifestCodec.CurrentVersion, plan.BatchId, plan.Scope, plan.Mode, plan.Layout,
                plan.Comparison, plan.BaselineBatchId, plan.PreviousBatchId, finalVolume, entries);
        }

        private async Task CheckpointAsync(BackupCommitSession session, IArchiveVolume volume)
        {
            var receipt = session.PrepareVolume(volume.VolumeId);
            var bytes = ManifestCodec.Encode(receipt);
            await PublishAsync(volume, $"{Root}/pending/volume", ReceiptPath, bytes, receipts.ContainsKey(volume.VolumeId));
            var index = await ReadVolumeIndexAsync(volume, receipt, bytes);
            session.ConfirmVolume(volume.VolumeId, index);
            receipts[volume.VolumeId] = receipt;
            indexes[volume.VolumeId] = index;
            if (options.ObserveCheckpoint is { } observe)
                observe(new(await ReadRequiredAsync(volume, PlanPath), bytes, index));
        }

        private async Task<IndexReceipt> ReadVolumeIndexAsync(IArchiveVolume volume, VolumeManifest receipt, byte[] receiptBytes)
        {
            var commit = await CommitAsync(volume);
            var objects = ImmutableArray.CreateBuilder<IndexedObject>();
            objects.Add(await ObserveMetadataAsync(volume, ReceiptPath, receiptBytes));
            foreach (var unit in receipt.Units)
            {
                var locations = unit.Files.SelectMany(f => f.Version.Streams).Select(s => s.Location);
                var first = locations.First();
                if (first.Layout == ArchiveLayout.PaxTar)
                {
                    await VerifyLengthAsync(volume, first.TapePath, unit.StoredBytes);
                    objects.Add(new(first.TapePath, unit.StoredBytes));
                }
                else foreach (var location in locations)
                {
                    await VerifyLengthAsync(volume, location.TapePath, location.Length);
                    objects.Add(new(location.TapePath, location.Length));
                }
            }
            return new(volume.VolumeId, commit.IndexGeneration, Outcome(commit), objects.ToImmutable());
        }

        private async Task<IndexReceipt> ReadCompletionIndexAsync(IArchiveVolume volume, byte[] manifestBytes, byte[] markerBytes)
        {
            var commit = await CommitAsync(volume);
            var receiptBytes = ManifestCodec.Encode(receipts[volume.VolumeId]);
            return new(volume.VolumeId, commit.IndexGeneration, Outcome(commit),
                [await ObserveMetadataAsync(volume, ReceiptPath, receiptBytes),
                 await ObserveMetadataAsync(volume, ManifestPath, manifestBytes),
                 await ObserveMetadataAsync(volume, MarkerPath, markerBytes)]);
        }

        private async Task<VolumeCommit> CommitAsync(IArchiveVolume volume)
        {
            var result = await volume.CommitAsync(ct);
            if (result.Status is not (VolumeCommitStatus.Committed or VolumeCommitStatus.AlreadyCommitted) || result.IndexGeneration == 0)
                throw new ArchiveCommitException(volume.VolumeId, result);
            return result;
        }

        private static IndexCommitOutcome Outcome(VolumeCommit commit) => commit.Status == VolumeCommitStatus.Committed
            ? IndexCommitOutcome.Committed : IndexCommitOutcome.PreviouslyVerified;

        private async Task<IndexedObject> ObserveMetadataAsync(IArchiveVolume volume, string path, byte[] expected)
        {
            var bytes = await ReadRequiredAsync(volume, path);
            if (!expected.AsSpan().SequenceEqual(bytes)) throw new InvalidDataException($"Indexed metadata mismatch for {path}.");
            return new(path, bytes.LongLength, ManifestCodec.Sha256(bytes));
        }

        private async Task BindPlanAsync(IArchiveVolume volume, int ordinal, bool existingPayload = false)
        {
            var bound = await ReadOptionalAsync(volume, PlanPath);
            if (bound is not null) { VerifyBinding(bound, ordinal); return; }
            if (existingPayload) throw new InvalidDataException("Payload artifacts have no matching on-volume plan binding.");
            await PublishAsync(volume, $"{Root}/pending/plan", PlanPath, Binding(ordinal), replace: false);
        }

        private byte[] Binding(int ordinal) => JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 1,
            PlanSha256 = fingerprint,
            VolumePrefix = volumes.Take(ordinal + 1).Select(v => v.VolumeId)
        });

        private void VerifyBinding(byte[] bytes, int ordinal)
        {
            if (!bytes.AsSpan().SequenceEqual(Binding(ordinal)))
                throw new InvalidDataException("The on-volume plan or ordered volume prefix differs from this run.");
        }

        private static string Fingerprint(BackupPlan plan) => ManifestCodec.Sha256(JsonSerializer.SerializeToUtf8Bytes(new
        {
            plan.BatchId, plan.Scope, plan.Mode, plan.Layout, plan.Comparison, plan.PreviousBatchId, plan.BaselineBatchId,
            plan.Source, plan.Units, Reused = plan.Reused.OrderBy(x => x.Key, StringComparer.Ordinal)
        }));

        private async Task PublishImmutableAsync(IArchiveVolume volume, string path, byte[] bytes, string pending)
        {
            var existing = await ReadOptionalAsync(volume, path);
            if (existing is null) await PublishAsync(volume, pending, path, bytes, replace: false);
            else if (!existing.AsSpan().SequenceEqual(bytes)) throw new InvalidDataException($"Conflicting metadata at {path}.");
        }

        private async Task PublishAsync(IArchiveVolume volume, string staged, string path, byte[] bytes, bool replace)
        {
            await volume.DiscardAsync(staged, ct);
            await using (var stream = await volume.CreateStagingAsync(staged, ct))
                await stream.WriteAsync(bytes, ct);
            await FinishStagingAsync(volume, staged, bytes.LongLength);
            await volume.PublishAsync(staged, path, replace, ct);
        }

        private async Task<byte[]> ReadRequiredAsync(IArchiveVolume volume, string path) =>
            await ReadOptionalAsync(volume, path) ?? throw new InvalidDataException($"Missing indexed metadata at {path}.");

        private async Task<byte[]?> ReadOptionalAsync(IArchiveVolume volume, string path)
        {
            var length = await volume.GetLengthAsync(path, ct);
            if (length is null) return null;
            if (length < 0 || length > Array.MaxLength) throw new InvalidDataException($"Unsupported metadata length for {path}.");
            await using var reader = await volume.OpenReadAsync(path, ct);
            var data = new byte[(int)length];
            await reader.ReadExactlyAsync(data, ct);
            var extra = new byte[1];
            if (await reader.ReadAsync(extra, ct) != 0) throw new InvalidDataException($"Metadata length changed for {path}.");
            return data;
        }

        private async Task FinishStagingAsync(IArchiveVolume volume, string path, long length)
        {
            await volume.FlushStagingAsync(path, ct);
            await VerifyLengthAsync(volume, path, length);
        }

        private async Task VerifyLengthAsync(IArchiveVolume volume, string path, long length)
        {
            if (await volume.GetLengthAsync(path, ct) != length)
                throw new InvalidDataException($"Expected {length} bytes on volume {volume.VolumeId} at {path}.");
        }

        private string PendingPath(WriteUnit unit, int part) => $"{Root}/pending/{unit.Id:N}/{part}";

        private IEnumerable<(string Staged, string Final)> PayloadPaths(WriteUnit unit)
        {
            if (unit.Layout == ArchiveLayout.PaxTar) yield return (PendingPath(unit, 0), unit.TarTapePath!);
            else
            {
                int part = 0;
                foreach (var stream in unit.Files.SelectMany(f => f.Streams))
                    yield return (PendingPath(unit, part++), stream.StoragePath);
            }
        }

        private async Task<bool> HasPayloadArtifactsAsync(IArchiveVolume volume, WriteUnit unit)
        {
            foreach (var (staged, final) in PayloadPaths(unit))
                if (await volume.GetLengthAsync(staged, ct) is not null || await volume.GetLengthAsync(final, ct) is not null)
                    return true;
            return false;
        }

        private async Task DiscardIncompleteAsync(IArchiveVolume volume, WriteUnit unit)
        {
            foreach (var (staged, final) in PayloadPaths(unit))
            {
                await volume.DiscardAsync(staged, ct);
                await volume.DiscardAsync(final, ct);
            }
        }

        private long ActualLength(WriteUnit unit)
        {
            bool tar = unit.Layout == ArchiveLayout.PaxTar;
            long length = tar ? 1024 : 0;
            foreach (var file in unit.Files)
            foreach (var stream in file.Streams)
            {
                length = checked(length + stream.Length);
                if (tar) length = checked(length + PaxTar.PrefixLength(stream.StoragePath, stream.Length,
                    sources[file.Path].Times!.Modified) + PaxTar.Padding(stream.Length));
            }
            return length;
        }

        private async Task<WriteReceipt> WriteUnitAsync(IArchiveVolume volume, WriteUnit unit, long length)
        {
            var files = unit.Layout == ArchiveLayout.PaxTar
                ? await WriteTarAsync(volume, unit, length) : await WriteLooseAsync(volume, unit);
            return new(unit.Id, volume.VolumeId, length, files);
        }

        private async Task<ImmutableArray<WrittenFile>> WriteTarAsync(IArchiveVolume volume, WriteUnit unit, long length)
        {
            var files = ImmutableArray.CreateBuilder<WrittenFile>();
            var staged = PendingPath(unit, 0);
            await using (var target = await volume.CreateStagingAsync(staged, ct))
            {
                int member = 0;
                long offset = 0;
                foreach (var file in unit.Files)
                {
                    var source = sources[file.Path];
                    var streams = ImmutableArray.CreateBuilder<WrittenStream>();
                    foreach (var stream in file.Streams)
                    {
                        await PaxTar.WritePrefixAsync(target, member++, stream.StoragePath, stream.Length, source.Times!.Modified, ct);
                        offset = checked(offset + PaxTar.PrefixLength(stream.StoragePath, stream.Length, source.Times.Modified));
                        streams.Add(await CopyAsync(source, stream, target, offset));
                        await PaxTar.WritePaddingAsync(target, stream.Length, ct);
                        offset = checked(offset + stream.Length + PaxTar.Padding(stream.Length));
                    }
                    files.Add(new(file.Path, source, streams.ToImmutable()));
                }
                await PaxTar.FinishAsync(target, ct);
            }
            await FinishStagingAsync(volume, staged, length);
            await volume.PublishAsync(staged, unit.TarTapePath!, replace: false, ct);
            return files.ToImmutable();
        }

        private async Task<ImmutableArray<WrittenFile>> WriteLooseAsync(IArchiveVolume volume, WriteUnit unit)
        {
            var file = unit.Files.Single();
            var source = sources[file.Path];
            var streams = ImmutableArray.CreateBuilder<WrittenStream>();
            for (int part = 0; part < file.Streams.Length; part++)
            {
                var stream = file.Streams[part];
                var staged = PendingPath(unit, part);
                await using (var target = await volume.CreateStagingAsync(staged, ct))
                    streams.Add(await CopyAsync(source, stream, target, 0));
                await FinishStagingAsync(volume, staged, stream.Length);
            }
            foreach (var (staged, final) in PayloadPaths(unit))
                await volume.PublishAsync(staged, final, replace: false, ct);
            return [new(file.Path, source, streams.ToImmutable())];
        }

        private async Task<WrittenStream> CopyAsync(SourceEntry entry, PlannedStream stream, Stream target, long offset)
        {
            await using var source = await openSource(entry, stream, ct);
            using var checksum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                long remaining = stream.Length;
                while (remaining > 0)
                {
                    int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(BufferSize, remaining)), ct);
                    if (read == 0) throw new ArchiveSourceChangedException(entry.Path, stream.Name, "stream ended early");
                    checksum.AppendData(buffer.AsSpan(0, read));
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                    remaining -= read;
                }
                if (await source.ReadAsync(buffer.AsMemory(0, 1), ct) != 0)
                    throw new ArchiveSourceChangedException(entry.Path, stream.Name, "stream grew");
                var hash = Convert.ToHexString(checksum.GetHashAndReset()).ToLowerInvariant();
                if (stream.ExpectedSha256 is not null && stream.ExpectedSha256 != hash)
                    throw new ArchiveSourceChangedException(entry.Path, stream.Name, "SHA-256 differs from the plan");
                return new(stream.Name, stream.Length, hash, offset);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        private void VerifyUnit(CommittedUnit actual, WriteUnit expected)
        {
            if (actual.StoredBytes != ActualLength(expected) || actual.Files.Length != expected.Files.Length)
                throw new InvalidDataException("Committed unit shape differs from the plan.");
            bool tar = expected.Layout == ArchiveLayout.PaxTar;
            long offset = 0;
            for (int i = 0; i < expected.Files.Length; i++)
            {
                var file = expected.Files[i];
                var committed = actual.Files[i];
                if (committed.Path != file.Path || committed.Version.Id != file.VersionId ||
                    committed.Version.Streams.Length != file.Streams.Length)
                    throw new InvalidDataException("Committed file differs from the plan.");
                for (int j = 0; j < file.Streams.Length; j++)
                {
                    var stream = file.Streams[j];
                    var saved = committed.Version.Streams[j];
                    if (tar) offset = checked(offset + PaxTar.PrefixLength(stream.StoragePath, stream.Length, sources[file.Path].Times!.Modified));
                    if (saved.Name != stream.Name || saved.Length != stream.Length || saved.Location.Layout != expected.Layout ||
                        saved.Location.DataOffset != offset || (stream.ExpectedSha256 is not null && saved.Sha256 != stream.ExpectedSha256))
                        throw new InvalidDataException("Committed stream differs from the plan.");
                    if (tar) offset = checked(offset + stream.Length + PaxTar.Padding(stream.Length));
                }
            }
        }

        private void ValidateLoosePaths()
        {
            if (plan.Layout != ArchiveLayout.LooseFiles) return;
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in plan.Units.SelectMany(PayloadPaths).Select(p => p.Final))
            {
                if (!files.Add(path) || directories.Contains(path))
                    throw new InvalidDataException($"Loose archive paths collide at {path}.");
                for (int end = path.LastIndexOf('/'); end > 0; end = path.LastIndexOf('/', end - 1))
                {
                    var parent = path[..end];
                    if (files.Contains(parent)) throw new InvalidDataException($"Loose archive paths collide at {parent}.");
                    if (!directories.Add(parent)) break;
                }
            }
        }
    }
}
