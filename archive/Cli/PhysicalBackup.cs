using LTEXP.Archive.Planning;
using LTEXP.Archive.Writing;

namespace LTEXP.Cli;

internal static partial class PhysicalBackup
{
    internal readonly record struct TapeLease(IArchiveVolume Volume, IAsyncDisposable Lifetime) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Lifetime.DisposeAsync();
    }

    internal delegate ValueTask<TapeLease> OpenTape(string device, Guid volumeId, Guid batchId, CancellationToken cancellationToken);

    public static Task Run(Arguments args, CancellationToken token) => Run(args, OpenPhysicalTape, token);

    internal static async Task Run(Arguments args, OpenTape open, CancellationToken token)
    {
        var settings = BackupSettings.Parse(args, "tape");
        string device = args.Required("--device");
        if (!Guid.TryParse(args.Required("--volume-uuid"), out var volumeId) || volumeId == Guid.Empty)
            throw new ArgumentException("Provide a valid, nonempty tape UUID.");

        using var historyLock = Media.Lock(settings.Catalog, ".ltexp-history-lock");
        var state = BackupJobState.Load(settings);
        if (BackupJob.ShowCompleted(settings)) return;
        if (state is not null)
        {
            var active = state.VolumeIds.Skip(state.RetiredTapes.Length).SingleOrDefault();
            if (active != Guid.Empty && active != volumeId)
                throw new InvalidDataException($"Reinsert volume {active:D} and resume batch {settings.BatchId:D} before switching media.");
            if (state.RetiredTapes.Any(t => t.VolumeId == volumeId))
                throw new InvalidDataException($"Volume {volumeId:D} is already closed for this batch. Supply a different tape UUID.");
        }

        var history = CatalogRecord.History(settings.Catalog);
        var source = new BackupJob.JobSource(settings, state?.OriginalSource);
        ArchiveVolumeCheckpoint? checkpoint = null;
        ArchiveNeedsVolumeException? needsVolume = null;
        await using (var mounted = await open(device, volumeId, settings.BatchId, token))
        {
            if (mounted.Volume.VolumeId != volumeId)
                throw new InvalidDataException($"Expected volume {volumeId:D}, found {mounted.Volume.VolumeId:D}.");

            var previous = state?.RetiredTapes ?? [];
            IArchiveVolume[] volumes = [.. previous.Select(t => new RetiredVolume(settings.BatchId, t)), mounted.Volume];
            var budgets = await BackupJob.ReadBudgets(volumes, token);
            var plan = BackupJob.MakePlan(settings, history, state, source, budgets, token);
            BackupJob.PrintPlan(plan, budgets);
            BackupJob.CheckRequiredFull(plan);
            var ids = volumes.Select(v => v.VolumeId).ToArray();
            if (state is null)
            {
                state = BackupJob.NewState(settings, plan, source, budgets, ids, token);
                state.Save(settings);
            }
            else if (ids.Length != state.VolumeIds.Length)
            {
                state = state with { VolumeIds = ids };
                state.Save(settings);
            }

            try
            {
                await BackupJob.Execute(settings, history, plan, source, volumes, token,
                    new ArchiveWriteOptions(FirstWritableVolumeIndex: previous.Length, ObserveCheckpoint: observed =>
                    {
                        if (observed.Index.VolumeId == volumeId) checkpoint = observed;
                    }));
            }
            catch (ArchiveNeedsVolumeException error) { needsVolume = error; }
        }

        if (needsVolume is not null)
        {
            var retirement = new RetiredTape(volumeId, checkpoint);
            // Validate the archived evidence before allowing the current cartridge to be replaced.
            _ = new RetiredVolume(settings.BatchId, retirement);
            state = state with { RetiredTapes = [.. state.RetiredTapes, retirement] };
            state.Save(settings);
            throw new IOException($"Volume {volumeId:D} is closed. Resume with --batch {settings.BatchId:D} and the next tape's --volume-uuid. Pending unit {needsVolume.UnitId:D}.", needsVolume);
        }
        Console.WriteLine("Completed manifest: " + BackupJob.CatalogPath(settings));
    }

    // Only a verified indexed checkpoint survives a tape change. The previous tape is read-only to this run.
    private sealed class RetiredVolume : IArchiveVolume
    {
        private readonly Dictionary<string, byte[]> metadata = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> objects = new(StringComparer.Ordinal);
        private readonly ulong generation;
        public Guid VolumeId { get; }

        public RetiredVolume(Guid batch, RetiredTape tape)
        {
            VolumeId = tape.VolumeId;
            if (tape.Checkpoint is not { } checkpoint) return;
            var receipt = ManifestCodec.DecodeVolume(checkpoint.VolumeManifest);
            var index = checkpoint.Index;
            var receiptPath = ManifestCodec.VolumePath(batch);
            if (receipt.BatchId != batch || receipt.VolumeId != tape.VolumeId || index.VolumeId != tape.VolumeId ||
                index.Generation == 0 || index.Outcome is not (IndexCommitOutcome.Committed or IndexCommitOutcome.PreviouslyVerified))
                throw new InvalidDataException("A prior tape has invalid checkpoint identity or index evidence.");
            foreach (var obj in index.Objects)
                if (!objects.TryAdd(obj.TapePath, obj.Length) || obj.Length < 0)
                    throw new InvalidDataException("A prior tape has invalid indexed objects.");
            var indexedReceipt = index.Objects.SingleOrDefault(obj => obj.TapePath == receiptPath);
            if (indexedReceipt is null || indexedReceipt.Length != checkpoint.VolumeManifest.LongLength ||
                indexedReceipt.Sha256 != ManifestCodec.Sha256(checkpoint.VolumeManifest))
                throw new InvalidDataException("A prior tape's index does not verify its checkpoint bytes.");
            generation = index.Generation;
            metadata.Add(ArchiveWriter.PlanBindingPath(batch), checkpoint.Binding);
            metadata.Add(receiptPath, checkpoint.VolumeManifest);
        }

        public ValueTask<long> GetAvailableBytesAsync(CancellationToken token) => ValueTask.FromResult(0L);
        public ValueTask<long?> GetLengthAsync(string path, CancellationToken token) =>
            ValueTask.FromResult<long?>(metadata.TryGetValue(path, out var bytes) ? bytes.LongLength :
                objects.TryGetValue(path, out var length) ? length : null);
        public ValueTask<Stream> OpenReadAsync(string path, CancellationToken token) =>
            ValueTask.FromResult<Stream>(new MemoryStream(metadata[path], writable: false));
        public ValueTask<VolumeCommit> CommitAsync(CancellationToken token) =>
            ValueTask.FromResult(generation != 0 ? new VolumeCommit(VolumeCommitStatus.AlreadyCommitted, generation) :
                new VolumeCommit(VolumeCommitStatus.Failed, 0, "There is no cached checkpoint."));
        public ValueTask<Stream> CreateStagingAsync(string path, CancellationToken token) => throw ReadOnly();
        public ValueTask FlushStagingAsync(string path, CancellationToken token) => throw ReadOnly();
        public ValueTask PublishAsync(string stagingPath, string finalPath, bool replace, CancellationToken token) => throw ReadOnly();
        public ValueTask DiscardAsync(string path, CancellationToken token) => throw ReadOnly();
        private static InvalidOperationException ReadOnly() => new("A prior tape cannot be written after a media change.");
    }
}
