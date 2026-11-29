using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace LTEXP.Restore;

/// <summary>A reader bound to one stable, open, read-only LTFS session.</summary>
public interface IRestoreRangeReader
{
    LtfsVolumeVersion Version { get; }

    /// <summary>Read into destination at a logical LTFS offset. Return 0 for EOF and throw on I/O failure.</summary>
    ValueTask<int> ReadAsync(string ltfsPath, long fileOffset, Memory<byte> destination,
        CancellationToken cancellationToken);
}

public sealed record RestoreExecutionOptions(int BufferSize = 256 * 1024, bool Overwrite = false);

public sealed record RestoredFile(string Id, string Destination, long Length, string Sha256);

public sealed record RestoreResult(IReadOnlyList<RestoredFile> Files, UInt128 ReadCalls,
    UInt128 SourceBytesRead, UInt128 DiscardedSourceBytes);

public static class RestoreExecutor
{
    public const int MaxBufferSize = 8 * 1024 * 1024;

    public static async Task<RestoreResult> ExecuteAsync(RestorePlan plan, IRestoreRangeReader reader,
        IReadOnlyDictionary<string, string> destinations, RestoreExecutionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(destinations);
        options ??= new RestoreExecutionOptions();
        if (options.BufferSize is <= 0 or > MaxBufferSize) throw new ArgumentOutOfRangeException(nameof(options));
        cancellationToken.ThrowIfCancellationRequested();
        CheckVersion(plan, reader);
        StagedOutput[] staged = ResolveDestinations(plan, destinations, options.Overwrite);
        if (staged.Length == 0) return new RestoreResult(Array.Empty<RestoredFile>(), 0, 0, 0);

        var files = new List<RestoredFile>(staged.Length);
        var buffer = new byte[options.BufferSize];
        UInt128 calls = 0, sourceBytes = 0, discardBytes = 0;
        try
        {
            foreach (StagedOutput item in staged)
            {
                cancellationToken.ThrowIfCancellationRequested();
                item.Create();
            }

            using (var writer = new OutputWriter(staged))
            {
                // Active slices stay live only until their last byte has been dispatched.
                var active = new List<RestoreSlice>();
                foreach (RestoreRead read in plan.Reads)
                {
                    long sourceOffset = read.SourceOffset;
                    long readEnd = sourceOffset + read.Length;
                    int nextSlice = 0;
                    while (sourceOffset < readEnd)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        CheckVersion(plan, reader);
                        int requested = (int)Math.Min(buffer.Length, readEnd - sourceOffset);
                        int count = await reader.ReadAsync(read.LtfsPath, sourceOffset,
                            buffer.AsMemory(0, requested), cancellationToken).ConfigureAwait(false);
                        if (count < 0 || count > requested)
                            throw new InvalidDataException($"Reader returned invalid byte count {count} for '{read.LtfsPath}'.");
                        if (count == 0)
                            throw new EndOfStreamException($"Unexpected EOF for '{read.LtfsPath}' at file offset {sourceOffset}. " +
                                $"{readEnd - sourceOffset} bytes remain in this read.");
                        calls++;
                        sourceBytes += (uint)count;
                        long chunkEnd = sourceOffset + count;
                        while (nextSlice < read.Slices.Count && read.Slices[nextSlice].SourceOffset < chunkEnd)
                            active.Add(read.Slices[nextSlice++]);

                        int retained = 0;
                        for (int i = 0; i < active.Count; i++)
                        {
                            RestoreSlice slice = active[i];
                            long start = Math.Max(sourceOffset, slice.SourceOffset);
                            long end = Math.Min(chunkEnd, slice.SourceEnd);
                            await writer.WriteAsync(slice.OutputIndex, slice.OutputOffset + (start - slice.SourceOffset),
                                buffer.AsMemory((int)(start - sourceOffset), (int)(end - start)), cancellationToken)
                                .ConfigureAwait(false);
                            if (slice.SourceEnd > chunkEnd) active[retained++] = slice;
                        }
                        active.RemoveRange(retained, active.Count - retained);
                        sourceOffset = chunkEnd;
                    }
                    discardBytes += (ulong)read.DiscardBytes;
                }

                Array.Clear(buffer);
                for (int i = 0; i < staged.Length; i++)
                {
                    foreach (RestoreHole hole in staged[i].Output.Holes)
                    {
                        long offset = hole.OutputOffset;
                        long remaining = hole.Length;
                        while (remaining > 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            int count = (int)Math.Min(buffer.Length, remaining);
                            await writer.WriteAsync(i, offset, buffer.AsMemory(0, count), cancellationToken)
                                .ConfigureAwait(false);
                            offset += count;
                            remaining -= count;
                        }
                    }
                }
            }

            CheckVersion(plan, reader);
            foreach (StagedOutput item in staged)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string hash = await HashOutputAsync(item, buffer, cancellationToken).ConfigureAwait(false);
                string? expected = item.Output.Request.ExpectedSha256;
                if (expected is not null && !hash.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"SHA-256 mismatch for '{item.Output.Request.Id}'. Expected {expected}, got {hash}.");
                files.Add(new RestoredFile(item.Output.Request.Id, item.Destination, item.Output.Length, hash));
            }

            // Once publication starts, finish the sequence without cancellation between moves.
            cancellationToken.ThrowIfCancellationRequested();
            CheckVersion(plan, reader);
            foreach (StagedOutput item in staged) item.Publish(options.Overwrite);
            return new RestoreResult(files.AsReadOnly(), calls, sourceBytes, discardBytes);
        }
        catch (Exception error)
        {
            var cleanupErrors = new List<Exception>();
            foreach (StagedOutput item in staged)
            {
                try { item.DeleteTemporary(); }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
                {
                    cleanupErrors.Add(cleanupError);
                }
            }
            if (cleanupErrors.Count != 0) error.Data["RestoreCleanupErrors"] = cleanupErrors.AsReadOnly();
            string[] published = staged.Where(item => item.Published).Select(item => item.Destination).ToArray();
            if (published.Length != 0) error.Data["RestorePublishedDestinations"] = published;
            throw;
        }
    }

    private static void CheckVersion(RestorePlan plan, IRestoreRangeReader reader)
    {
        if (reader.Version != plan.Version)
            throw new InvalidDataException("The reader volume UUID or index generation differs from the plan. Rebind to the current index.");
    }

    private static StagedOutput[] ResolveDestinations(RestorePlan plan,
        IReadOnlyDictionary<string, string> destinations, bool overwrite)
    {
        var byId = new Dictionary<string, string>(destinations, StringComparer.Ordinal);
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (byId.Count != plan.Outputs.Count) throw new ArgumentException("Provide exactly one destination per output ID.");
        return plan.Outputs.Select(output =>
        {
            if (!byId.TryGetValue(output.Request.Id, out string? destination))
                throw new ArgumentException($"Missing destination for '{output.Request.Id}'.");
            string fullPath = Path.GetFullPath(destination);
            if (!seen.Add(fullPath)) throw new ArgumentException($"Duplicate restore destination '{fullPath}'.");
            string? parent = Path.GetDirectoryName(fullPath);
            if (parent is null || !Directory.Exists(parent))
                throw new DirectoryNotFoundException($"Destination parent directory for '{fullPath}' does not exist.");
            if (Path.EndsInDirectorySeparator(fullPath) || Directory.Exists(fullPath) || (!overwrite && File.Exists(fullPath)))
                throw new IOException($"Restore destination is unavailable: '{fullPath}'.");
            return new StagedOutput(output, fullPath, parent);
        }).ToArray();
    }

    private static async Task<string> HashOutputAsync(StagedOutput item, byte[] buffer,
        CancellationToken cancellationToken)
    {
        using var handle = File.OpenHandle(item.TemporaryPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (RandomAccess.GetLength(handle) != item.Output.Length)
            throw new InvalidDataException($"Staged length mismatch for '{item.Output.Request.Id}'.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (long offset = 0; offset < item.Output.Length;)
        {
            int wanted = (int)Math.Min(buffer.Length, item.Output.Length - offset);
            int count = await RandomAccess.ReadAsync(handle, buffer.AsMemory(0, wanted), offset, cancellationToken)
                .ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException($"Unexpected EOF hashing '{item.Output.Request.Id}'.");
            hash.AppendData(buffer.AsSpan(0, count));
            offset += count;
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private sealed class StagedOutput(RestoreOutput output, string destination, string parent)
    {
        public RestoreOutput Output { get; } = output;
        public string Destination { get; } = destination;
        public string TemporaryPath { get; } = Path.Combine(parent, $".ltexp-restore-{Guid.NewGuid():N}.partial");
        public bool Published { get; private set; }
        private bool created;

        public void Create()
        {
            using var handle = File.OpenHandle(TemporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created = true;
        }

        public void Publish(bool overwrite)
        {
            File.Move(TemporaryPath, Destination, overwrite);
            Published = true;
        }

        public void DeleteTemporary()
        {
            if (created && !Published) File.Delete(TemporaryPath);
        }
    }

    private sealed class OutputWriter(StagedOutput[] outputs) : IDisposable
    {
        private int openIndex = -1;
        private SafeFileHandle? handle;

        public ValueTask WriteAsync(int index, long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            if (index != openIndex)
            {
                handle?.Dispose();
                handle = File.OpenHandle(outputs[index].TemporaryPath, FileMode.Open, FileAccess.Write, FileShare.None,
                    FileOptions.Asynchronous | FileOptions.RandomAccess);
                openIndex = index;
            }
            return RandomAccess.WriteAsync(handle!, data, offset, cancellationToken);
        }

        public void Dispose() => handle?.Dispose();
    }
}
