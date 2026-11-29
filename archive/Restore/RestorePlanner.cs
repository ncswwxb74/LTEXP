namespace LTEXP.Restore;

/// <summary>A byte range in an LTFS file. Null length means through EOF.</summary>
public sealed record RestoreRequest(string Id, string LtfsPath, long Offset = 0, long? Length = null,
    string? ExpectedSha256 = null, ulong? ExpectedFileUid = null);

public sealed record RestorePlanOptions(long MaxGapBytes = 0);

public readonly record struct RestoreHole(long OutputOffset, long Length);

public sealed class RestoreOutput
{
    public RestoreRequest Request { get; }
    public string LtfsPath { get; }
    public ulong? FileUid { get; }
    public long SourceLength { get; }
    public long Length { get; }
    public IReadOnlyList<RestoreHole> Holes { get; }

    internal RestoreOutput(RestoreRequest request, LtfsFile file, long length, List<RestoreHole> holes)
    {
        Request = request;
        LtfsPath = file.Path;
        FileUid = file.FileUid;
        SourceLength = file.Length;
        Length = length;
        Holes = holes.AsReadOnly();
    }
}

public readonly record struct RestoreSlice(int OutputIndex, long SourceOffset, long OutputOffset, long Length)
{
    internal long SourceEnd => SourceOffset + Length;
}

public sealed class RestoreRead
{
    public string LtfsPath { get; }
    public LtfsExtent Extent { get; }
    public TapePosition Position { get; }
    public long SourceOffset { get; }
    public long Length { get; }
    public IReadOnlyList<RestoreSlice> Slices { get; }
    public long DiscardBytes { get; }

    internal RestoreRead(LtfsFile file, LtfsExtent extent, TapePosition position, long sourceOffset,
        long end, List<RestoreSlice> slices, long discardBytes)
    {
        LtfsPath = file.Path;
        Extent = extent;
        Position = position;
        SourceOffset = sourceOffset;
        Length = end - sourceOffset;
        Slices = slices.AsReadOnly();
        DiscardBytes = discardBytes;
    }
}

public sealed class RestorePlan
{
    public LtfsVolumeVersion Version { get; }
    public long BlockSize { get; }
    public RestorePlanOptions Options { get; }
    public IReadOnlyList<RestoreOutput> Outputs { get; }
    public IReadOnlyList<RestoreRead> Reads { get; }

    internal RestorePlan(LtfsIndex index, RestorePlanOptions options, List<RestoreOutput> outputs,
        List<RestoreRead> reads)
    {
        Version = index.Version;
        BlockSize = index.BlockSize;
        Options = options;
        Outputs = outputs.AsReadOnly();
        Reads = reads.AsReadOnly();
    }
}

public static class RestorePlanner
{
    public static RestorePlan Build(LtfsIndex index, IEnumerable<RestoreRequest> requests,
        RestorePlanOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(requests);
        return BuildCore(index, requests.Select(request => (request, FindFile(index, request))),
            options ?? new RestorePlanOptions());
    }

    /// <summary>Resolve the planned files again and recompute ranges against the current full index.</summary>
    public static RestorePlan Rebind(RestorePlan previous, LtfsIndex current)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);
        if (current.Version.VolumeUuid != previous.Version.VolumeUuid || current.BlockSize != previous.BlockSize)
            throw new InvalidDataException("The current volume UUID or block size differs from the planned volume.");
        if (current.Version.Generation < previous.Version.Generation)
            throw new InvalidDataException("The current index is older than the planned index.");

        return BuildCore(current, previous.Outputs.Select(output =>
        {
            LtfsFile file;
            if (output.FileUid is ulong uid)
            {
                if (!current.FilesByUid.TryGetValue(uid, out LtfsFile? currentFile))
                    throw new InvalidDataException($"File UID {uid} for '{output.Request.Id}' is absent in the current index.");
                file = currentFile;
            }
            else
            {
                if (current.Version.Generation != previous.Version.Generation)
                    throw new InvalidDataException($"Cannot rebind '{output.Request.Id}' without a stable file UID.");
                file = FindFile(current, output.Request);
            }
            if (file.Length != output.SourceLength)
                throw new InvalidDataException($"Source length changed for '{output.Request.Id}'.");
            return (output.Request, file);
        }), previous.Options);
    }

    private static LtfsFile FindFile(LtfsIndex index, RestoreRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.LtfsPath);
        if (!index.Files.TryGetValue(request.LtfsPath, out LtfsFile? file))
            throw new FileNotFoundException($"LTFS file '{request.LtfsPath}' is absent from the full index.", request.LtfsPath);
        return file;
    }

    private static RestorePlan BuildCore(LtfsIndex index,
        IEnumerable<(RestoreRequest Request, LtfsFile File)> entries, RestorePlanOptions options)
    {
        if (options.MaxGapBytes < 0) throw new ArgumentOutOfRangeException(nameof(options));
        var outputs = new List<RestoreOutput>();
        var pieces = new List<Piece>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach ((RestoreRequest request, LtfsFile file) in entries)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(request.Id);
            if (!ids.Add(request.Id)) throw new ArgumentException($"Duplicate output ID '{request.Id}'.");
            if (file.IsSymbolicLink) throw new InvalidDataException($"'{file.Path}' is a symbolic link.");
            if (request.ExpectedFileUid is ulong uid && uid != file.FileUid)
                throw new InvalidDataException($"Unexpected UID for '{file.Path}'.");
            if (request.ExpectedSha256 is string hash && (hash.Length != 64 || !hash.All(Uri.IsHexDigit)))
                throw new ArgumentException($"Invalid SHA-256 for '{request.Id}'.");
            if (request.Offset < 0 || request.Offset > file.Length)
                throw new ArgumentOutOfRangeException(nameof(entries), $"Offset outside '{file.Path}'.");
            long length = request.Length ?? file.Length - request.Offset;
            if (length < 0 || length > file.Length - request.Offset)
                throw new ArgumentOutOfRangeException(nameof(entries), $"Range outside '{file.Path}'.");

            var holes = new List<RestoreHole>();
            long rangeEnd = request.Offset + length;
            long covered = request.Offset;
            int extentIndex = FirstOverlappingExtent(file.Extents, request.Offset);
            for (; length > 0 && extentIndex < file.Extents.Count; extentIndex++)
            {
                LtfsExtent extent = file.Extents[extentIndex];
                if (extent.FileOffset >= rangeEnd) break;
                long start = Math.Max(request.Offset, extent.FileOffset);
                long end = Math.Min(rangeEnd, extent.FileEnd);
                if (start > covered) holes.Add(new RestoreHole(covered - request.Offset, start - covered));
                pieces.Add(new Piece(file, extent, extent.PositionAt(start, index.BlockSize),
                    new RestoreSlice(outputs.Count, start, start - request.Offset, end - start)));
                covered = end;
            }
            if (covered < rangeEnd) holes.Add(new RestoreHole(covered - request.Offset, rangeEnd - covered));
            outputs.Add(new RestoreOutput(request, file, length, holes));
        }

        pieces.Sort(ComparePieces);
        return new RestorePlan(index, options, outputs, Merge(pieces, options.MaxGapBytes));
    }

    private static int FirstOverlappingExtent(IReadOnlyList<LtfsExtent> extents, long start)
    {
        int lo = 0, hi = extents.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (extents[mid].FileEnd <= start) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private static int ComparePieces(Piece left, Piece right)
    {
        int order = left.Position.CompareTo(right.Position);
        if (order != 0) return order;
        order = StringComparer.Ordinal.Compare(left.File.Path, right.File.Path);
        if (order != 0) return order;
        order = left.Extent.FileOffset.CompareTo(right.Extent.FileOffset);
        return order != 0 ? order : left.Slice.OutputIndex.CompareTo(right.Slice.OutputIndex);
    }

    private static List<RestoreRead> Merge(List<Piece> pieces, long maxGap)
    {
        var reads = new List<RestoreRead>();
        for (int i = 0; i < pieces.Count;)
        {
            Piece first = pieces[i++];
            long end = first.Slice.SourceEnd;
            long discard = 0;
            var slices = new List<RestoreSlice> { first.Slice };
            while (i < pieces.Count)
            {
                Piece next = pieces[i];
                long gap = Math.Max(0, next.Slice.SourceOffset - end);
                if (next.File != first.File || next.Extent != first.Extent || gap > maxGap) break;
                discard += gap;
                end = Math.Max(end, next.Slice.SourceEnd);
                slices.Add(next.Slice);
                i++;
            }
            reads.Add(new RestoreRead(first.File, first.Extent, first.Position, first.Slice.SourceOffset,
                end, slices, discard));
        }
        return reads;
    }

    private readonly record struct Piece(LtfsFile File, LtfsExtent Extent, TapePosition Position, RestoreSlice Slice);
}
