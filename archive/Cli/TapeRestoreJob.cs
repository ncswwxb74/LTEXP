using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using LTEXP.Archive.Planning;
using LTEXP.Restore;
using Microsoft.Win32.SafeHandles;
using CatalogPlan = LTEXP.Archive.Planning.RestorePlan;
using CatalogRead = LTEXP.Archive.Planning.RestoreRead;
using PhysicalPlan = LTEXP.Restore.RestorePlan;
using PhysicalPlanner = LTEXP.Restore.RestorePlanner;

namespace LTEXP.Cli;

internal static class TapeRestoreJob
{
    private const string StateSuffix = ".ltexp-tape-recover";
    private const int BufferSize = 256 * 1024;
    private static readonly IReadOnlyDictionary<Guid, string> NoDirectoryVolumes = new Dictionary<Guid, string>();

    internal static Task Run(Arguments args, CancellationToken token) =>
        Run(args, TapeJob.OpenNativeAsync, Console.Out, token);

    internal static async Task Run(Arguments args, Func<string, CancellationToken, Task<TapeJob.ITapeSession>> openSession,
        TextWriter output, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Tape recovery requires Windows.");
        string device = args.Required("--device");
        string manifest = SafePaths.Full(args.Required("--manifest"));
        string history = SafePaths.Full(args.Required("--history"));
        string destination = SafePaths.Full(args.Required("--destination"));
        SafePaths.NoLinks(destination);
        string parent = Path.GetDirectoryName(destination) ?? throw new ArgumentException("Use a restore directory below the volume root.");
        SafePaths.ValidateName(Path.GetFileName(destination));
        string state = SafePaths.Child(parent, Path.GetFileName(destination) + StateSuffix);
        SafePaths.Separate(state, manifest);
        SafePaths.Separate(state, history);
        SafePaths.Separate(destination, manifest);
        SafePaths.Separate(destination, history);
        SafePaths.NoLinks(history);
        CompletedBackup backup = await DirectoryRestore.OpenCompleted(manifest, history, NoDirectoryVolumes, token, destination);
        string[] selection = args.Many("--select");
        CatalogPlan plan = LTEXP.Archive.Planning.RestorePlanner.Plan(backup, selection.Length == 0 ? null : selection);
        if (!plan.MissingPaths.IsEmpty)
            throw new ArgumentException("Selected paths absent from the completed manifest: " + string.Join(", ", plan.MissingPaths));

        string identityPath = SafePaths.Child(state, "job.json");
        string stagedTree = SafePaths.Child(state, "tree");
        string readyPath = SafePaths.Child(state, "ready");
        string completePath = SafePaths.Child(state, "complete");
        var identity = JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = 2,
            batchId = backup.Manifest.BatchId,
            markerSha256 = backup.MarkerSha256,
            paths = plan.Entries.Select(entry => entry.Path).ToArray(),
        });

        if (!Directory.Exists(state)) EnsureEmpty(destination);
        using var guard = Media.Lock(state, "lock");
        if (!File.Exists(identityPath))
        {
            EnsureEmpty(destination);
            if (Directory.EnumerateFileSystemEntries(state).Any(path => Path.GetFileName(path) != "lock"))
                throw new IOException($"The recovery state directory already contains unrelated files: '{state}'.");
            if (OperatingSystem.IsWindows()) File.SetAttributes(state, File.GetAttributes(state) | FileAttributes.Hidden);
        }
        Media.Atomic(identityPath, identity);

        if (File.Exists(completePath))
        {
            RequireTreeIdentity(destination, ReadTreeIdentity(readyPath));
            await Report("complete", null, [], 0, 0, 0);
            return;
        }
        if (File.Exists(readyPath))
        {
            PublishTree(stagedTree, destination, readyPath, completePath);
            await Report("complete", null, [], 0, 0, 0);
            return;
        }
        EnsureEmpty(destination);
        ValidateTargets(plan, stagedTree);
        var payloads = BuildPayloads(plan, stagedTree);
        var checkpoints = new Dictionary<Guid, Checkpoint>();
        var pending = new List<Guid>();
        foreach (RestoreVolume group in plan.Volumes)
        {
            Checkpoint checkpoint = ReadCheckpoint(state, group.VolumeId);
            checkpoints.Add(group.VolumeId, checkpoint);
            if (!checkpoint.Closed || payloads[group.VolumeId].Any(item => !IsProven(item, checkpoint))) pending.Add(group.VolumeId);
        }

        Guid? insertedVolume = null;
        int restoredStreamCount = 0;
        UInt128 mainBytesWritten = 0;
        UInt128 alternateBytesWritten = 0;
        if (pending.Count != 0)
        {
            token.ThrowIfCancellationRequested();
            TapeJob.ITapeSession session = await openSession(device, token);
            Exception? operationError = null;
            Checkpoint? verified = null;
            try
            {
                if (session.Version != session.Index.Version)
                    throw new InvalidDataException("Helper session and index volume identity differ.");
                insertedVolume = session.Version.VolumeUuid;
                if (pending.Contains(insertedVolume.Value))
                {
                    VolumeSeal? seal = backup.Marker.VolumeSeals.SingleOrDefault(seal => seal.VolumeId == insertedVolume.Value);
                    if (seal is not null && session.Version.Generation < seal.IndexGeneration)
                        throw new InvalidDataException($"Volume {insertedVolume} has an index older than the committed volume seal.");
                    Payload[] required = payloads[insertedVolume.Value];
                    Checkpoint prior = checkpoints[insertedVolume.Value];
                    var missing = new List<Payload>();
                    foreach (Payload item in required)
                    {
                        if (IsProven(item, prior) || await VerifyHashAsync(item, token)) continue;
                        missing.Add(item);
                    }
                    if (missing.Count != 0)
                    {
                        var reads = missing.Select(item => new RestoreRequest(item.Id,
                            item.Read.Stream.Location.TapePath, item.Read.Stream.Location.DataOffset,
                            item.Read.Stream.Length, item.Read.Stream.Sha256));
                        var ordered = PhysicalPlanner.Build(session.Index, reads);
                        (mainBytesWritten, alternateBytesWritten) = await WriteDirectAsync(ordered, session, missing, token);
                    }
                    restoredStreamCount = missing.Count;
                    var stamps = new Dictionary<string, FileStamp>(StringComparer.Ordinal);
                    foreach (Payload item in required)
                    {
                        FileStamp? stamp = Inspect(item);
                        if (stamp is null) throw new IOException($"Could not read the staged stream identity for '{item.Read.Path}'.");
                        stamps.Add(item.Id, stamp);
                    }
                    verified = new Checkpoint(false, stamps);
                    WriteCheckpoint(state, insertedVolume.Value, verified);
                }
            }
            catch (Exception error)
            {
                operationError = error;
                throw;
            }
            finally
            {
                try { await session.DisposeAsync(); }
                catch (Exception closeError) when (operationError is not null)
                {
                    operationError.Data["TapeSessionCloseError"] = closeError;
                    Console.Error.WriteLine($"Tape session cleanup failed ({closeError.Message}).");
                }
            }
            if (verified is not null && insertedVolume is Guid volume)
            {
                WriteCheckpoint(state, volume, verified with { Closed = true });
                pending.Remove(volume);
            }
        }
        if (pending.Count != 0)
        {
            await Report("awaiting-volume", insertedVolume, pending, restoredStreamCount, mainBytesWritten, alternateBytesWritten);
            return;
        }

        token.ThrowIfCancellationRequested();
        await DirectoryRestore.FinalizeRecoveredTree(backup, plan, stagedTree, token);
        Media.Atomic(readyPath, JsonSerializer.SerializeToUtf8Bytes(IdentifyDirectory(stagedTree)));
        PublishTree(stagedTree, destination, readyPath, completePath);
        await Report("complete", insertedVolume, [], restoredStreamCount, mainBytesWritten, alternateBytesWritten);

        Task Report(string status, Guid? volume, IReadOnlyList<Guid> remaining, int streams, UInt128 mainBytes, UInt128 alternateBytes) =>
            output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                status,
                batchId = backup.Manifest.BatchId,
                insertedVolumeUuid = volume,
                pendingVolumeUuids = remaining,
                restoredStreams = streams,
                mainPayloadBytesWritten = mainBytes.ToString(CultureInfo.InvariantCulture),
                alternatePayloadBytesWritten = alternateBytes.ToString(CultureInfo.InvariantCulture),
            }));
    }

    private static void ValidateTargets(CatalogPlan plan, string tree)
    {
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ManifestEntry entry in plan.Entries)
        {
            // Finalization may already have created a planned link before a cancelled metadata pass.
            foreach (string part in entry.Path.Split('/', StringSplitOptions.RemoveEmptyEntries)) SafePaths.ValidateName(part);
            if (!aliases.Add(Path.Join(tree, entry.Path.Replace('/', Path.DirectorySeparatorChar))))
                throw new IOException($"Names collide on this target: '{entry.Path}'.");
            if (entry.Version is { } version)
            {
                var streams = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (ArchivedStream stream in version.Streams)
                {
                    if (stream.Name != "") SafePaths.ValidateName(stream.Name);
                    if (!streams.Add(stream.Name)) throw new IOException($"Stream names collide: '{entry.Path}'.");
                }
            }
        }
    }

    private static Dictionary<Guid, Payload[]> BuildPayloads(CatalogPlan plan, string tree)
    {
        int next = 0;
        return plan.Volumes.ToDictionary(group => group.VolumeId, group => group.Reads.Select(read =>
        {
            string file = SafePaths.Child(tree, read.Path);
            string id = (next++).ToString(CultureInfo.InvariantCulture);
            return new Payload(id, file, read);
        }).ToArray());
    }

    private static string CheckpointPath(string state, Guid volume) => SafePaths.Child(state, "volume-" + volume.ToString("N"));

    private static Checkpoint ReadCheckpoint(string state, Guid volume)
    {
        string path = CheckpointPath(state, volume);
        return File.Exists(path) ? JsonSerializer.Deserialize<Checkpoint>(File.ReadAllBytes(path)) ??
            throw new InvalidDataException($"Invalid recovery checkpoint for '{volume}'.") : new(false, new());
    }

    private static void WriteCheckpoint(string state, Guid volume, Checkpoint checkpoint)
    {
        string path = CheckpointPath(state, volume);
        string temporary = SafePaths.Child(state, $"checkpoint-{Guid.NewGuid():N}.tmp");
        try
        {
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(checkpoint);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static bool IsProven(Payload payload, Checkpoint checkpoint) =>
        checkpoint.Streams.TryGetValue(payload.Id, out FileStamp? stamp) && stamp is not null && stamp == Inspect(payload);

    private static FileStamp? Inspect(Payload payload)
    {
        SafePaths.NoLinks(payload.BasePath);
        try
        {
            using SafeFileHandle handle = File.OpenHandle(payload.StreamPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (RandomAccess.GetLength(handle) != payload.Read.Stream.Length) return null;
            if (!GetBasicInfo(handle, 0, out BasicInfo basic, (uint)Marshal.SizeOf<BasicInfo>()) ||
                !GetFileIdentity(handle, 18, out FileIdentity identity, (uint)Marshal.SizeOf<FileIdentity>()))
                throw new IOException($"Could not inspect the staged stream identity for '{payload.Read.Path}'.");
            if ((basic.Attributes & (uint)FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Staged stream is a reparse point for '{payload.Read.Path}'.");
            return new FileStamp(identity.Volume, identity.IdLow, identity.IdHigh, basic.Changed, basic.Written, basic.Created);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static async Task<bool> VerifyHashAsync(Payload payload, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        SafePaths.NoLinks(payload.BasePath);
        try
        {
            await using var stream = new FileStream(payload.StreamPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != payload.Read.Stream.Length) return false;
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).Equals(payload.Read.Stream.Sha256,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static async Task<(UInt128 Main, UInt128 Alternate)> WriteDirectAsync(PhysicalPlan plan,
        TapeJob.ITapeSession session, List<Payload> outputs, CancellationToken token)
    {
        // The plan keeps output order identical to the requests. A named stream shares its base file.
        foreach (Payload output in outputs)
        {
            token.ThrowIfCancellationRequested();
            SafePaths.NoLinks(output.BasePath);
            Directory.CreateDirectory(Path.GetDirectoryName(output.BasePath)!);
            if (!File.Exists(output.BasePath))
            {
                using var reservation = File.OpenHandle(output.BasePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            using var handle = File.OpenHandle(output.StreamPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            RandomAccess.SetLength(handle, 0);
        }

        UInt128 main = 0, alternate = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        SafeFileHandle? destination = null;
        int currentOutput = -1;
        try
        {
            var active = new List<RestoreSlice>();
            foreach (LTEXP.Restore.RestoreRead read in plan.Reads)
            {
                int next = 0;
                for (long position = read.SourceOffset, end = position + read.Length; position < end;)
                {
                    token.ThrowIfCancellationRequested();
                    int wanted = (int)Math.Min(BufferSize, end - position);
                    int count = await session.ReadAsync(read.LtfsPath, position, buffer.AsMemory(0, wanted), token);
                    if (count == 0) throw new EndOfStreamException($"Unexpected EOF at offset {position} in '{read.LtfsPath}'.");
                    if (count < 0 || count > wanted) throw new InvalidDataException("Tape helper returned an invalid byte count.");
                    long chunkEnd = position + count;
                    while (next < read.Slices.Count && read.Slices[next].SourceOffset < chunkEnd) active.Add(read.Slices[next++]);
                    int retained = 0;
                    for (int index = 0; index < active.Count; index++)
                    {
                        RestoreSlice slice = active[index];
                        long start = Math.Max(position, slice.SourceOffset);
                        long sliceEnd = slice.SourceOffset + slice.Length;
                        long stop = Math.Min(chunkEnd, sliceEnd);
                        await Write(slice.OutputIndex, slice.OutputOffset + (start - slice.SourceOffset),
                            buffer.AsMemory((int)(start - position), (int)(stop - start)));
                        if (sliceEnd > chunkEnd) active[retained++] = slice;
                    }
                    active.RemoveRange(retained, active.Count - retained);
                    position = chunkEnd;
                }
            }
            Array.Clear(buffer);
            for (int index = 0; index < outputs.Count; index++)
                foreach (RestoreHole hole in plan.Outputs[index].Holes)
                    for (long offset = hole.OutputOffset, remaining = hole.Length; remaining > 0;)
                    {
                        token.ThrowIfCancellationRequested();
                        int count = (int)Math.Min(BufferSize, remaining);
                        await Write(index, offset, buffer.AsMemory(0, count));
                        offset += count;
                        remaining -= count;
                    }
            destination?.Dispose();
            destination = null;
            foreach (Payload output in outputs)
            {
                token.ThrowIfCancellationRequested();
                using (SafeFileHandle handle = File.OpenHandle(output.StreamPath, FileMode.Open, FileAccess.Write, FileShare.Read))
                    RandomAccess.FlushToDisk(handle);
                if (!await VerifyHashAsync(output, token))
                    throw new InvalidDataException($"SHA-256 mismatch or wrong staged length for '{output.Read.Path}' stream '{output.Read.Stream.Name}'.");
            }
            return (main, alternate);
        }
        finally
        {
            destination?.Dispose();
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }

        async ValueTask Write(int outputIndex, long offset, ReadOnlyMemory<byte> data)
        {
            Payload output = outputs[outputIndex];
            if (currentOutput != outputIndex)
            {
                destination?.Dispose();
                SafePaths.NoLinks(output.BasePath);
                destination = File.OpenHandle(output.StreamPath, FileMode.Open, FileAccess.Write, FileShare.None,
                    FileOptions.Asynchronous | FileOptions.RandomAccess);
                currentOutput = outputIndex;
            }
            await RandomAccess.WriteAsync(destination!, data, offset, token);
            if (output.Read.Stream.Name.Length == 0) main += (uint)data.Length;
            else alternate += (uint)data.Length;
        }
    }

    private static void EnsureEmpty(string destination)
    {
        SafePaths.NoLinks(destination);
        if (File.Exists(destination)) throw new IOException($"Choose an empty tape recovery destination: '{destination}'.");
        if (!Directory.Exists(destination)) return;
        if (Directory.EnumerateFileSystemEntries(destination).Any())
            throw new IOException($"Choose an empty tape recovery destination: '{destination}'.");
        CheckDestinationStreams(destination);
    }

    private static void CheckDestinationStreams(string directory)
    {
        IntPtr search = FindFirstStream(directory, 0, out StreamInfo stream, 0);
        if (search == new IntPtr(-1))
        {
            int error = Marshal.GetLastWin32Error();
            if (error is 38 or 1 or 50) return;
            throw new IOException($"Could not inspect destination directory streams (Windows error {error}): '{directory}'.");
        }
        try
        {
            do
            {
                if (stream.Name != "::$DATA")
                    throw new IOException($"The restore directory already has a named stream: '{directory}'.");
            }
            while (FindNextStream(search, out stream));
            if (Marshal.GetLastWin32Error() != 38)
                throw new IOException($"Could not inspect destination directory streams: '{directory}'.");
        }
        finally { FindClose(search); }
    }

    private static void PublishTree(string tree, string destination, string readyPath, string completePath)
    {
        SafePaths.NoLinks(tree);
        SafePaths.NoLinks(destination);
        DirectoryStamp expected = ReadTreeIdentity(readyPath);
        if (Directory.Exists(tree))
        {
            RequireTreeIdentity(tree, expected);
            EnsureEmpty(destination);
            if (Directory.Exists(destination)) Directory.Delete(destination);
            Directory.Move(tree, destination);
        }
        RequireTreeIdentity(destination, expected);
        Media.Atomic(completePath, []);
    }

    private static DirectoryStamp ReadTreeIdentity(string readyPath) =>
        JsonSerializer.Deserialize<DirectoryStamp>(File.ReadAllBytes(readyPath)) ??
        throw new InvalidDataException("Invalid prepared recovery directory identity.");

    private static void RequireTreeIdentity(string directory, DirectoryStamp expected)
    {
        if (!Directory.Exists(directory) || IdentifyDirectory(directory) != expected)
            throw new IOException($"The prepared recovery directory is missing or has changed: '{directory}'.");
    }

    private static DirectoryStamp IdentifyDirectory(string directory)
    {
        SafePaths.NoLinks(directory);
        const uint readAttributes = 0x80, shareAll = 7, openExisting = 3, openDirectoryOrLink = 0x02200000;
        using SafeFileHandle handle = OpenDirectory(directory, readAttributes, shareAll, IntPtr.Zero, openExisting,
            openDirectoryOrLink, IntPtr.Zero);
        if (handle.IsInvalid ||
            !GetFileIdentity(handle, 18, out FileIdentity identity, (uint)Marshal.SizeOf<FileIdentity>()))
            throw new IOException($"Could not read the recovery directory identity for '{directory}'.");
        return new DirectoryStamp(identity.Volume, identity.IdLow, identity.IdHigh);
    }

    private sealed record DirectoryStamp(ulong Volume, ulong IdLow, ulong IdHigh);

    private sealed record Payload(string Id, string BasePath, CatalogRead Read)
    {
        internal string StreamPath => Read.Stream.Name.Length == 0 ? BasePath : BasePath + ":" + Read.Stream.Name + ":$DATA";
    }

    private sealed record Checkpoint(bool Closed, Dictionary<string, FileStamp> Streams);
    private sealed record FileStamp(ulong Volume, ulong IdLow, ulong IdHigh, long Changed, long Written, long Created);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdentity { internal ulong Volume, IdLow, IdHigh; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo { internal long Created, Accessed, Written, Changed; internal uint Attributes; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StreamInfo
    {
        internal long Length;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] internal string Name;
    }

    [DllImport("kernel32.dll", EntryPoint = "FindFirstStreamW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstStream(string path, int level, out StreamInfo data, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "FindNextStreamW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextStream(IntPtr handle, out StreamInfo data);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr handle);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenDirectory(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileIdentity(SafeFileHandle handle, int informationClass, out FileIdentity info, uint bytes);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetBasicInfo(SafeFileHandle handle, int informationClass, out BasicInfo info, uint bytes);
}


