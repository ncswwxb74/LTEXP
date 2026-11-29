namespace LTEXP.Desktop.Core;

// A cache entry owns its entire single-selection restore directory, including any ADS.
// A read only holds the staged file for the duration of that read. Explorer can keep any
// number of streams open and revisit evicted entries without pinning disk space.
internal sealed class ExplorerCache : IAsyncDisposable
{
    private readonly string _root;
    private readonly long _limit;
    private readonly int _stagingCopies;
    private readonly Func<DragEntry, string, CancellationToken, Task> _restore;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, CachedFile> _files = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cancellation = new();
    private Task? _disposal;
    private long _bytes;
    private long _clock;

    public ExplorerCache(string root, long limit, Func<DragEntry, string, CancellationToken, Task> restore, int stagingCopies = 1)
    {
        if (limit < 0 || stagingCopies < 1) throw new ArgumentOutOfRangeException(nameof(limit));
        _root = Path.GetFullPath(root);
        _limit = limit;
        _restore = restore;
        _stagingCopies = stagingCopies;
    }

    public async Task<int> ReadAsync(DragEntry entry, long offset, byte[] buffer, int count)
    {
        var token = _cancellation.Token;
        token.ThrowIfCancellationRequested();
        if (count == 0 || offset >= entry.Size) return 0;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (!_files.TryGetValue(entry.ManifestPath, out var file))
                file = await StageAsync(entry, token).ConfigureAwait(false);
            file.LastRead = ++_clock;
            using var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 1, FileOptions.Asynchronous | FileOptions.RandomAccess);
            input.Position = offset;
            return await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(count, entry.Size - offset)), token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task<CachedFile> StageAsync(DragEntry entry, CancellationToken token)
    {
        if (entry.StagedBytes > _limit / _stagingCopies)
            throw new IOException($"{entry.ShellName} exceeds the Explorer staging limit. Use Restore to folder for this file.");
        while (_bytes > _limit - entry.StagedBytes * _stagingCopies)
        {
            var oldest = _files.MinBy(pair => pair.Value.LastRead);
            DeleteOwnedDirectory(oldest.Value.Directory);
            _files.Remove(oldest.Key);
            _bytes -= oldest.Value.Bytes;
        }

        var stage = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        var destination = Path.Combine(stage, "output");
        Directory.CreateDirectory(destination);
        try
        {
            await _restore(entry, destination, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (_stagingCopies == 2 && Directory.Exists(destination + ".ltexp-tape-recover"))
                DeleteOwnedDirectory(destination + ".ltexp-tape-recover");
            var path = Path.Combine(destination, entry.ManifestPath.Replace('/', Path.DirectorySeparatorChar));
            if (new FileInfo(path).Length != entry.Size)
                throw new IOException($"Restored length differs from the manifest for {entry.ManifestPath}.");
            var cached = new CachedFile(stage, path, entry.StagedBytes, ++_clock);
            _files.Add(entry.ManifestPath, cached);
            _bytes += entry.StagedBytes;
            return cached;
        }
        catch
        {
            DeleteOwnedDirectory(stage);
            throw;
        }
    }

    public void RequestCancel() => _ = _cancellation.CancelAsync();

    public ValueTask DisposeAsync()
    {
        lock (_files)
            return new ValueTask(_disposal ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        await _cancellation.CancelAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Directory.Exists(_root)) DeleteOwnedDirectory(_root);
        }
        finally { _gate.Release(); }
    }

    private void DeleteOwnedDirectory(string directory)
    {
        var full = Path.GetFullPath(directory);
        if (!full.Equals(_root, StringComparison.OrdinalIgnoreCase) &&
            !full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The Explorer staging directory is outside the transfer cache.");
        Directory.Delete(full, recursive: true);
    }

    private sealed record CachedFile(string Directory, string Path, long Bytes, long InitialRead)
    {
        public long LastRead { get; set; } = InitialRead;
    }
}
