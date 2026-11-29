using LTEXP.Archive.Planning;
using System.Text.Json;

namespace LTEXP.Desktop.Core;

internal sealed record DragEntry(string ManifestPath, string ShellName, bool IsDirectory, long Size, long StagedBytes, FileTimes? Times, ulong? FileUid = null);

internal sealed class ManifestBrowser
{
    public string Path { get; }
    public BackupManifest Manifest { get; }
    public byte[] Bytes { get; }
    public TapeIndex Index { get; }
    public CompletedBackup? Completed { get; }

    public ManifestBrowser(string path)
    {
        Path = path;
        Bytes = File.ReadAllBytes(path);
        if (path.EndsWith(".ltexp-record", StringComparison.OrdinalIgnoreCase))
        {
            var receipt = JsonSerializer.Deserialize<CatalogReceipt>(Bytes);
            if (receipt is not { Manifest: not null, Marker: not null, VolumeManifest: not null, Index: not null })
                throw new InvalidDataException("The backup receipt is incomplete.");
            Completed = receipt.Open();
            Manifest = Completed.Manifest;
        }
        else Manifest = ManifestCodec.DecodeBackup(Bytes);
        var indexEntries = new List<IndexEntry>();
        var children = Manifest.Entries.Where(entry => entry.Path != "").ToLookup(entry => Parent(entry.Path), StringComparer.Ordinal);
        var root = new IndexEntry("", "/", true, null, "", ReadChildren("", 0));
        Index = new TapeIndex("Backup manifest", Manifest.BatchId.ToString(), "—", root, indexEntries);

        IReadOnlyList<IndexEntry> ReadChildren(string parent, int depth)
        {
            if (depth > 512) throw new InvalidDataException("The manifest exceeds 512 directory levels.");
            var result = new List<IndexEntry>();
            foreach (var entry in children[parent].OrderBy(entry => entry.Kind != EntryKind.Directory)
                .ThenBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase))
            {
                bool directory = entry.Kind == EntryKind.Directory;
                var node = new IndexEntry(Leaf(entry.Path), "/" + entry.Path, directory,
                    entry.Version?.Streams.First(stream => stream.Name == "").Length,
                    entry.Times is { } times ? DateTime.FromFileTimeUtc(times.Modified).ToString("u") : "",
                    directory ? ReadChildren(entry.Path, depth + 1) : []);
                result.Add(node);
                indexEntries.Add(node);
            }
            return result;
        }
    }

    public IReadOnlyList<DragEntry> SelectForExplorer(IEnumerable<string> selected) => ExplorerSelection.Create(selected,
        Manifest.Entries.Where(entry => entry.Path.Length > 0).Select(entry => new ExplorerSelection.Source(entry.Path,
            entry.Kind == EntryKind.Directory, entry.Version?.Streams.First(stream => stream.Name == "").Length,
            entry.Version?.Streams.Sum(stream => stream.Length), entry.Times,
            entry.Kind is EntryKind.File or EntryKind.Directory, null)));

    public static string Parent(string path) => path.LastIndexOf('/') is int slash && slash >= 0 ? path[..slash] : "";

    private static string Leaf(string path) => path[(path.LastIndexOf('/') + 1)..];

}
