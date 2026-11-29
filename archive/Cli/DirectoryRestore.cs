using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LTEXP.Archive.Planning;
using LTEXP.Archive.Writing;
using Microsoft.Win32.SafeHandles;
using ScannerEntry = LTEXP.Archive.Sources.SourceEntry;

namespace LTEXP.Cli;

internal static class DirectoryRestore
{
    private const string LinkPrefix = "ltexp-reparse-v1:";
    private const uint SymlinkTag = 0xA000000C, JunctionTag = 0xA0000003;

    // The v1 manifest has a single link field. This envelope retains the exact NTFS buffer and link type.
    internal static string EncodeLinkTarget(ScannerEntry entry)
    {
        var reparse = entry.ReparsePoint ?? throw new ArgumentException("Expected a reparse entry.", nameof(entry));
        string type = (entry.Attributes & FileAttributes.Directory) != 0 ? "d:" : "f:";
        return LinkPrefix + type + reparse.RawDataBase64;
    }

    public static async Task Run(Arguments args, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Directory restore requires Windows.");
        string manifestPath = Normalize(args.Required("--manifest"));
        string destination = Normalize(args.Required("--destination"));
        SafePaths.NoLinks(destination);
        var volumes = new Dictionary<Guid, (string Root, DirectoryArchiveVolume Media)>();
        var roots = new List<string>();
        foreach (string option in args.Many("--volume-dir"))
        {
            token.ThrowIfCancellationRequested();
            string root = Normalize(option);
            SafePaths.Separate(root, destination);
            foreach (string other in roots) SafePaths.Separate(root, other);
            roots.Add(root);
            var media = Media.Open(root, false);
            if (!volumes.TryAdd(media.VolumeId, (root, media)))
                throw new IOException($"Volume {media.VolumeId} was supplied more than once.");
        }

        var completed = await OpenCompleted(manifestPath, args.Optional("--history"),
            volumes.ToDictionary(pair => pair.Key, pair => pair.Value.Root), token, destination);
        string[] selected = args.Many("--select");
        var plan = RestorePlanner.Plan(completed, selected.Length == 0 ? null : selected, volumes.Keys);
        await RestoreCore(completed, plan, destination, async (read, ct) =>
        {
            var range = read.Stream.Location;
            var input = await volumes[range.VolumeId].Media.OpenReadAsync(range.TapePath, ct);
            try
            {
                if (range.DataOffset > input.Length || range.Length > input.Length - range.DataOffset)
                    throw new EndOfStreamException($"Truncated archive range for {read.Path} [{read.Stream.Name}].");
                input.Position = range.DataOffset;
                return input;
            }
            catch { await input.DisposeAsync(); throw; }
        }, exactPayloads: false, token);
    }

    // Each callback supplies one standalone stream at its start. The restore owns and disposes it.
    internal static Task RestoreFromPayloads(CompletedBackup backup, RestorePlan plan, string destination,
        Func<RestoreRead, CancellationToken, ValueTask<Stream>> openPayload, CancellationToken token) =>
        RestoreCore(backup, plan, destination, openPayload, exactPayloads: true, token);

    // Recovery has already written and checkpointed the streams at their final paths inside stagedTree.
    internal static Task FinalizeRecoveredTree(CompletedBackup backup, RestorePlan plan, string stagedTree,
        CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Directory restore requires Windows.");
        token.ThrowIfCancellationRequested();
        if (!plan.MissingPaths.IsEmpty || !plan.MissingVolumes.IsEmpty)
            throw new InvalidDataException("The recovery plan has unresolved paths or volumes.");
        string root = Normalize(stagedTree);
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var expectedPaths = new HashSet<string>(StringComparer.Ordinal);
        var links = new Dictionary<string, (LinkData Link, FileTimes Times)>(StringComparer.Ordinal);
        foreach (var entry in plan.Entries)
        {
            token.ThrowIfCancellationRequested();
            foreach (string component in entry.Path.Length == 0 ? Array.Empty<string>() : entry.Path.Split('/'))
                SafePaths.ValidateName(component);
            // A previously finalized link can be present when this pass is retried.
            string target = entry.Path == "" ? root : Path.Join(root, entry.Path.Replace('/', Path.DirectorySeparatorChar));
            if (!aliases.Add(target)) throw new IOException($"Names collide on this target: {entry.Path}");
            targets.Add(entry.Path, target);
            if (entry.Kind != EntryKind.Skipped) expectedPaths.Add(target);
            if (entry.Kind is EntryKind.SymbolicLink or EntryKind.Junction)
            {
                var link = DecodeLink(entry, root, backup.Manifest.Entries);
                if (link is null)
                    throw new IOException($"Unavailable reparse point {entry.Path}: the older manifest does not identify the symbolic link type.");
                links.Add(entry.Path, (link, entry.Times!));
            }
        }

        using var rootPins = new DirectoryPins();
        var directories = new Dictionary<string, ObjectId>(StringComparer.Ordinal) { [root] = PinDirectoryPath(root, rootPins) };
        foreach (var entry in plan.DirectoryCreationOrder)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Path == "") continue;
            string target = targets[entry.Path];
            using var parents = PinParent(target, root, directories);
            using var leaf = new DirectoryPins();
            directories.Add(target, PinOrCreateDirectory(target, leaf));
        }

        // Validate the staged namespace and all file objects before changing their timestamps.
        var files = new Dictionary<string, ObjectId>(StringComparer.Ordinal);
        foreach (var entry in plan.Entries)
        {
            token.ThrowIfCancellationRequested();
            string target = targets[entry.Path];
            using var parents = entry.Path == "" ? null : PinParent(target, root, directories);
            if (entry.Kind == EntryKind.Directory)
            {
                using var leaf = new DirectoryPins();
                if (leaf.Add(target) != directories[target])
                    throw new IOException($"Recovery directory was replaced: {entry.Path}");
                RejectExistingDirectoryStreams(target);
                foreach (string child in Directory.EnumerateFileSystemEntries(target))
                {
                    token.ThrowIfCancellationRequested();
                    if (!expectedPaths.Contains(child)) throw new IOException($"Unexpected entry in recovered tree: {child}");
                }
            }
            else if (entry.Kind == EntryKind.File)
            {
                using var handle = OpenObject(target, access: 0x80, share: 1);
                VerifyRecoveredFile(handle, target);
                files.Add(target, ReadIdentity(handle, target));
            }
        }

        // Process links first so unavailable privileges leave file checkpoints intact.
        foreach (var (path, (link, times)) in links)
        {
            token.ThrowIfCancellationRequested();
            string target = targets[path];
            using var parents = PinParent(target, root, directories);
            try
            {
                if (!FinalizeExistingLink(target, link, times)) RestoreLink(target, link, times);
            }
            catch (Win32Exception error) when (error.NativeErrorCode is 1314 or 50 or 1)
            {
                throw new IOException($"Unavailable reparse point {path}: {error.Message} (Win32 {error.NativeErrorCode}).", error);
            }
        }
        foreach (var entry in plan.Entries.Where(entry => entry.Kind == EntryKind.File))
        {
            token.ThrowIfCancellationRequested();
            string target = targets[entry.Path];
            using var parents = PinParent(target, root, directories);
            using var handle = OpenObject(target, access: 0x180, share: 1);
            VerifyRecoveredFile(handle, target);
            VerifyIdentity(handle, target, files[target], expectReparse: false);
            ApplyTimes(handle, target, entry.Times!);
        }
        foreach (var entry in plan.DirectoryTimeOrder)
        {
            token.ThrowIfCancellationRequested();
            string target = targets[entry.Path];
            using var parents = entry.Path == "" ? null : PinParent(target, root, directories);
            ApplyTimes(target, entry.Times!, expectReparse: false, directories[target]);
        }
        foreach (var entry in plan.Entries.Where(entry => entry.Kind == EntryKind.Skipped))
            Console.Error.WriteLine($"Skipped {entry.Path}: {entry.SkipReason}");
        return Task.CompletedTask;
    }

    private static bool FinalizeExistingLink(string path, LinkData link, FileTimes times)
    {
        SafeFileHandle handle;
        try { handle = OpenObject(path, access: 0x180, share: 1); }
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3) { return false; }
        using (handle)
        {
            var attributes = (FileAttributes)ReadBasicInfo(handle, path).Attributes;
            if ((attributes & FileAttributes.ReparsePoint) == 0 ||
                ((attributes & FileAttributes.Directory) != 0) != link.Directory)
                throw new IOException($"Unexpected existing object at recovered link path: {path}");
            byte[] actual = ReadReparseBuffer(handle, path);
            if (link.Buffer is { } expected)
            {
                if (!actual.AsSpan().SequenceEqual(expected))
                    throw new IOException($"Existing reparse point differs from the recovered link: {path}");
            }
            else if (actual.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian(actual) != SymlinkTag ||
                ReadLinkName(actual, 20, 8, path) != link.Win32Target)
                throw new IOException($"Existing symbolic link differs from the recovered link: {path}");
            ApplyTimes(handle, path, times);
            return true;
        }
    }

    private static void VerifyRecoveredFile(SafeFileHandle handle, string path)
    {
        var attributes = (FileAttributes)ReadBasicInfo(handle, path).Attributes;
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException($"Expected an ordinary recovered file: {path}");
        if (!GetFileInformationByHandleEx(handle, 1, out StandardInfo standard, (uint)Marshal.SizeOf<StandardInfo>()))
            throw WindowsError("Read recovered file link count", path);
        if (standard.Links != 1 || standard.DeletePending != 0)
            throw new IOException($"Recovered file is linked elsewhere or pending deletion: {path}");
    }

    private static async Task RestoreCore(CompletedBackup completed, RestorePlan plan, string destination,
        Func<RestoreRead, CancellationToken, ValueTask<Stream>> openPayload, bool exactPayloads, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Directory restore requires Windows.");
        token.ThrowIfCancellationRequested();
        destination = Normalize(destination);
        SafePaths.NoLinks(destination);
        if (!plan.MissingPaths.IsEmpty)
            throw new ArgumentException("Selected paths absent from the completed manifest: " + string.Join(", ", plan.MissingPaths));
        if (!plan.MissingVolumes.IsEmpty)
            throw new IOException($"Required volumes: {string.Join(", ", plan.MissingVolumes)}. Affected paths: {string.Join(", ", plan.UnavailableFiles)}");

        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        var entries = plan.Entries.ToDictionary(entry => entry.Path, StringComparer.Ordinal);
        var links = new Dictionary<string, LinkData>(StringComparer.Ordinal);
        var unavailableLinks = new List<string>();
        foreach (var entry in plan.Entries)
        {
            token.ThrowIfCancellationRequested();
            string target = SafePaths.Child(destination, entry.Path);
            if (!aliases.Add(target)) throw new IOException($"Names collide on this target: {entry.Path}");
            targets.Add(entry.Path, target);
            if (entry.Kind == EntryKind.Directory && entry.Version is not null)
                throw new InvalidDataException($"Directory data streams are unsupported by manifest v1: {entry.Path}");
            if (entry.Version is { } version)
            {
                var streamNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var stream in version.Streams)
                {
                    if (stream.Name != "") SafePaths.ValidateName(stream.Name);
                    if (!streamNames.Add(stream.Name)) throw new IOException($"Stream names collide: {entry.Path}");
                }
            }
            if (entry.Kind is EntryKind.SymbolicLink or EntryKind.Junction)
            {
                var link = DecodeLink(entry, destination, completed.Manifest.Entries);
                if (link is null) ReportUnavailable(entry.Path, "the older manifest does not identify the symbolic link as a file or directory");
                else links.Add(entry.Path, link);
            }
        }

        using var destinationPins = new DirectoryPins();
        ObjectId rootIdentity = PrepareDestination(destination, destinationPins);
        if (plan.Entries.Any(entry => entry.Version?.Streams.Any(stream => stream.Name != "") == true))
            RequireNamedStreams(destination);
        var createdDirectories = new Dictionary<string, ObjectId>(StringComparer.Ordinal) { [destination] = rootIdentity };
        foreach (var directory in plan.DirectoryCreationOrder)
        {
            if (directory.Path == "") continue;
            token.ThrowIfCancellationRequested();
            string target = targets[directory.Path];
            using var parentPins = PinParent(target, destination, createdDirectories);
            CreateDirectory(target);
            using var directoryPin = new DirectoryPins();
            createdDirectories.Add(target, directoryPin.Add(target));
        }

        int restoredFiles = await RestoreFiles(plan, openPayload, exactPayloads, targets, entries, destination, createdDirectories, token);
        int restoredLinks = 0;
        foreach (var entry in plan.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Kind == EntryKind.Skipped) Console.Error.WriteLine($"Skipped {entry.Path}: {entry.SkipReason}");
            if (!links.TryGetValue(entry.Path, out var link)) continue;
            string target = targets[entry.Path];
            using var parentPins = PinParent(target, destination, createdDirectories);
            try
            {
                RestoreLink(target, link, entry.Times!);
                restoredLinks++;
            }
            catch (Win32Exception error) when (error.NativeErrorCode is 1314 or 50 or 1)
            {
                ReportUnavailable(entry.Path, $"Windows could not create this reparse point ({error.Message}, Win32 {error.NativeErrorCode})");
            }
        }
        foreach (var directory in plan.DirectoryTimeOrder)
        {
            token.ThrowIfCancellationRequested();
            string target = targets[directory.Path];
            using var parentPins = directory.Path == "" ? null : PinParent(target, destination, createdDirectories);
            ApplyTimes(target, directory.Times!, expectReparse: false, createdDirectories[target]);
        }
        if (!exactPayloads) Console.WriteLine($"Restored {restoredFiles} files and {restoredLinks} links from {plan.Volumes.Length} volume(s). " +
            $"Skipped {plan.Entries.Count(entry => entry.Kind == EntryKind.Skipped) + unavailableLinks.Count}.");
        if (unavailableLinks.Count != 0) throw new IOException("Partial restore. Reparse points unavailable: " + string.Join(", ", unavailableLinks));

        void ReportUnavailable(string path, string reason)
        {
            unavailableLinks.Add(path);
            Console.Error.WriteLine($"Unavailable reparse point {path}: {reason}.");
        }
    }

    internal static async Task<CompletedBackup> OpenCompleted(string manifestPath, string? history,
        IReadOnlyDictionary<Guid, string> volumeRoots, CancellationToken token, string? destination = null)
    {
        manifestPath = Normalize(manifestPath);
        SafePaths.NoLinks(manifestPath);
        if (destination is not null) SafePaths.Separate(manifestPath, destination);
        byte[] bytes = await File.ReadAllBytesAsync(manifestPath, token);
        if (manifestPath.EndsWith(".ltexp-record", StringComparison.OrdinalIgnoreCase))
            return OpenCatalog(bytes);

        var manifest = ManifestCodec.DecodeBackup(bytes);
        CatalogRecord record;
        if (history is not null)
        {
            string catalog = Normalize(history);
            if (destination is not null) SafePaths.Separate(catalog, destination);
            string receiptPath = SafePaths.Child(catalog, manifest.BatchId.ToString("N") + ".ltexp-record");
            record = ReadCatalog(await File.ReadAllBytesAsync(receiptPath, token));
        }
        else if (volumeRoots.TryGetValue(manifest.CompletionVolumeId, out string? completionRoot))
        {
            record = CatalogRecord.ReadDirectory(Normalize(completionRoot), manifest.BatchId);
        }
        else
        {
            throw new IOException($"Completion evidence for batch {manifest.BatchId} is required. Supply a cached .ltexp-record or completion volume {manifest.CompletionVolumeId}.");
        }
        if (!bytes.AsSpan().SequenceEqual(record.Manifest))
            throw new InvalidDataException("The supplied manifest differs from the completed manifest in the receipt.");
        return OpenReceipt(record);
    }

    private static CatalogRecord ReadCatalog(byte[] bytes) => JsonSerializer.Deserialize<CatalogRecord>(bytes)
        ?? throw new InvalidDataException("Missing catalog receipt.");

    private static CompletedBackup OpenCatalog(byte[] bytes) => OpenReceipt(ReadCatalog(bytes));

    private static CompletedBackup OpenReceipt(CatalogRecord record)
    {
        if (record is not { Manifest: not null, Marker: not null, VolumeManifest: not null, Index: not null })
            throw new InvalidDataException("Incomplete catalog receipt.");
        var backup = CompletedBackup.OpenFromIndex(record.Manifest, record.Marker, record.Index);
        var volume = backup.VerifyVolumeManifest(record.VolumeManifest);
        var indexed = record.Index.Objects.Single(item => item.TapePath == ManifestCodec.VolumePath(backup.Manifest.BatchId));
        if (volume.VolumeId != backup.Marker.VolumeId || indexed.Length != record.VolumeManifest.LongLength ||
            indexed.Sha256 != ManifestCodec.Sha256(record.VolumeManifest))
            throw new InvalidDataException("The indexed volume manifest does not match the receipt's completion volume.");
        return backup;
    }

    private static async Task<int> RestoreFiles(RestorePlan plan,
        Func<RestoreRead, CancellationToken, ValueTask<Stream>> openPayload, bool exactPayloads,
        IReadOnlyDictionary<string, string> targets,
        IReadOnlyDictionary<string, ManifestEntry> entries, string destination, IReadOnlyDictionary<string, ObjectId> createdDirectories,
        CancellationToken token)
    {
        var staged = new Dictionary<string, StagedFile>(StringComparer.Ordinal);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        int published = 0;
        try
        {
            foreach (var volume in plan.Volumes)
            foreach (var read in volume.Reads)
            {
                token.ThrowIfCancellationRequested();
                string final = targets[read.Path];
                using var parentPins = PinParent(final, destination, createdDirectories);
                if (!staged.TryGetValue(read.Path, out var file))
                {
                    string temp = TemporarySibling(final);
                    using var reservation = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    file = new(temp, entries[read.Path].Version!.Streams.Length, ReadIdentity(reservation.SafeFileHandle, temp));
                    staged.Add(read.Path, file);
                }
                var archived = read.Stream;
                var range = archived.Location;
                await using (var input = await openPayload(read, token))
                {
                    string streamPath = archived.Name == "" ? file.Path : file.Path + ":" + archived.Name + ":$DATA";
                    using var stage = OpenObject(file.Path, 0x80, share: 3);
                    VerifyIdentity(stage, file.Path, file.Identity, expectReparse: false);
                    await using var output = new FileStream(streamPath, archived.Name == "" ? FileMode.Open : FileMode.CreateNew,
                        FileAccess.Write, FileShare.None, bufferSize: 1, FileOptions.Asynchronous);
                    VerifyIdentity(output.SafeFileHandle, file.Path, file.Identity, expectReparse: false);
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    long remaining = range.Length;
                    while (remaining > 0)
                    {
                        int count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), token);
                        if (count == 0) throw new EndOfStreamException($"Truncated archive range for {read.Path} [{archived.Name}].");
                        hash.AppendData(buffer, 0, count);
                        await output.WriteAsync(buffer.AsMemory(0, count), token);
                        remaining -= count;
                    }
                    if (exactPayloads && await input.ReadAsync(buffer.AsMemory(0, 1), token) != 0)
                        throw new InvalidDataException($"Payload exceeds the archived length for {read.Path} [{archived.Name}].");
                    if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(archived.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Hash mismatch: {read.Path} [{archived.Name}]");
                    await output.FlushAsync(token);
                    output.Flush(flushToDisk: true);
                }
                if (--file.StreamsRemaining != 0) continue;
                ApplyTimes(file.Path, entries[read.Path].Times!, expectReparse: false, file.Identity);
                token.ThrowIfCancellationRequested();
                MoveNew(file.Path, final);
                staged.Remove(read.Path);
                published++;
            }
            return published;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            foreach (var pair in staged)
            {
                using var pins = PinParent(targets[pair.Key], destination, createdDirectories);
                using (var stage = OpenObject(pair.Value.Path, 0x80, share: 3))
                    VerifyIdentity(stage, pair.Value.Path, pair.Value.Identity, expectReparse: false);
                File.Delete(pair.Value.Path);
            }
        }
    }

    private sealed class StagedFile(string path, int streamsRemaining, ObjectId identity)
    {
        internal string Path { get; } = path;
        internal int StreamsRemaining { get; set; } = streamsRemaining;
        internal ObjectId Identity { get; } = identity;
    }

    private static string Normalize(string path)
    {
        path = SafePaths.Full(path);
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path[8..];
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        if (path.StartsWith(@"\\.\", StringComparison.Ordinal) || !Path.IsPathFullyQualified(path) ||
            path.AsSpan(2).Contains(':')) throw new ArgumentException($"Expected a normal drive or UNC path: {path}");
        return SafePaths.Full(path);
    }

    private static string NativePath(string path) => path.StartsWith(@"\\", StringComparison.Ordinal)
        ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    private static string TemporarySibling(string path) => Path.Join(Path.GetDirectoryName(path), $".ltexp-{Guid.NewGuid():N}.partial");

    private static ObjectId PrepareDestination(string destination, DirectoryPins pins)
    {
        ObjectId identity = PinDirectoryPath(destination, pins);
        if (Directory.EnumerateFileSystemEntries(destination).Any())
            throw new IOException("Choose an empty restore directory to preserve existing files.");
        RejectExistingDirectoryStreams(destination);
        return identity;
    }

    private static ObjectId PinDirectoryPath(string destination, DirectoryPins pins)
    {
        var components = new Stack<string>();
        for (var directory = new DirectoryInfo(destination); directory is not null; directory = directory.Parent)
            components.Push(directory.FullName);
        ObjectId identity = default;
        while (components.TryPop(out var component)) identity = PinOrCreateDirectory(component, pins);
        return identity;
    }

    private static ObjectId PinOrCreateDirectory(string path, DirectoryPins pins)
    {
        try { return pins.Add(path); }
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3)
        {
            CreateDirectory(path);
            return pins.Add(path);
        }
    }

    private static DirectoryPins PinParent(string path, string destination, IReadOnlyDictionary<string, ObjectId> createdDirectories)
    {
        var pins = new DirectoryPins();
        try
        {
            var parents = new Stack<string>();
            for (string? parent = Path.GetDirectoryName(path); parent is not null && parent != destination;
                parent = Path.GetDirectoryName(parent)) parents.Push(parent);
            while (parents.TryPop(out string? parent))
            {
                if (!createdDirectories.TryGetValue(parent, out var expected) || pins.Add(parent) != expected)
                    throw new IOException($"Restore parent changed after creation: {parent}");
            }
            return pins;
        }
        catch { pins.Dispose(); throw; }
    }

    private sealed class DirectoryPins : IDisposable
    {
        private readonly List<SafeFileHandle> handles = [];
        internal ObjectId Add(string path)
        {
            var handle = OpenObject(path, access: 0x80, share: 1);
            try
            {
                var attributes = (FileAttributes)ReadBasicInfo(handle, path).Attributes;
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new IOException($"Restore parent is a reparse point or is not a directory: {path}");
                var identity = ReadIdentity(handle, path);
                handles.Add(handle);
                return identity;
            }
            catch { handle.Dispose(); throw; }
        }
        public void Dispose()
        {
            for (int index = handles.Count - 1; index >= 0; index--) handles[index].Dispose();
        }
    }

    private static void CreateDirectory(string path)
    {
        if (!CreateDirectoryW(NativePath(path), IntPtr.Zero)) throw WindowsError("Create directory without overwrite", path);
    }

    private static void MoveNew(string temporary, string final)
    {
        if (!MoveFileExW(NativePath(temporary), NativePath(final), 0)) throw WindowsError("Publish without overwrite", final);
    }

    private static SafeFileHandle OpenObject(string path, uint access, uint share = 7)
    {
        const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        var handle = CreateFileW(NativePath(path), access, share, IntPtr.Zero, 3, backupSemantics | openReparsePoint, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = WindowsError("Open restore object without following links", path);
        handle.Dispose();
        throw error;
    }

    private static void ApplyTimes(string path, FileTimes times, bool expectReparse, ObjectId? expectedIdentity = null)
    {
        using var handle = OpenObject(path, access: 0x180, share: 3);
        VerifyIdentity(handle, path, expectedIdentity, expectReparse);
        ApplyTimes(handle, path, times);
    }

    private static void ApplyTimes(SafeFileHandle handle, string path, FileTimes times)
    {
        var update = new BasicInfo { Creation = times.Created, Access = times.Accessed, Write = times.Modified };
        if (!SetFileInformationByHandle(handle, 0, ref update, (uint)Marshal.SizeOf<BasicInfo>()))
            throw WindowsError("Set NTFS timestamps", path);
        var actual = ReadBasicInfo(handle, path);
        if (actual.Creation != times.Created || actual.Access != times.Accessed || actual.Write != times.Modified)
            throw new IOException($"The destination could not represent the archived timestamps exactly: {path}");
    }

    private static void VerifyIdentity(SafeFileHandle handle, string path, ObjectId? expectedIdentity, bool expectReparse)
    {
        var basic = ReadBasicInfo(handle, path);
        if (((basic.Attributes & (uint)FileAttributes.ReparsePoint) != 0) != expectReparse ||
            (expectedIdentity is { } expected && ReadIdentity(handle, path) != expected))
            throw new IOException($"Restore object changed after creation: {path}");
    }

    private static ObjectId ReadIdentity(SafeFileHandle handle, string path)
    {
        if (!GetFileInformationByHandleEx(handle, 18, out ObjectId id, (uint)Marshal.SizeOf<ObjectId>()))
            throw WindowsError("Read restore object identity", path);
        return id;
    }
    private static BasicInfo ReadBasicInfo(SafeFileHandle handle, string path)
    {
        if (!GetFileInformationByHandleEx(handle, 0, out BasicInfo info, (uint)Marshal.SizeOf<BasicInfo>()))
            throw WindowsError("Read object metadata", path);
        return info;
    }

    private static void RequireNamedStreams(string path)
    {
        using var handle = OpenObject(path, 0x80);
        if (!GetVolumeInformationByHandleW(handle, IntPtr.Zero, 0, out _, out _, out uint flags, IntPtr.Zero, 0))
            throw WindowsError("Query destination stream support", path);
        if ((flags & 0x40000) == 0) throw new IOException($"The destination cannot represent named data streams: {path}");
    }

    private static void RejectExistingDirectoryStreams(string path)
    {
        using var search = FindFirstStreamW(NativePath(path), 0, out var stream, 0);
        if (search.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            if (error is 38 or 1 or 50) return;
            throw WindowsError("Inspect destination directory streams", path, error);
        }
        do
        {
            if (stream.Name != "::$DATA") throw new IOException($"The restore directory already has a named stream: {path}");
        }
        while (FindNextStreamW(search, out stream));
        if (Marshal.GetLastWin32Error() != 38) throw WindowsError("Inspect destination directory streams", path);
    }

    private sealed record LinkData(bool Directory, byte[]? Buffer, string? Win32Target);

    private static LinkData? DecodeLink(ManifestEntry entry, string destination, IEnumerable<ManifestEntry> manifest)
    {
        string target = entry.LinkTarget!;
        if (target.StartsWith(LinkPrefix, StringComparison.Ordinal))
        {
            var suffix = target.AsSpan(LinkPrefix.Length);
            if (suffix.Length < 3 || suffix[0] is not ('d' or 'f') || suffix[1] != ':' || suffix.Length > 21850)
                throw new InvalidDataException($"Malformed reparse metadata for {entry.Path}");
            bool directory = suffix[0] == 'd';
            byte[] data;
            try { data = Convert.FromBase64String(suffix[2..].ToString()); }
            catch (FormatException error) { throw new InvalidDataException($"Malformed reparse metadata for {entry.Path}", error); }
            bool junction = entry.Kind == EntryKind.Junction;
            int pathStart = junction ? 16 : 20;
            if (data.Length < pathStart || data.Length > 16 * 1024 ||
                BinaryPrimitives.ReadUInt32LittleEndian(data) != (junction ? JunctionTag : SymlinkTag) ||
                BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4)) != data.Length - 8 || (junction && !directory))
                throw new InvalidDataException($"Malformed reparse buffer for {entry.Path}");
            string substitute = ReadLinkName(data, pathStart, 8, entry.Path);
            string display = ReadLinkName(data, pathStart, 12, entry.Path);
            if (substitute.Length == 0) throw new InvalidDataException($"Missing reparse target for {entry.Path}");
            uint flags = junction ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(16));
            if (flags > 1) throw new InvalidDataException($"Unsupported symbolic link flags for {entry.Path}");
            string? win32Target = junction ? null : flags == 1 ? substitute : Win32LinkTarget(substitute) ??
                (Path.IsPathFullyQualified(display) && !display.StartsWith(@"\??\", StringComparison.Ordinal) ? display : null);
            return new(directory, data, win32Target);
        }
        if (entry.Kind == EntryKind.Junction)
        {
            string? win32Target = Win32LinkTarget(target) ?? target;
            if (win32Target.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
                return new(true, JunctionBuffer(@"\??\" + win32Target[4..], win32Target), null);
            if (win32Target.Length < 3 || !char.IsAsciiLetter(win32Target[0]) || win32Target[1] != ':' || win32Target[2] != '\\')
                throw new InvalidDataException($"Legacy junction target is not an absolute local path: {entry.Path}");
            return new(true, JunctionBuffer(@"\??\" + win32Target, win32Target), null);
        }

        // Legacy manifests omitted the symbolic link type. A relative link to an identifiable archive entry supplies it.
        if (Path.IsPathRooted(target)) return null;
        string parent = Path.GetDirectoryName(Path.Join(destination, entry.Path.Replace('/', Path.DirectorySeparatorChar)))!;
        string resolved;
        try { resolved = Path.GetFullPath(target, parent); }
        catch (ArgumentException) { return null; }
        if (!SafePaths.Contains(destination, resolved)) return null;
        string relative = Path.GetRelativePath(destination, resolved).Replace('\\', '/');
        if (relative == ".") relative = "";
        var matches = manifest.Where(item => string.Equals(item.Path, relative, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length != 1) return null;
        return matches[0].Kind switch
        {
            EntryKind.Directory or EntryKind.Junction => new(true, null, target),
            EntryKind.File => new(false, null, target),
            _ => null
        };
    }

    private static string ReadLinkName(byte[] data, int pathStart, int field, string path)
    {
        int offset = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(field));
        int length = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(field + 2));
        if ((offset & 1) != 0 || (length & 1) != 0 || offset + length > data.Length - pathStart)
            throw new InvalidDataException($"Malformed reparse target range for {path}");
        string result = new(MemoryMarshal.Cast<byte, char>(data.AsSpan(pathStart + offset, length)));
        if (result.Contains('\0')) throw new InvalidDataException($"Embedded NUL in reparse target for {path}");
        return result;
    }

    private static string? Win32LinkTarget(string target)
    {
        if (target.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + target[8..];
        if (target.StartsWith(@"\??\Volume{", StringComparison.OrdinalIgnoreCase)) return @"\\?\" + target[4..];
        if (target.StartsWith(@"\??\", StringComparison.Ordinal) && target.Length >= 7 &&
            char.IsAsciiLetter(target[4]) && target[5] == ':' && target[6] == '\\') return target[4..];
        return null;
    }

    private static byte[] JunctionBuffer(string substitute, string display)
    {
        byte[] first = Encoding.Unicode.GetBytes(substitute), second = Encoding.Unicode.GetBytes(display);
        if ((long)first.Length + second.Length + 20 > 16 * 1024) throw new InvalidDataException("Junction target too large.");
        byte[] data = new byte[20 + first.Length + second.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(data, JunctionTag);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), (ushort)(data.Length - 8));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), (ushort)first.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), (ushort)(first.Length + 2));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), (ushort)second.Length);
        first.CopyTo(data, 16);
        second.CopyTo(data, 18 + first.Length);
        return data;
    }

    private static void RestoreLink(string target, LinkData link, FileTimes times)
    {
        string stage = TemporarySibling(target);
        bool ownsStage = false;
        try
        {
            bool set = false;
            if (link.Buffer is { } data)
            {
                if (link.Directory) CreateDirectory(stage);
                else using (new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                ownsStage = true;
                using (var handle = OpenObject(stage, 0x40000000))
                {
                    set = DeviceIoControl(handle, 0x000900A4, data, (uint)data.Length, null, 0, out _, IntPtr.Zero);
                    if (!set)
                    {
                        int error = Marshal.GetLastWin32Error();
                        if (error is not (5 or 1314) || link.Win32Target is null)
                            throw WindowsError("Set reparse point (symbolic links may require privilege)", target, error);
                    }
                }
                if (!set)
                {
                    DeleteLinkStage(stage, link.Directory);
                    ownsStage = false;
                }
            }
            if (!set)
            {
                uint type = link.Directory ? 1u : 0u;
                if (!CreateSymbolicLinkW(NativePath(stage), link.Win32Target!, type | 2))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error != 87 || !CreateSymbolicLinkW(NativePath(stage), link.Win32Target!, type))
                        throw WindowsError("Create symbolic link (requires privilege or Developer Mode)", target,
                            error == 87 ? Marshal.GetLastWin32Error() : error);
                }
                ownsStage = true;
            }
            if (link.Buffer is { } expected)
            {
                using var handle = OpenObject(stage, 0x80);
                if (!expected.AsSpan().SequenceEqual(ReadReparseBuffer(handle, target)))
                    throw new Win32Exception(50, $"Windows could not recreate the exact archived reparse buffer for {target}");
            }
            ApplyTimes(stage, times, expectReparse: true);
            MoveNew(stage, target);
            ownsStage = false;
        }
        finally
        {
            if (ownsStage) DeleteLinkStage(stage, link.Directory);
        }
    }

    private static byte[] ReadReparseBuffer(SafeFileHandle handle, string path)
    {
        var buffer = new byte[16 * 1024];
        if (!DeviceIoControl(handle, 0x000900A8, null, 0, buffer, (uint)buffer.Length, out uint count, IntPtr.Zero))
            throw WindowsError("Read back reparse buffer", path);
        return buffer[..(int)count];
    }

    private static void DeleteLinkStage(string stage, bool directory)
    {
        if (directory) Directory.Delete(stage);
        else File.Delete(stage);
    }

    private static Win32Exception WindowsError(string operation, string path, int? code = null)
    {
        int error = code ?? Marshal.GetLastWin32Error();
        return new Win32Exception(error, $"{operation} for {path}: {new Win32Exception(error).Message} (Win32 {error}).");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo { public long Creation, Access, Write, Change; public uint Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ObjectId(ulong Volume, ulong Low, ulong High);
    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInfo
    {
        public long AllocationSize, EndOfFile;
        public uint Links;
        public byte DeletePending, Directory;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StreamInfo
    {
        public long Length;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] public string Name;
    }

    private sealed class FindHandle : SafeHandleMinusOneIsInvalid
    {
        private FindHandle() : base(true) { }
        protected override bool ReleaseHandle() => FindClose(handle);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileExW(string source, string target, uint flags);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out BasicInfo data, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out ObjectId data, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out StandardInfo data, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref BasicInfo data, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, IntPtr volumeName, uint volumeSize,
        out uint serial, out uint componentLength, out uint flags, IntPtr fileSystemName, uint fileSystemSize);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern FindHandle FindFirstStreamW(string path, int level, out StreamInfo stream, uint flags);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool FindNextStreamW(FindHandle handle, out StreamInfo stream);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool FindClose(IntPtr handle);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[]? input, uint inputSize,
        [Out] byte[]? output, uint outputSize, out uint count, IntPtr overlapped);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool CreateSymbolicLinkW(string path, string target, uint flags);
}





