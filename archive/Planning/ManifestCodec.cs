using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace LTEXP.Archive.Planning;

public static class ManifestCodec
{
    public const int CurrentVersion = 1;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { RequireProperties } }
    };

    public static byte[] Encode(BackupManifest manifest) => EncodeRecord("backup", manifest, Validate);
    public static byte[] Encode(VolumeManifest manifest) => EncodeRecord("volume", manifest, Validate);
    public static byte[] Encode(CompletionMarker marker) => EncodeRecord("completion", marker, Validate);
    public static BackupManifest DecodeBackup(ReadOnlyMemory<byte> utf8) => Decode<BackupManifest>(utf8, "backup", Validate);
    public static VolumeManifest DecodeVolume(ReadOnlyMemory<byte> utf8) => Decode<VolumeManifest>(utf8, "volume", Validate);
    public static CompletionMarker DecodeCompletion(ReadOnlyMemory<byte> utf8) => Decode<CompletionMarker>(utf8, "completion", Validate);
    public static string Sha256(ReadOnlySpan<byte> utf8) => Ids.Hash(utf8);
    public static string BackupPath(Guid batch) => $"/LTEXP/{batch:N}/manifest.json";
    public static string CompletionPath(Guid batch) => $"/LTEXP/{batch:N}/complete.json";
    public static string VolumePath(Guid batch) => $"/LTEXP/{batch:N}/volume.json";

    // Bind resumable checkpoints to the normalized scan and fixed write-unit boundaries.
    internal static string PlanFingerprint(BackupPlan plan) => Sha256(JsonSerializer.SerializeToUtf8Bytes(new
    {
        formatVersion = CurrentVersion,
        plan.BatchId, plan.Scope, plan.Mode, plan.Layout, plan.Comparison, plan.BaselineBatchId, plan.PreviousBatchId,
        plan.Source, plan.Units,
        reused = plan.Reused.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new { pair.Key, pair.Value })
    }, Json));

    private sealed record Envelope<T>(string Kind, T Record);

    private static void RequireProperties(JsonTypeInfo type)
    {
        if (type.Kind != JsonTypeInfoKind.Object || type.Type.Assembly != typeof(ManifestCodec).Assembly) return;
        foreach (var property in type.Properties)
            if (property.Set is not null) property.IsRequired = true;
    }

    private static byte[] EncodeRecord<T>(string kind, T value, Action<T> validate)
    {
        ArgumentNullException.ThrowIfNull(value);
        validate(value);
        return JsonSerializer.SerializeToUtf8Bytes(new Envelope<T>(kind, value), Json);
    }

    private static T Decode<T>(ReadOnlyMemory<byte> bytes, string kind, Action<T> validate)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            UniqueFields(document.RootElement);
            var envelope = document.RootElement.Deserialize<Envelope<T>>(Json);
            Rules.Require(envelope is not null && envelope.Kind == kind && envelope.Record is not null,
                $"Expected a {kind} manifest record.");
            validate(envelope!.Record);
            return envelope.Record;
        }
        catch (Exception e) when (e is JsonException or ArgumentException or OverflowException)
        {
            throw new InvalidDataException($"Malformed {kind} manifest record.", e);
        }
    }

    private static void UniqueFields(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                Rules.Require(keys.Add(property.Name), $"Duplicate manifest property: {property.Name}");
                UniqueFields(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) UniqueFields(item);
    }

    private static void Version(int version) => Rules.Require(version == CurrentVersion,
        $"Unsupported manifest format version: {version}");

    internal static void Validate(BackupScope scope)
    {
        Rules.Require(scope is not null && !scope.Selection.IsDefault, "Missing scope.");
        var canonical = BackupScope.Create(scope!.SourceKey, scope.Selection);
        Rules.Require(scope.Id == canonical.Id && scope.Selection.SequenceEqual(canonical.Selection), "Invalid scope identity.");
    }

    internal static void Validate(BackupManifest manifest)
    {
        Version(manifest.FormatVersion);
        Rules.Id(manifest.BatchId);
        Rules.Id(manifest.CompletionVolumeId);
        Validate(manifest.Scope);
        Rules.Require(Enum.IsDefined(manifest.Mode) && Enum.IsDefined(manifest.Layout) && Enum.IsDefined(manifest.Comparison),
            "Invalid backup mode, layout or comparison.");
        Rules.Require(manifest.PreviousBatchId != Guid.Empty && manifest.PreviousBatchId != manifest.BatchId &&
            manifest.BaselineBatchId != Guid.Empty && manifest.BaselineBatchId != manifest.BatchId, "Invalid batch ancestry.");
        Rules.Require(manifest.Mode switch
        {
            BackupMode.Full => manifest.BaselineBatchId is null,
            BackupMode.Incremental => manifest.BaselineBatchId is not null && manifest.BaselineBatchId == manifest.PreviousBatchId,
            BackupMode.Differential => manifest.BaselineBatchId is not null && manifest.PreviousBatchId is not null,
            _ => false
        }, "Invalid baseline for backup mode.");
        Rules.Require(!manifest.Entries.IsDefault && manifest.Entries.All(e => e is not null), "Missing tree.");
        foreach (var entry in manifest.Entries)
        {
            Rules.EntryFields(entry.Path, entry.Kind, entry.Times, entry.LinkTarget, entry.SkipReason);
            Rules.Require((entry.Kind == EntryKind.File) == (entry.Version is not null), "Invalid file version field.");
            if (entry.Version is { } version)
            {
                ValidateVersion(entry.Path, version);
                bool current = version.WrittenInBatch == manifest.BatchId;
                Rules.Require((manifest.Mode != BackupMode.Full || current) &&
                    (!current || version.Streams[0].Location.Layout == manifest.Layout), "Invalid file version for this batch.");
            }
        }
        Rules.Tree(manifest.Entries.Select(e => (e.Path, e.Kind)));
        Rules.ScopePaths(manifest.Scope, manifest.Entries.Select(e => (e.Path, e.Kind)));
        ValidateLocations(manifest.Entries.Where(e => e.Version is not null).Select(e => e.Version!));
    }

    internal static void ValidateVersion(string path, FileVersion version)
    {
        Rules.Id(version.WrittenInBatch);
        Rules.Require(version.Id == Ids.File(version.WrittenInBatch, path), "Invalid file version identity.");
        Rules.Streams(version.Streams, s => s.Name, s => s.Length);
        foreach (var stream in version.Streams)
            Rules.Require(Rules.IsHash(stream.Sha256) && stream.Location is not null, "Missing checksum or data location.");
        var first = version.Streams[0].Location;
        foreach (var stream in version.Streams)
        {
            var loc = stream.Location;
            Rules.Id(loc.VolumeId);
            Rules.Id(loc.UnitId);
            Rules.Require(loc.VolumeId == first.VolumeId && loc.UnitId == first.UnitId && loc.Layout == first.Layout &&
                loc.Length == stream.Length && loc.DataOffset >= 0 && loc.DataOffset <= long.MaxValue - loc.Length,
                "A file and its streams must occupy a single unit on one volume.");
            string payload = StoragePaths.Payload(path, version.Id, stream.Name);
            Rules.Require(loc.Layout switch
            {
                ArchiveLayout.PaxTar => loc.MemberPath == payload && loc.DataOffset >= 512 && loc.DataOffset % 512 == 0 &&
                    loc.TapePath == StoragePaths.Tar(version.WrittenInBatch, loc.UnitId),
                ArchiveLayout.LooseFiles => loc.MemberPath is null && loc.DataOffset == 0 &&
                    loc.UnitId == Ids.Unit(version.WrittenInBatch, loc.Layout, path) &&
                    loc.TapePath == StoragePaths.Loose(version.WrittenInBatch, payload),
                _ => false
            }, "Invalid storage path or member range.");
        }
    }

    private static void ValidateLocations(IEnumerable<FileVersion> versions)
    {
        foreach (var unit in versions.SelectMany(v => v.Streams).Select(s => s.Location).GroupBy(l => l.UnitId))
        {
            var first = unit.First();
            Rules.Require(unit.All(l => l.VolumeId == first.VolumeId && l.Layout == first.Layout), "A write unit spans volumes or layouts.");
            if (first.Layout != ArchiveLayout.PaxTar) continue;
            long minimumNextDataOffset = 0;
            foreach (var location in unit.OrderBy(l => l.DataOffset))
            {
                Rules.Require(location.TapePath == first.TapePath && location.DataOffset >= minimumNextDataOffset,
                    "Overlapping TAR members.");
                long end = checked(location.DataOffset + location.Length);
                minimumNextDataOffset = checked(end + (512 - end % 512) % 512 + 512);
            }
        }
    }

    internal static void Validate(VolumeManifest manifest)
    {
        Version(manifest.FormatVersion);
        Rules.Id(manifest.BatchId);
        Rules.Id(manifest.VolumeId);
        Rules.Require(Rules.IsHash(manifest.PlanSha256), "Missing write plan fingerprint.");
        Rules.Require(!manifest.Units.IsDefault && manifest.Units.All(u => u is not null), "Missing volume unit inventory.");
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var units = new HashSet<Guid>();
        foreach (var unit in manifest.Units)
        {
            Rules.Id(unit.UnitId);
            Rules.Require(units.Add(unit.UnitId) && unit.StoredBytes >= 0 && !unit.Files.IsDefaultOrEmpty &&
                unit.Files.All(f => f is not null), "Invalid volume unit.");
            long payloadBytes = 0;
            ArchiveLayout? layout = null;
            foreach (var file in unit.Files)
            {
                Rules.Path(file.Path);
                Rules.Require(paths.Add(file.Path) && file.Version is not null && file.Version.WrittenInBatch == manifest.BatchId,
                    "Invalid committed file.");
                ValidateVersion(file.Path, file.Version!);
                foreach (var stream in file.Version!.Streams)
                {
                    var loc = stream.Location;
                    layout ??= loc.Layout;
                    Rules.Require(loc.VolumeId == manifest.VolumeId && loc.UnitId == unit.UnitId && loc.Layout == layout &&
                        loc.DataOffset + loc.Length <= unit.StoredBytes, "Data location outside committed unit.");
                    if (layout == ArchiveLayout.LooseFiles) payloadBytes = checked(payloadBytes + loc.Length);
                    else
                    {
                        long end = loc.DataOffset + loc.Length;
                        long tail = 1024 + (512 - end % 512) % 512;
                        Rules.Require(unit.StoredBytes - end >= tail, "TAR member overlaps the end of the archive.");
                    }
                }
            }
            Rules.Require(layout == ArchiveLayout.LooseFiles ? unit.Files.Length == 1 && payloadBytes == unit.StoredBytes
                : unit.StoredBytes % 512 == 0 && unit.UnitId == Ids.Unit(manifest.BatchId, ArchiveLayout.PaxTar, unit.Files[0].Path),
                "Invalid unit byte count or identity.");
        }
        ValidateLocations(manifest.Units.SelectMany(u => u.Files).Select(f => f.Version));
    }

    internal static void Validate(CompletionMarker marker)
    {
        Version(marker.FormatVersion);
        Rules.Id(marker.BatchId);
        Rules.Id(marker.VolumeId);
        Rules.Require(Rules.IsHash(marker.ManifestSha256) && !marker.VolumeSeals.IsDefaultOrEmpty &&
            marker.VolumeSeals.All(s => s is not null && s.VolumeId != Guid.Empty && s.IndexGeneration > 0 && IsSeal(s)) &&
            marker.VolumeSeals.Select(s => s.VolumeId).Distinct().Count() == marker.VolumeSeals.Length &&
            marker.VolumeSeals.Any(s => s.VolumeId == marker.VolumeId), "Invalid completion marker.");
    }

    private static bool IsSeal(VolumeSeal seal) => Rules.IsHash(seal.ManifestSha256);
}

internal static class StoragePaths
{
    public static string Payload(string path, string version, string stream) => stream == ""
        ? $"files/{path}" : $"streams/{version}/{Ids.Hash(stream)}";
    public static string Loose(Guid batch, string payload) => $"/LTEXP/{batch:N}/{payload}";
    public static string Tar(Guid batch, Guid unit) => $"/LTEXP/{batch:N}/packs/{unit:N}.tar";
}



