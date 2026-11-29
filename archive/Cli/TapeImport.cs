using LTEXP.Archive.Planning;
using LTEXP.Restore;
namespace LTEXP.Cli;

internal static class TapeImport
{
    public static async Task Run(Arguments args, CancellationToken token)
    {
        string device = args.Required("--device");
        string history = args.Required("--history");
        Guid? requested = args.Optional("--batch") is string id ? Guid.Parse(id) : null;
        await using var tape = await TapeJob.OpenNativeAsync(device, token);
        using var guard = Media.Lock(history, ".ltexp-history-lock");
        var found = 0;
        foreach (var file in tape.Index.Files.Values.OrderBy(f => f.Path, StringComparer.Ordinal)) {
            token.ThrowIfCancellationRequested();
            var parts = file.Path.Split('/');
            if (parts.Length != 4 || parts[0] != "" || parts[1] != "LTEXP" || parts[3] != "complete.json" || !Guid.TryParseExact(parts[2], "N", out var batch) || (requested.HasValue && requested != batch)) continue;
            string a = ManifestCodec.BackupPath(batch), b = ManifestCodec.CompletionPath(batch), c = ManifestCodec.VolumePath(batch);
            var manifest = await Read(tape, a, token);
            var marker = await Read(tape, b, token);
            var volume = await Read(tape, c, token);
            var index = new IndexReceipt(tape.Index.Version.VolumeUuid, tape.Index.Version.Generation, IndexCommitOutcome.PreviouslyVerified,
                [Item(a,manifest),Item(b,marker),Item(c,volume)]);
            new CatalogRecord(manifest,marker,volume,index).Save(history);
            Console.WriteLine($"Imported {batch:D} from {index.VolumeId:D} generation {index.Generation}.");
            found++;
        }
        if (found == 0) throw new InvalidDataException("The current LTFS index contains no matching completed batch.");
    }
    private static IndexedObject Item(string path,byte[] data) => new(path,data.LongLength,ManifestCodec.Sha256(data));
    private static async Task<byte[]> Read(TapeJob.ITapeSession tape,string path,CancellationToken token)
    {
        if (!tape.Index.Files.TryGetValue(path,out var file) || file.IsSymbolicLink || file.Length <= 0 || file.Length > 256L * 1024 * 1024) throw new InvalidDataException($"Missing or oversized catalog metadata: {path}");
        var bytes = new byte[checked((int)file.Length)];
        int pos = 0;
        while (pos < bytes.Length) {
            int want = Math.Min(1024*1024, bytes.Length-pos);
            int count = await tape.ReadAsync(path,pos,bytes.AsMemory(pos,want),token);
            if (count <= 0 || count > want) throw new EndOfStreamException(path);
            pos += count;
        }
        return bytes;
    }
}
