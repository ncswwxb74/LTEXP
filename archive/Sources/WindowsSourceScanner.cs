using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Native = LTEXP.Archive.Sources.WindowsSourceNative;

namespace LTEXP.Archive.Sources;

public sealed class WindowsSourceScanner
{
    public SourceScanResult Scan(string rootPath, SourceScanMode mode = SourceScanMode.Quick,
        CancellationToken cancellationToken = default, IReadOnlyList<string>? selection = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows source scanner requires Windows.");
        if (mode is not (SourceScanMode.Quick or SourceScanMode.Strict)) throw new ArgumentOutOfRangeException(nameof(mode));
        var paths = SourcePaths.ParseRoot(rootPath);
        cancellationToken.ThrowIfCancellationRequested();
        var scope = ScanSelection.Create(selection, cancellationToken);
        var ancestors = new HashSet<string>(StringComparer.Ordinal);
        using var chain = OpenPath(paths, "", cancellationToken);
        var root = ReadPlainDirectory(chain.Entry, "The source root must be an ordinary directory.");
        var entries = new List<SourceEntry>();
        var issues = new List<SourceIssue>();
        var pending = new Stack<DirectoryVisit>();
        try
        {
            Visit(chain.Entry, chain.Parent, chain.Leaf, "", root, scope.Root, ignoreCase: true, ownsHandle: false);
            while (pending.TryPeek(out var directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (directory.Next == directory.Children.Count)
                {
                    pending.Pop();
                    using (directory)
                    {
                        try
                        {
                            if (!SameObservation(directory.Original, Native.ReadMetadata(directory.Handle), directory.IsSelectionAncestor))
                                throw Changed(directory.Path, "Directory changed while it was being scanned.");
                        }
                        catch (IOException error) { AddIssue(directory.Path, error); }
                    }
                    continue;
                }

                string name = directory.Children[directory.Next++];
                string relative = directory.Path.Length == 0 ? name : directory.Path + "/" + name;
                if (!SourcePaths.IsSafeComponent(name))
                {
                    issues.Add(new(relative, SourceIssueKind.UnsafePath, "Unsafe Windows path component."));
                    continue;
                }
                SafeFileHandle? child = null;
                try
                {
                    child = Native.OpenChild(directory.Handle, name);
                    var branch = directory.Branch is null ? null : directory.Branch.Children[name];
                    if (branch is not null && !StringComparer.Ordinal.Equals(Native.ReadNormalizedLeaf(child), name))
                    {
                        issues.Add(new(relative, SourceIssueKind.SelectionUnavailable,
                            "The path does not use the source entry's exact name."));
                        continue;
                    }
                    if (Visit(child, directory.Handle, name, relative, Native.ReadMetadata(child), branch,
                            ignoreCase: false, ownsHandle: true)) child = null;
                }
                catch (IOException error) { AddIssue(relative, error); }
                finally { child?.Dispose(); }
            }
        }
        finally
        {
            while (pending.TryPop(out var directory)) directory.Dispose();
        }
        return new(paths.RootPath, mode, entries.ToArray(), issues.ToArray(), scope.Paths, ancestors);

        bool Visit(SafeFileHandle handle, SafeFileHandle? parent, string leaf, string relative,
            Native.Metadata original, ScanSelection.Branch? branch, bool ignoreCase, bool ownsHandle)
        {
            bool ancestor = branch is { Entire: false };
            SourceEntry entry;
            try
            {
                entry = Observe(handle, original, relative, ignoreDirectoryChurn: ancestor);
                if (mode == SourceScanMode.Strict && !entry.IsSkipped)
                {
                    var hashes = new SourceDataStream[entry.Streams.Count];
                    for (int index = 0; index < hashes.Length; index++)
                    {
                        var stream = entry.Streams[index];
                        hashes[index] = stream with { Sha256 = Transfer(handle, parent, leaf, entry, stream,
                            null, ignoreCase, cancellationToken, ignoreDirectoryChurn: ancestor) };
                    }
                    entry = entry with { Streams = Array.AsReadOnly(hashes) };
                    EnsureMatch(entry, Observe(handle, Native.ReadMetadata(handle), relative, ancestor), ignoreDirectoryChurn: ancestor);
                }
            }
            catch (IOException error)
            {
                AddIssue(relative, error);
                return false;
            }
            entries.Add(entry);
            if (entry.IsSkipped)
                issues.Add(new(relative, SourceIssueKind.HardLinkSkipped,
                    $"Skipped source entry with {entry.LinkCount} hard links."));
            if (ancestor)
            {
                if (entry.Kind != SourceEntryKind.Directory)
                {
                    issues.Add(new(relative, SourceIssueKind.SelectionUnavailable,
                        "A selected descendant requires an ordinary directory at this path."));
                    return false;
                }
                ancestors.Add(relative);
                pending.Push(new(handle, relative, original, branch!.Children.Keys.ToArray(), branch, ownsHandle));
                return true;
            }
            if (entry.Kind != SourceEntryKind.Directory) return false;
            try
            {
                using var listing = parent is null ? Native.OpenAnchor(paths.Anchor, listDirectory: true)
                    : Native.OpenChild(parent, leaf, ignoreCase, listDirectory: true);
                var listingMetadata = ReadPlainDirectory(listing, "The directory became a reparse point.");
                if (!SameObservation(original, listingMetadata)) throw Changed(relative, "Directory changed before enumeration.");
                pending.Push(new(handle, relative, original, Native.ReadChildren(listing, cancellationToken), null, ownsHandle));
                return true;
            }
            catch (IOException error)
            {
                AddIssue(relative, error);
                return false;
            }
        }

        void AddIssue(string relative, IOException error) => issues.Add(new(relative,
            error is SourceChangedException || error.InnerException is Win32Exception { NativeErrorCode: 2 or 3 or 303 }
                ? SourceIssueKind.Changed : SourceIssueKind.Unreadable, error.Message));
    }

    public string CopyStream(SourceScanResult scan, SourceEntry entry, SourceDataStream stream, Stream destination,
        CancellationToken cancellationToken = default)
    {
        RequireEntry(scan, entry);
        RequireStream(entry, stream);
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("Destination must be writable.", nameof(destination));
        using var chain = OpenExpected(scan, entry, cancellationToken);
        return Transfer(chain.Entry, chain.Parent, chain.Leaf, entry, stream, destination,
            entry.RelativePath.Length == 0, cancellationToken, ignoreDirectoryChurn: scan.IsSelectionAncestor(entry.RelativePath));
    }

    public ValueTask<Stream> OpenStream(SourceScanResult scan, SourceEntry entry, SourceDataStream stream,
        CancellationToken cancellationToken = default)
    {
        RequireEntry(scan, entry);
        RequireStream(entry, stream);
        var chain = OpenExpected(scan, entry, cancellationToken);
        try
        {
            return new(OpenVerified(chain.Entry, chain.Parent, chain.Leaf, entry, stream,
                entry.RelativePath.Length == 0, cancellationToken, chain, scan.IsSelectionAncestor(entry.RelativePath)));
        }
        catch { chain.Dispose(); throw; }
    }

    private static void RequireStream(SourceEntry entry, SourceDataStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (entry.IsSkipped || !entry.Streams.Contains(stream))
            throw new ArgumentException("Expected an eligible data stream from the source entry.", nameof(stream));
    }
    public void ValidateEntry(SourceScanResult scan, SourceEntry entry, CancellationToken cancellationToken = default)
    {
        RequireEntry(scan, entry);
        using var chain = OpenExpected(scan, entry, cancellationToken);
        if (scan.Mode != SourceScanMode.Strict || entry.IsSkipped) return;
        foreach (var stream in entry.Streams)
            Transfer(chain.Entry, chain.Parent, chain.Leaf, entry, stream, null, entry.RelativePath.Length == 0, cancellationToken, ignoreDirectoryChurn: scan.IsSelectionAncestor(entry.RelativePath));
    }

    public void ValidateSnapshot(SourceScanResult scan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scan);
        var baselineIssue = scan.Issues.FirstOrDefault(issue => issue.Kind != SourceIssueKind.HardLinkSkipped);
        if (baselineIssue is not null) throw Changed(baselineIssue.RelativePath, baselineIssue.Message);
        var current = SourceOperation("", () => Scan(scan.RootPath, scan.Mode, cancellationToken, scan.Selection));
        var newIssue = current.Issues.FirstOrDefault(issue => issue.Kind != SourceIssueKind.HardLinkSkipped);
        if (newIssue is not null) throw Changed(newIssue.RelativePath, newIssue.Message);
        var expectedByPath = scan.Entries.ToDictionary(entry => entry.RelativePath, StringComparer.Ordinal);
        // Check namespace differences before metadata so an insertion/deletion identifies the affected child.
        foreach (var entry in current.Entries)
            if (!expectedByPath.ContainsKey(entry.RelativePath)) throw Changed(entry.RelativePath, "Source entry was added after scanning.");
        var currentPaths = current.Entries.Select(entry => entry.RelativePath).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in scan.Entries)
            if (!currentPaths.Contains(entry.RelativePath)) throw Changed(entry.RelativePath, "Source entry was removed after scanning.");
        foreach (var entry in current.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureMatch(expectedByPath[entry.RelativePath], entry, compareHashes: scan.Mode == SourceScanMode.Strict,
                ignoreDirectoryChurn: scan.IsSelectionAncestor(entry.RelativePath));
        }
    }

    private static void RequireEntry(SourceScanResult scan, SourceEntry entry)
    {
        ArgumentNullException.ThrowIfNull(scan);
        ArgumentNullException.ThrowIfNull(entry);
        if (!scan.TryGetEntry(entry.RelativePath, out var original) || !ReferenceEquals(original, entry))
            throw new ArgumentException("Use the entry instance returned by this scan.", nameof(entry));
    }

    private static OpenChain OpenExpected(SourceScanResult scan, SourceEntry entry, CancellationToken token)
    {
        return SourceOperation(entry.RelativePath, () =>
        {
            var chain = OpenPath(SourcePaths.ParseRoot(scan.RootPath), entry.RelativePath, token, scan);
            try
            {
                bool ancestor = scan.IsSelectionAncestor(entry.RelativePath);
                EnsureMatch(entry, Observe(chain.Entry, Native.ReadMetadata(chain.Entry), entry.RelativePath, ancestor),
                    ignoreDirectoryChurn: ancestor);
                return chain;
            }
            catch { chain.Dispose(); throw; }
        });
    }

    private static SourceEntry Observe(SafeFileHandle handle, Native.Metadata before, string relativePath, bool ignoreDirectoryChurn = false)
    {
        var kind = before.IsReparse ? SourceEntryKind.ReparsePoint : before.IsDirectory ? SourceEntryKind.Directory : SourceEntryKind.File;
        var reparse = before.IsReparse ? Native.ReadReparsePoint(handle) : null;
        var streams = before.IsReparse ? Array.Empty<SourceDataStream>() : Native.ReadStreams(handle, before);
        if (!SameObservation(before, Native.ReadMetadata(handle), ignoreDirectoryChurn)) throw Changed(relativePath, "Source metadata changed during observation.");
        return new(relativePath, kind, before.Attributes, before.Times, before.Identity, before.LinkCount,
            Array.AsReadOnly(streams), reparse);
    }

    private static string Transfer(SafeFileHandle baseHandle, SafeFileHandle? parent, string leaf, SourceEntry entry,
        SourceDataStream stream, Stream? destination, bool ignoreCase, CancellationToken cancellationToken, bool ignoreDirectoryChurn = false)
    {
        using var source = OpenVerified(baseHandle, parent, leaf, entry, stream, ignoreCase, cancellationToken,
            ignoreDirectoryChurn: ignoreDirectoryChurn);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            int count;
            while ((count = source.Read(buffer, 0, buffer.Length)) != 0) destination?.Write(buffer, 0, count);
            return source.Digest;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static VerifiedStream OpenVerified(SafeFileHandle baseHandle, SafeFileHandle? parent, string leaf,
        SourceEntry entry, SourceDataStream stream, bool ignoreCase, CancellationToken token, IDisposable? owner = null,
        bool ignoreDirectoryChurn = false)
    {
        string path = entry.RelativePath;
        token.ThrowIfCancellationRequested();
        var before = SourceOperation(path, () => Native.ReadMetadata(baseHandle));
        if (before.IsReparse || before.Identity != entry.Identity || before.Attributes != entry.Attributes ||
            before.LinkCount != entry.LinkCount || !SameTimes(before.Times, entry.Times, ignoreDirectoryChurn))
            throw Changed(path, "Source changed before the stream was opened.");

        string suffix = stream.Name.Length == 0 ? "" : ":" + stream.Name + ":$DATA";
        var payload = SourceOperation(path, () => Native.OpenChild(parent ?? baseHandle, leaf + suffix, ignoreCase, payload: true));
        try
        {
            var opened = SourceOperation(path, () => Native.ReadMetadata(payload));
            if (opened.IsReparse || opened.Identity != entry.Identity || opened.Length != stream.Length)
                throw Changed(path, "Opened stream does not match the scanned identity and length.");

            var source = SourceOperation(path, () => new FileStream(payload, FileAccess.Read, 1, isAsync: true));
            var verified = new VerifiedStream(source, entry.RelativePath, stream, token, owner, () =>
            {
                var finalStream = SourceOperation(path, () => Native.ReadMetadata(payload));
                if (!SameObservation(opened, finalStream, ignoreDirectoryChurn)) throw Changed(path, "Source stream changed during transfer.");
                EnsureMatch(entry, SourceOperation(path, () => Observe(baseHandle, Native.ReadMetadata(baseHandle), path, ignoreDirectoryChurn)),
                    ignoreDirectoryChurn: ignoreDirectoryChurn);
            });
            try
            {
                if (stream.Length == 0) verified.Complete(token);
                return verified;
            }
            catch { verified.Dispose(); throw; }
        }
        catch { payload.Dispose(); throw; }
    }

    private sealed class VerifiedStream(FileStream source, string path, SourceDataStream stream, CancellationToken token,
        IDisposable? owner, Action verifyMetadata) : Stream
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long remaining = stream.Length;
        private string? digest;
        private bool disposed;

        internal string Digest => digest ?? throw new InvalidOperationException("The source stream has not been read fully.");
        public override bool CanRead => !disposed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length { get { CheckDisposed(); return stream.Length; } }
        public override long Position { get { CheckDisposed(); return stream.Length - remaining; } set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            CheckDisposed();
            try
            {
                token.ThrowIfCancellationRequested();
                if (buffer.IsEmpty || remaining == 0) return 0;
                int count = source.Read(buffer[..(int)Math.Min(remaining, buffer.Length)]);
                AccountRead(buffer[..count], token);
                return count;
            }
            catch (Exception error)
            {
                Dispose();
                if (error is (IOException or UnauthorizedAccessException) and not SourceChangedException)
                    throw Changed(path, "Could not read the scanned source. " + error.Message, error);
                throw;
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            CheckDisposed();
            using var linked = token.CanBeCanceled && cancellationToken.CanBeCanceled && cancellationToken != token
                ? CancellationTokenSource.CreateLinkedTokenSource(token, cancellationToken) : null;
            var readToken = linked?.Token ?? (cancellationToken.CanBeCanceled ? cancellationToken : token);
            try
            {
                readToken.ThrowIfCancellationRequested();
                if (buffer.IsEmpty || remaining == 0) return 0;
                int count = await source.ReadAsync(buffer[..(int)Math.Min(remaining, buffer.Length)], readToken).ConfigureAwait(false);
                AccountRead(buffer.Span[..count], readToken);
                return count;
            }
            catch (Exception error)
            {
                Dispose();
                if (error is (IOException or UnauthorizedAccessException) and not SourceChangedException)
                    throw Changed(path, "Could not read the scanned source. " + error.Message, error);
                throw;
            }
        }

        private void AccountRead(ReadOnlySpan<byte> data, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (data.IsEmpty) throw Changed(path, "Source stream ended before the scanned length.");
            hash.AppendData(data);
            remaining -= data.Length;
            if (remaining == 0) Complete(cancellationToken);
        }

        internal void Complete(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (SourceOperation(path, source.ReadByte) != -1) throw Changed(path, "Source stream exceeded the scanned length.");
            string computed = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (stream.Sha256 is not null && !StringComparer.Ordinal.Equals(stream.Sha256, computed))
                throw Changed(path, "Source stream SHA-256 differs from the scan.");
            verifyMetadata();
            cancellationToken.ThrowIfCancellationRequested();
            digest = computed;
        }

        private void CheckDisposed() => ObjectDisposedException.ThrowIf(disposed, this);
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !disposed)
            {
                disposed = true;
                try { source.Dispose(); }
                finally { hash.Dispose(); owner?.Dispose(); }
            }
            base.Dispose(disposing);
        }
    }
    private static bool SameTimes(SourceTimes a, SourceTimes b, bool ignoreDirectoryChurn) =>
        a.CreationFileTime == b.CreationFileTime &&
        (ignoreDirectoryChurn || (a.LastWriteFileTime == b.LastWriteFileTime && a.ChangeFileTime == b.ChangeFileTime));

    private static bool SameObservation(Native.Metadata a, Native.Metadata b, bool ignoreDirectoryChurn = false) =>
        a.Identity == b.Identity && a.Attributes == b.Attributes && a.LinkCount == b.LinkCount && a.Length == b.Length &&
        SameTimes(a.Times, b.Times, ignoreDirectoryChurn);

    private static void EnsureMatch(SourceEntry expected, SourceEntry actual, bool compareHashes = false, bool ignoreDirectoryChurn = false)
    {
        if (expected.Kind != actual.Kind || expected.Attributes != actual.Attributes || expected.Identity != actual.Identity ||
            expected.LinkCount != actual.LinkCount || !SameTimes(expected.Times, actual.Times, ignoreDirectoryChurn) || expected.ReparsePoint != actual.ReparsePoint ||
            expected.Streams.Count != actual.Streams.Count)
            throw Changed(expected.RelativePath, "Source identity, metadata or stream inventory changed after scanning.");
        for (int index = 0; index < expected.Streams.Count; index++)
        {
            var a = expected.Streams[index];
            var b = actual.Streams[index];
            if (a.Name != b.Name || a.Length != b.Length || (compareHashes && a.Sha256 != b.Sha256))
                throw Changed(expected.RelativePath, "Source stream name, length or SHA-256 changed after scanning.");
        }
    }

    private static Native.Metadata ReadPlainDirectory(SafeFileHandle handle, string message)
    {
        var metadata = Native.ReadMetadata(handle);
        if (!metadata.IsDirectory || metadata.IsReparse) throw new IOException(message);
        return metadata;
    }

    private static OpenChain OpenPath(SourcePaths paths, string relative, CancellationToken token, SourceScanResult? scan = null)
    {
        token.ThrowIfCancellationRequested();
        var chain = new OpenChain(Native.OpenAnchor(paths.Anchor));
        try
        {
            ReadPlainDirectory(chain.Entry, "The source anchor must be an ordinary directory.");
            foreach (string component in paths.Components)
            {
                token.ThrowIfCancellationRequested();
                chain.Add(Native.OpenChild(chain.Entry, component, ignoreCase: true), component);
                ReadPlainDirectory(chain.Entry, "The selected root or one of its ancestors is a reparse point or non-directory.");
            }
            VerifyDirectoryIdentity("");
            if (relative.Length == 0) return chain;
            string[] components = relative.Split('/');
            string prefix = "";
            for (int index = 0; index < components.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                string component = components[index];
                if (!SourcePaths.IsSafeComponent(component)) throw new IOException("Unsafe relative source path.");
                chain.Add(Native.OpenChild(chain.Entry, component), component);
                if (scan?.IsSelectionAncestor(prefix) == true &&
                    !StringComparer.Ordinal.Equals(Native.ReadNormalizedLeaf(chain.Entry), component))
                    throw Changed(relative, "A selected source path now resolves under a different name.");
                prefix = index == 0 ? component : prefix + "/" + component;
                if (index < components.Length - 1) VerifyDirectoryIdentity(prefix);
            }
            return chain;
        }
        catch { chain.Dispose(); throw; }

        void VerifyDirectoryIdentity(string path)
        {
            if (scan is null) return;
            var metadata = ReadPlainDirectory(chain.Entry, "A scanned directory became a reparse point or non-directory.");
            if (!scan.TryGetEntry(path, out var expected) || expected.Kind != SourceEntryKind.Directory || metadata.Identity != expected.Identity)
                throw Changed(path, "A scanned directory was replaced.");
        }
    }

    private static T SourceOperation<T>(string path, Func<T> operation)
    {
        try { return operation(); }
        catch (IOException error) when (error is not SourceChangedException)
        {
            throw Changed(path, "Could not verify the scanned source. " + error.Message, error);
        }
        catch (UnauthorizedAccessException error)
        {
            throw Changed(path, "Lost access to the scanned source. " + error.Message, error);
        }
    }

    private static SourceChangedException Changed(string path, string message, Exception? inner = null) =>
        new(path, message, inner);

    private sealed class OpenChain(SafeFileHandle anchor) : IDisposable
    {
        private readonly List<SafeFileHandle> handles = new() { anchor };
        internal SafeFileHandle Entry => handles[^1];
        internal SafeFileHandle? Parent => handles.Count > 1 ? handles[^2] : null;
        internal string Leaf { get; private set; } = "";
        internal void Add(SafeFileHandle handle, string leaf) { handles.Add(handle); Leaf = leaf; }
        public void Dispose()
        {
            for (int index = handles.Count - 1; index >= 0; index--) handles[index].Dispose();
        }
    }

    private sealed class DirectoryVisit(SafeFileHandle handle, string path, Native.Metadata original,
        IReadOnlyList<string> children, ScanSelection.Branch? branch, bool ownsHandle) : IDisposable
    {
        internal SafeFileHandle Handle => handle;
        internal string Path => path;
        internal Native.Metadata Original => original;
        internal IReadOnlyList<string> Children => children;
        internal ScanSelection.Branch? Branch => branch;
        internal bool IsSelectionAncestor => branch is not null;
        internal int Next { get; set; }
        public void Dispose() { if (ownsHandle) handle.Dispose(); }
    }
}





