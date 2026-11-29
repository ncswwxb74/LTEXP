namespace LTEXP.Archive.Writing;

/// <summary>A directory-backed volume for local use and offline tests.</summary>
public sealed class DirectoryArchiveVolume : IArchiveVolume
{
    private readonly string root;
    private readonly long? capacityBytes;
    private readonly long reservedBytes;

    public DirectoryArchiveVolume(Guid volumeId, string root, long? capacityBytes = null, long reservedBytes = 0)
    {
        if (volumeId == Guid.Empty) throw new ArgumentException("A volume ID is required.", nameof(volumeId));
        if (capacityBytes is < 0) throw new ArgumentOutOfRangeException(nameof(capacityBytes));
        if (reservedBytes < 0) throw new ArgumentOutOfRangeException(nameof(reservedBytes));
        VolumeId = volumeId;
        this.root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        this.capacityBytes = capacityBytes;
        this.reservedBytes = reservedBytes;
        for (var parent = new DirectoryInfo(this.root); parent != null; parent = parent.Parent)
            RejectReparsePoint(parent.FullName);
        Directory.CreateDirectory(this.root);
        var identity = Resolve("/.ltexp-volume-id");
        if (!File.Exists(identity))
        {
            using var file = new FileStream(identity, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(System.Text.Encoding.ASCII.GetBytes(volumeId.ToString("D")));
            file.Flush(flushToDisk: true);
        }
        VerifyIdentity();
    }

    public Guid VolumeId { get; }

    public ValueTask<long> GetAvailableBytesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var available = new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace;
        if (capacityBytes is long quota)
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false };
            long used = 0;
            foreach (var file in Directory.EnumerateFiles(root, "*", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                used = checked(used + new FileInfo(file).Length);
            }
            available = Math.Min(available, Math.Max(0, quota - used));
        }
        return ValueTask.FromResult(Math.Max(0, available - reservedBytes));
    }

    public ValueTask<long?> GetLengthAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var native = Resolve(path);
        try { return ValueTask.FromResult<long?>(new FileInfo(native).Length); }
        catch (FileNotFoundException) when (!Directory.Exists(native)) { return ValueTask.FromResult<long?>(null); }
        catch (DirectoryNotFoundException) { return ValueTask.FromResult<long?>(null); }
    }

    public ValueTask<Stream> OpenReadAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<Stream>(new FileStream(Resolve(path), FileMode.Open, FileAccess.Read,
            FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan));
    }

    public ValueTask<Stream> CreateStagingAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var native = Resolve(path);
        Directory.CreateDirectory(Path.GetDirectoryName(native)!);
        return ValueTask.FromResult<Stream>(new FileStream(native, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan));
    }

    public ValueTask FlushStagingAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stream = new FileStream(Resolve(path), FileMode.Open, FileAccess.Write, FileShare.None);
        stream.Flush(flushToDisk: true);
        return ValueTask.CompletedTask;
    }

    public ValueTask PublishAsync(string stagingPath, string finalPath, bool replace, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var destination = Resolve(finalPath);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Move(Resolve(stagingPath), destination, overwrite: replace);
        return ValueTask.CompletedTask;
    }

    public ValueTask DiscardAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try { File.Delete(Resolve(path)); }
        catch (DirectoryNotFoundException) { }
        return ValueTask.CompletedTask;
    }

    public ValueTask<VolumeCommit> CommitAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        VerifyIdentity();
        var path = Resolve("/.ltexp-index-generation");
        var pending = Resolve("/.ltexp-index-generation.partial");
        var generation = File.Exists(path) ? ulong.Parse(File.ReadAllText(path), System.Globalization.CultureInfo.InvariantCulture) : 0;
        generation = checked(generation + 1);
        using (var file = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(System.Text.Encoding.ASCII.GetBytes(generation.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            file.Flush(flushToDisk: true);
        }
        File.Move(pending, path, overwrite: true);
        return ValueTask.FromResult(new VolumeCommit(VolumeCommitStatus.Committed, generation));
    }

    private void VerifyIdentity()
    {
        if (!Guid.TryParseExact(File.ReadAllText(Resolve("/.ltexp-volume-id")), "D", out var found) || found != VolumeId)
            throw new InvalidDataException($"The directory does not contain volume {VolumeId}.");
    }

    private string Resolve(string path)
    {
        if (path.Length < 2 || path[0] != '/') throw new ArgumentException("Expected a volume path.", nameof(path));
        string native = root;
        RejectReparsePoint(native);
        foreach (var part in path[1..].Split('/'))
        {
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                part.Any(c => c < 32 || "\\:<>\"|?*".Contains(c)) || IsDeviceName(part))
                throw new InvalidDataException($"Unsupported directory volume path '{path}'.");
            native = Path.Combine(native, part);
            RejectReparsePoint(native);
        }
        return native;
    }

    private static bool IsDeviceName(string part)
    {
        var name = part.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) ||
                name.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(name[3]));
    }

    private static void RejectReparsePoint(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Reparse point in directory volume path '{path}'.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }
}

