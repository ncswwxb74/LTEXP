using System.Text.Json;
using LTEXP.Archive.Planning;

namespace LTEXP.Desktop.Core;

internal sealed record CatalogReceipt(byte[] Manifest, byte[] Marker, byte[] VolumeManifest, IndexReceipt Index)
{
    internal CompletedBackup Open()
    {
        var backup = CompletedBackup.OpenFromIndex(Manifest, Marker, Index);
        var volume = backup.VerifyVolumeManifest(VolumeManifest);
        if (volume.VolumeId != backup.Marker.VolumeId ||
            Index.Objects.Single(item => item.TapePath == ManifestCodec.VolumePath(backup.Manifest.BatchId)).Length != VolumeManifest.LongLength)
            throw new InvalidDataException("The indexed completion volume manifest differs from the receipt.");
        return backup;
    }
}

internal sealed record CatalogEvidence(bool BackedUp, int FileCount, IReadOnlySet<string> VerifiedPaths)
{
    private static readonly JsonSerializerOptions ReceiptJson = new() { PropertyNameCaseInsensitive = true };

    internal static CatalogEvidence Read(ManifestBrowser browser, string history)
    {
        var files = browser.Manifest.Entries.Where(entry => entry.Version is not null).ToArray();
        var roots = new[] { history, Path.GetDirectoryName(browser.Path) ?? "" }
            .Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var completed = browser.Completed;
        foreach (var root in roots)
        {
            if (completed is not null) break;
            var receiptPath = Path.Combine(root, $"{browser.Manifest.BatchId:N}.ltexp-record");
            try
            {
                var receipt = JsonSerializer.Deserialize<CatalogReceipt>(File.ReadAllBytes(receiptPath));
                if (receipt is not null && browser.Bytes.AsSpan().SequenceEqual(receipt.Manifest)) completed = receipt.Open();
            }
            catch (Exception error) when (IsReceiptError(error)) { }
        }
        var verified = new HashSet<ReadbackStream>();
        if (completed is not null)
        {
            foreach (var root in roots)
            foreach (var file in Directory.EnumerateFiles(root, $"{browser.Manifest.BatchId:N}-*.ltexp-verification"))
            {
                try
                {
                    var receipt = JsonSerializer.Deserialize<ReadbackReceipt>(File.ReadAllBytes(file), ReceiptJson);
                    if (receipt is { version: 1, streams: not null } && receipt.batchId == browser.Manifest.BatchId &&
                        receipt.markerSha256 == completed.MarkerSha256)
                        verified.UnionWith(receipt.streams);
                }
                catch (Exception error) when (IsReceiptError(error)) { }
            }
        }
        var paths = files.Where(entry => entry.Version!.Streams.All(stream => verified.Contains(
            new ReadbackStream(entry.Path, entry.Version.Id, stream.Name, stream.Length, stream.Sha256, stream.Location.VolumeId))))
            .Select(entry => entry.Path).ToHashSet(StringComparer.Ordinal);
        return new(completed is not null, files.Length, paths);
    }

    private static bool IsReceiptError(Exception error) => error is IOException or UnauthorizedAccessException or
        JsonException or InvalidDataException or InvalidOperationException or ArgumentException;

    private sealed record ReadbackReceipt(int version, Guid batchId, string markerSha256, ReadbackStream[] streams);
    private sealed record ReadbackStream(string Path, string VersionId, string Name, long Length, string Sha256, Guid VolumeId);
}
