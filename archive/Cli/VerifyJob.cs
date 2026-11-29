using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using LTEXP.Archive.Planning;
using LTEXP.Archive.Writing;
namespace LTEXP.Cli;

internal static class VerifyJob
{
    internal static async Task Run(bool tape, Arguments args, CancellationToken token)
    {
        var roots = new Dictionary<Guid,string>();
        var volumes = new Dictionary<Guid,DirectoryArchiveVolume>();
        foreach (string root in args.Many("--volume-dir")) {
            var volume = Media.Open(root,false);
            roots.Add(volume.VolumeId, root);
            volumes.Add(volume.VolumeId, volume);
        }
        var catalogRoot = args.Optional("--history");
        var backup = await DirectoryRestore.OpenCompleted(args.Required("--manifest"), catalogRoot, roots, token);
        var selected = args.Many("--select");
        var plan = RestorePlanner.Plan(backup, selected.Length == 0 ? null : selected);
        if (!plan.MissingPaths.IsEmpty) throw new IOException("Unknown paths: " + string.Join(", ", plan.MissingPaths));
        var verified = new List<object>();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
        try {
            if (tape) {
                string device = args.Required("--device");
                if (!System.Text.RegularExpressions.Regex.IsMatch(device,@"^TAPE[0-9]+$",System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)) throw new ArgumentException("Use a Windows tape device such as TAPE0.");
                await using var session = await TapeJob.OpenNativeAsync(device.ToUpperInvariant(),token);
                var current = plan.Volumes.SingleOrDefault(v => v.VolumeId == session.Index.Version.VolumeUuid) ?? throw new IOException("Inserted volume is not required for these files.");
                foreach (var read in current.Reads) {
                    var loc = read.Stream.Location;
                    if (!session.Index.Files.TryGetValue(loc.TapePath,out var indexed) || loc.DataOffset > indexed.Length || loc.Length > indexed.Length-loc.DataOffset) throw new InvalidDataException($"Missing or shortened LTFS object: {loc.TapePath}");
                    await Check(read,(pos,buf) => session.ReadAsync(loc.TapePath,checked(loc.DataOffset+pos),buf,token));
                }
                foreach (var other in plan.Volumes.Where(v=>v.VolumeId != current.VolumeId)) Console.WriteLine($"Additional volume for selection: {other.VolumeId}");
            } else {
                var missing = plan.Volumes.Where(v=>!volumes.ContainsKey(v.VolumeId)).Select(v=>v.VolumeId).ToArray();
                if (missing.Length > 0) throw new IOException("Required volumes: " + string.Join(", ",missing));
                foreach (var group in plan.Volumes) foreach (var read in group.Reads) {
                    var loc = read.Stream.Location;
                    await using var stream = await volumes[group.VolumeId].OpenReadAsync(loc.TapePath,token);
                    if (loc.DataOffset > stream.Length || loc.Length > stream.Length-loc.DataOffset) throw new InvalidDataException($"Invalid source range: {loc.TapePath}");
                    stream.Position = loc.DataOffset;
                    await Check(read,(_,buf) => stream.ReadAsync(buf,token));
                }
            }
        } finally { ArrayPool<byte>.Shared.Return(buffer); }
        if (catalogRoot != null) {
            foreach (var root in roots.Values) SafePaths.Separate(root,catalogRoot);
            using var guard = Media.Lock(catalogRoot,".ltexp-history-lock");
            string name = $"{backup.Manifest.BatchId:N}-{Guid.NewGuid():N}.ltexp-verification";
            Media.Atomic(SafePaths.Child(catalogRoot,name),JsonSerializer.SerializeToUtf8Bytes(new {version=1,batchId=backup.Manifest.BatchId,backup.MarkerSha256,verifiedUtc=DateTimeOffset.UtcNow,streams=verified}));
        }
        Console.WriteLine($"Verified {verified.Count} data stream(s) against the committed manifest.");

        async ValueTask Check(RestoreRead item, Func<long,Memory<byte>,ValueTask<int>> read)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long position = 0;
            while(position < item.Stream.Length) {
                token.ThrowIfCancellationRequested();
                int wanted = (int)Math.Min(buffer.Length,item.Stream.Length-position);
                int count = await read(position,buffer.AsMemory(0,wanted));
                if (count <= 0 || count > wanted) throw new EndOfStreamException(item.Path);
                hash.AppendData(buffer,0,count);
                position += count;
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(item.Stream.Sha256,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"Verification failed for {item.Path} [{item.Stream.Name}]");
            verified.Add(new {item.Path,item.VersionId,item.Stream.Name,item.Stream.Length,item.Stream.Sha256,item.Stream.Location.VolumeId});
        }
    }
}
