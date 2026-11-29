using LTEXP.Archive.Planning;

namespace LTEXP.Archive.Writing;

/// <summary>Opens a planned stream at byte zero. The writer owns and disposes the result.</summary>
public delegate ValueTask<Stream> OpenArchiveSource(
    SourceEntry entry, PlannedStream stream, CancellationToken cancellationToken);

public enum VolumeCommitStatus { Committed, AlreadyCommitted, Uncertain, Failed }

public readonly record struct VolumeCommit(VolumeCommitStatus Status, ulong IndexGeneration, string? Detail = null);

/// <summary>
/// One logical volume with verified identity. All paths are root-relative POSIX paths with a leading slash.
/// The caller grants the writer exclusive use of the batch namespace for the entire operation.
/// A physical adapter may request media changes between calls and must verify the volume identity on every bind.
/// Length and read operations see the current view, including staging files. After a successful commit they must
/// support readback of the committed objects. Commit and publication errors with an uncertain outcome stop the run.
/// </summary>
public interface IArchiveVolume
{
    Guid VolumeId { get; }
    /// <summary>Available payload bytes after any index and metadata reserve.</summary>
    ValueTask<long> GetAvailableBytesAsync(CancellationToken cancellationToken);
    /// <summary>Returns null only when the entry is absent. Transport errors and unavailable media must throw.</summary>
    ValueTask<long?> GetLengthAsync(string path, CancellationToken cancellationToken);
    ValueTask<Stream> OpenReadAsync(string path, CancellationToken cancellationToken);
    /// <summary>Creates an absent staging file. Dispose closes the write. The stream may be non-seekable.</summary>
    ValueTask<Stream> CreateStagingAsync(string path, CancellationToken cancellationToken);
    /// <summary>Flushes closed staging data. Publication may follow only after this succeeds.</summary>
    ValueTask FlushStagingAsync(string path, CancellationToken cancellationToken);
    /// <summary>Publishes a complete file atomically. Replace is used only for cumulative checkpoints.</summary>
    ValueTask PublishAsync(string stagingPath, string finalPath, bool replace, CancellationToken cancellationToken);
    /// <summary>Discards an incomplete artifact if present. It need not reclaim physical space.</summary>
    ValueTask DiscardAsync(string path, CancellationToken cancellationToken);
    /// <summary>
    /// Confirms all preceding changes to the volume namespace at a nonzero readable index generation.
    /// AlreadyCommitted is valid only when the adapter can prove those changes are in the prior index.
    /// After uncertainty, the next run must observe a reconciled index before reading entries.
    /// </summary>
    ValueTask<VolumeCommit> CommitAsync(CancellationToken cancellationToken);
}

/// <summary>Payload space was exhausted before the writer could commit the current unit.</summary>
public sealed class ArchiveVolumeFullException : IOException
{
    public ArchiveVolumeFullException(string message, Exception? innerException = null) : base(message, innerException) { }
}

public sealed class ArchiveNeedsVolumeException(Guid unitId)
    : IOException($"More volume space is needed for unit {unitId}. Resume with the original volumes and an additional volume.")
{
    public Guid UnitId { get; } = unitId;
}

public sealed class ArchiveCommitException(Guid volumeId, VolumeCommit result)
    : IOException($"Volume {volumeId} did not confirm its index commit ({result.Status}): {result.Detail}")
{
    public Guid VolumeId { get; } = volumeId;
    public VolumeCommit Result { get; } = result;
}

public sealed class ArchiveSourceChangedException(string path, string streamName, string reason)
    : IOException($"Source changed for '{path}' (stream '{streamName}'): {reason}")
{
    public string Path { get; } = path;
    public string StreamName { get; } = streamName;
}

public sealed record ArchiveWriteResult(CompletedBackup Backup, bool AlreadyCompleted, ArchiveCompletionEvidence Evidence)
{
    public BackupManifest Manifest => Backup.Manifest;
    public CompletionMarker Completion => Backup.Marker;
}

public sealed record ArchiveCompletionEvidence(byte[] Manifest, byte[] Marker, byte[] VolumeManifest, IndexReceipt Index);

public sealed record ArchiveVolumeCheckpoint(byte[] Binding, byte[] VolumeManifest, IndexReceipt Index);

public sealed record ArchiveWriteOptions(int FirstWritableVolumeIndex = 0,
    Action<ArchiveVolumeCheckpoint>? ObserveCheckpoint = null);
