using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using LTEXP.Archive.Planning;
using LTEXP.Archive.Writing;
namespace LTEXP.Cli;

internal static class Media
{
    public static DirectoryArchiveVolume Open(string path, bool initialize)
    {
        SafePaths.NoLinks(path);
        string identity = SafePaths.Child(path, ".ltexp-volume-id");
        if (File.Exists(identity)) return new(Guid.ParseExact(File.ReadAllText(identity), "D"), path);
        if (!initialize || Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
            throw new IOException($"Expected a known LTEXP directory volume or an empty directory: {path}");
        return new(Guid.NewGuid(), path);
    }
    public static FileStream Lock(string root, string name)
    {
        SafePaths.NoLinks(root);
        Directory.CreateDirectory(root);
        string path = SafePaths.Child(root,name);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    public static void Atomic(string path, byte[] data)
    {
        SafePaths.NoLinks(path);
        if (File.Exists(path)) {
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(data)) throw new IOException($"Conflicting record: {path}");
            return;
        }
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".partial";
        try {
            using (var file = new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)) { file.Write(data); file.Flush(true); }
            File.Move(tmp,path);
        } finally { File.Delete(tmp); }
    }
}

internal sealed record CatalogRecord(byte[] Manifest, byte[] Marker, byte[] VolumeManifest, IndexReceipt Index)
{
    internal CompletedBackup Open()
    {
        var completed = CompletedBackup.OpenFromIndex(Manifest, Marker, Index);
        completed.VerifyVolumeManifest(VolumeManifest);
        return completed;
    }
    internal static CatalogRecord ReadDirectory(string root, Guid batch)
    {
        var media = Media.Open(root, false);
        string a = ManifestCodec.BackupPath(batch), b = ManifestCodec.CompletionPath(batch), c = ManifestCodec.VolumePath(batch);
        byte[] Read(string rel) => File.ReadAllBytes(SafePaths.Child(root,rel.TrimStart('/')));
        var payload = Read(a); var marker = Read(b); var volume = Read(c);
        var generation = ulong.Parse(File.ReadAllText(SafePaths.Child(root,".ltexp-index-generation")),System.Globalization.CultureInfo.InvariantCulture);
        IndexedObject Obj(string path, byte[] value) => new(path,value.LongLength,ManifestCodec.Sha256(value));
        var doc = new CatalogRecord(payload, marker, volume, new(media.VolumeId, generation, IndexCommitOutcome.PreviouslyVerified,[Obj(a,payload),Obj(b,marker),Obj(c,volume)]));
        doc.Open();
        return doc;
    }
    internal static BackupHistory History(string root)
    {
        var history = new BackupHistory();
        if (Directory.Exists(root)) foreach (var file in Directory.EnumerateFiles(root,"*.ltexp-record")) {
            SafePaths.NoLinks(file);
            var doc = JsonSerializer.Deserialize<CatalogRecord>(File.ReadAllBytes(file)) ?? throw new InvalidDataException(file);
            history.Import(doc.Open());
        }
        return history;
    }
    internal void Save(string root)
    {
        var id = Open().Manifest.BatchId;
        string path=SafePaths.Child(root,id.ToString("N")+".ltexp-record");
        if (File.Exists(path)) {
            var prior = JsonSerializer.Deserialize<CatalogRecord>(File.ReadAllBytes(path));
            if (prior?.Open().MarkerSha256 == Open().MarkerSha256) return;
        }
        Media.Atomic(path,JsonSerializer.SerializeToUtf8Bytes(this));
    }
}
