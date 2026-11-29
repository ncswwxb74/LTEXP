using System.Collections.Immutable;
using System.Formats.Tar;
using System.Text;
using LTEXP.Archive.Planning;

var tests = new (string Name, Action Run)[]
{
    ("All six combinations and three historical snapshots", SixModes),
    ("A/B full, C incremental, rebuild and selected restore", MultipleVolumes),
    ("Strict, quick, ADS, skips, metadata and source rechecks", Changes),
    ("Scope identity and independent histories", Scopes),
    ("Write, resume, cancellation and commit gates", CommitGates),
    ("Manifests reject malformed records and mismatched evidence", InvalidRecords),
    ("Pack boundaries, reserves, unplaced entries and 64-bit sizes", Placement)
};
int failed = 0;
foreach (var (name, run) in tests)
{
    try { run(); Console.WriteLine($"PASS {name}"); }
    catch (Exception e) { failed++; Console.Error.WriteLine($"FAIL {name}\n{e}"); }
}
Console.WriteLine($"{tests.Length - failed}/{tests.Length} scenarios passed.");
return failed == 0 ? 0 : 1;

static void SixModes()
{
    foreach (var layout in Enum.GetValues<ArchiveLayout>())
    {
        var history = new BackupHistory();
        var scope = BackupScope.Create("root", [""]);
        var tape = new FixtureTape();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var first = Snap(Dir(""), Dir("data"), Dir("empty"), File("data/note", "aaa", "stream"), File("deleted", "old"));
        var second = Snap(Dir(""), Dir("data"), Dir("empty"), File("data/note", "bbb", "stream"), File("new", "new"));
        var third = Snap(Dir(""), Dir("data"), Dir("empty"), File("data/note", "bbb", "stream"), File("new", "new"), File("zero", ""));
        var full = tape.Finish(Plan(first, history, scope, BackupMode.Full, layout, a), history, first, a);
        var inc = Plan(second, history, scope, BackupMode.Incremental, layout, b);
        Equal(full.Manifest.BatchId, inc.BaselineBatchId);
        Equal(ChangeKind.Deleted, inc.Changes.Single(e => e.Path == "deleted").Change);
        var incremental = tape.Finish(inc, history, second, b);
        var diff = Plan(third, history, scope, BackupMode.Differential, layout, c);
        Equal(full.Manifest.BatchId, diff.BaselineBatchId);
        Equal(incremental.Manifest.BatchId, diff.PreviousBatchId);
        Check(diff.Units.SelectMany(u => u.Files).Any(f => f.Path == "data/note"));
        var differential = tape.Finish(diff, history, third, c);
        foreach (var (completed, snapshot) in new[] { (full, first), (incremental, second), (differential, third) })
            tape.CheckRestore(completed, snapshot);
        var versions = new[] { full, incremental, differential }.Select(x => x.Manifest.Entries.Single(e => e.Path == "data/note").Version!.Id);
        Equal(3, versions.Distinct().Count());
        var imported = new BackupHistory();
        imported.Import(differential);
        imported.Import(full);
        imported.Import(incremental);
        Equal(differential.Manifest.BatchId, imported.ForScope(scope).Latest!.BatchId);
        Equal(full.Manifest.BatchId, imported.ForScope(scope).LatestFull!.BatchId);
    }
}

static void MultipleVolumes()
{
    var scope = BackupScope.Create("archive", [""]);
    var tape = new FixtureTape();
    var history = new BackupHistory();
    Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
    var snapshot = Snap(Dir(""), Dir("a"), Dir("b"), Dir("empty"), File("a/old", "aaa"), File("b/old", "bbb"));
    var budgets = new[] { new VolumeBudget(a, 1700, 160), new VolumeBudget(b, 1700, 160) };
    var fullPlan = BackupPlanner.Plan(Guid.NewGuid(), scope, BackupMode.Full, ArchiveLayout.LooseFiles,
        ComparisonMode.Strict, snapshot.Entries, history, budgets.Select(v => v with { AvailableBytes = 163 }));
    SetEqual([a, b], fullPlan.Placement.WriteVolumes);
    Equal(1, fullPlan.Placement.EstimatedVolumeChanges);
    tape.Finish(fullPlan, history, snapshot, b, fullPlan.Placement.Assignments.Select(x => x.VolumeId!.Value).ToArray());
    var update = Snap(snapshot.Entries.Append(File("a/latest", "latest", "ads")).ToArray());
    var inc = Plan(update, history, scope, BackupMode.Incremental, ArchiveLayout.PaxTar, c);
    SetEqual([a, b], inc.HistoricalVolumes);
    SetEqual([c], inc.Placement.WriteVolumes);
    var completed = tape.Finish(inc, history, update, c);
    var reconstructed = tape.Open(completed.Manifest.BatchId, c);
    Equal(c, reconstructed.VerifyVolumeManifest(tape.VolumeBytes(completed.Manifest.BatchId, c)).VolumeId);
    Throws<InvalidDataException>(() => reconstructed.VerifyVolumeManifest(tape.VolumeBytes(fullPlan.BatchId, a)));
    var freshHistory = new BackupHistory();
    freshHistory.Import(reconstructed);
    Equal(reconstructed.Manifest.BatchId, freshHistory.ForScope(scope).Latest!.BatchId);
    var restore = RestorePlanner.Plan(reconstructed, availableVolumes: [c]);
    SetEqual([a, b, c], restore.Volumes.Select(v => v.VolumeId));
    SetEqual([a, b], restore.MissingVolumes);
    SetEqual(["a/old", "b/old"], restore.UnavailableFiles);
    var selected = RestorePlanner.Plan(reconstructed, ["a/latest", "missing"], [c]);
    SetEqual([c], selected.Volumes.Select(v => v.VolumeId));
    SetEqual(["missing"], selected.MissingPaths);
    SetEqual(["", "a", "a/latest"], selected.Entries.Select(e => e.Path));
    Check(restore.DirectoryCreationOrder[0].Path == "" && restore.DirectoryTimeOrder[^1].Path == "");
    tape.CheckRestore(reconstructed, update);
}

static void Changes()
{
    var tape = new FixtureTape();
    var history = new BackupHistory();
    var volume = Guid.NewGuid();
    var scope = BackupScope.Create("root", [""]);
    var root = Dir("");
    var unicode = File("\u6587\u4ef6", "abc", "one");
    var link = new SourceEntry("link", EntryKind.Junction, Times(), LinkTarget: @"C:\original");
    var hard = File("hard", "x") with { HardLinkCount = 2 };
    var initial = Snap(root, unicode, hard, link);
    var full = tape.Finish(Plan(initial, history, scope, BackupMode.Full, ArchiveLayout.PaxTar, volume), history, initial, volume);
    Equal("multipleHardLinks", full.Manifest.Entries.Single(e => e.Path == "hard").SkipReason);
    Equal(link.LinkTarget, full.Manifest.Entries.Single(e => e.Path == "link").LinkTarget);
    var equalSize = Snap(root, File(unicode.Path, "xyz", "one"), hard, link);
    var quickInput = equalSize.Entries.Select(e => e.Kind == EntryKind.File
        ? e with { Streams = e.Streams.Select(s => s with { Sha256 = null }).ToImmutableArray() } : e);
    var quick = BackupPlanner.Plan(Guid.NewGuid(), scope, BackupMode.Incremental, ArchiveLayout.LooseFiles,
        ComparisonMode.Quick, quickInput, history, [Budget(volume)]);
    Equal(0, quick.Units.Length);
    var strict = Plan(equalSize, history, scope, BackupMode.Incremental, ArchiveLayout.LooseFiles, volume);
    Equal(1, strict.Units.Length);
    var streamEdit = Snap(root, File(unicode.Path, "abc", "two"), hard, link);
    Equal(1, Plan(streamEdit, history, scope, BackupMode.Incremental, ArchiveLayout.LooseFiles, volume).Units.Length);
    var timeEdit = Snap(root, unicode with { Times = Times(5) }, hard, link);
    var metadata = Plan(timeEdit, history, scope, BackupMode.Incremental, ArchiveLayout.LooseFiles, volume);
    Equal(ChangeKind.MetadataChanged, metadata.Changes.Single(e => e.Path == unicode.Path).Change);
    Equal(0, metadata.Units.Length);
    SetEqual([unicode.Path], metadata.FindSourceChanges(equalSize.Entries));
    var updated = tape.Finish(metadata, history, timeEdit, volume);
    tape.CheckRestore(updated, timeEdit);
}

static void Scopes()
{
    var history = new BackupHistory();
    var tape = new FixtureTape();
    var volume = Guid.NewGuid();
    var whole = BackupScope.Create("root", ["d/f", ""]);
    var subset = BackupScope.Create("root", ["d", "d/f", "d"]);
    Equal(BackupScope.Create("root", ["d"]).Id, subset.Id);
    Check(whole.Id != subset.Id && subset.Id != BackupScope.Create("another-root", ["d"]).Id);
    var snapshot = Snap(Dir(""), Dir("d"), File("d/f", "f"));
    var a = tape.Finish(Plan(snapshot, history, whole, BackupMode.Full, ArchiveLayout.LooseFiles, volume), history, snapshot, volume);
    var missing = Plan(snapshot, history, subset, BackupMode.Differential, ArchiveLayout.LooseFiles, volume);
    Check(missing.RequiredFull);
    Throws<InvalidDataException>(() => new BackupCommitSession(missing, history));
    Throws<InvalidDataException>(() => Plan(Snap(Dir(""), Dir("d"), File("other", "x")), history, subset, BackupMode.Full, ArchiveLayout.LooseFiles, volume));
    var b = tape.Finish(Plan(snapshot, history, subset, BackupMode.Full, ArchiveLayout.LooseFiles, volume), history, snapshot, volume);
    Equal(a.Manifest.BatchId, history.ForScope(whole).Latest!.BatchId);
    Equal(b.Manifest.BatchId, history.ForScope(subset).Latest!.BatchId);
}

static void CommitGates()
{
    var history = new BackupHistory();
    var tape = new FixtureTape();
    var a = Guid.NewGuid();
    var b = Guid.NewGuid();
    var scope = BackupScope.Create("root", [""]);
    var initial = Snap(Dir(""), File("first", "x"), File("second", "y"));
    var plan = Plan(initial, history, scope, BackupMode.Full, ArchiveLayout.LooseFiles, a);
    var stalePlan = Plan(initial, history, scope, BackupMode.Full, ArchiveLayout.LooseFiles, a);
    byte[] bytes;
    IndexReceipt checkpointIndex;
    using (var interrupted = new BackupCommitSession(plan, history))
    {
        Throws<InvalidDataException>(() => new BackupCommitSession(plan, history));
        Throws<InvalidDataException>(() => interrupted.PrepareCompletion(a, initial.Entries));
        var receipt = tape.Write(plan.Units[0], a, initial);
        var badFile = receipt.Files[0] with { AfterWrite = File("first", "z") };
        Throws<SourceChangedException>(() => interrupted.Stage(receipt with { Files = [badFile] }));
        interrupted.Stage(receipt);
        var checkpoint = interrupted.PrepareVolume(a);
        bytes = ManifestCodec.Encode(checkpoint);
        checkpointIndex = tape.Checkpoint(checkpoint);
        Throws<InvalidDataException>(() => interrupted.ConfirmVolume(a, checkpointIndex with { VolumeId = b }));
        Throws<InvalidDataException>(() => interrupted.ConfirmVolume(a, checkpointIndex with { Outcome = IndexCommitOutcome.Uncertain }));
        interrupted.ConfirmVolume(a, checkpointIndex);
        interrupted.Stage(tape.Write(plan.Units[1], a, initial));
        interrupted.DiscardStaged();
        Equal(1, interrupted.CommittedUnitCount);
        Equal(plan.Units[1].Id, interrupted.NextUnit!.Id);
    }
    Check(history.ForScope(scope).Latest is null);
    var editedScan = Snap(Dir(""), File("first", "q"), File("second", "y"));
    var editedPlan = BackupPlanner.Plan(plan.BatchId, scope, plan.Mode, plan.Layout, plan.Comparison,
        editedScan.Entries, history, [Budget(a)]);
    using (var wrongPlan = new BackupCommitSession(editedPlan, history))
        Throws<InvalidDataException>(() => wrongPlan.ResumeVolume(bytes, checkpointIndex));
    using var resumed = new BackupCommitSession(plan, history);
    resumed.ResumeVolume(bytes, checkpointIndex with { Outcome = IndexCommitOutcome.PreviouslyVerified });
    Equal(1, resumed.CommittedUnitCount);
    Equal(b, resumed.EstimateRemaining([Budget(b)]).Assignments.Single().VolumeId);
    resumed.Stage(tape.Write(resumed.NextUnit!, b, initial));
    var volume = resumed.PrepareVolume(b);
    var bIndex = tape.Checkpoint(volume);
    resumed.ConfirmVolume(b, bIndex);
    Throws<SourceChangedException>(() => resumed.PrepareCompletion(b, Snap(Dir(""), File("first", "x"), File("second", "z")).Entries));
    var draft = resumed.PrepareCompletion(b, initial.Entries);
    var index = tape.Publish(draft);
    Throws<InvalidDataException>(() => resumed.ConfirmCompletion(index with { Generation = bIndex.Generation }));
    Throws<InvalidDataException>(() => resumed.ConfirmCompletion(index with { Outcome = IndexCommitOutcome.Failed }));
    Throws<InvalidDataException>(() => resumed.ConfirmCompletion(index with { Objects = index.Objects.RemoveAll(o => o.TapePath == ManifestCodec.CompletionPath(plan.BatchId)) }));
    Check(history.ForScope(scope).Latest is null);
    var completed = resumed.ConfirmCompletion(index);
    Equal(completed.Manifest.BatchId, history.ForScope(scope).Latest!.BatchId);
    Throws<InvalidDataException>(() => new BackupCommitSession(stalePlan, history));
    tape.CheckRestore(completed, initial);
}

static void InvalidRecords()
{
    var tape = new FixtureTape();
    var history = new BackupHistory();
    var scope = BackupScope.Create("root", [""]);
    var volume = Guid.NewGuid();
    var snapshot = Snap(Dir(""), File("name", "x"));
    var completed = tape.Finish(Plan(snapshot, history, scope, BackupMode.Full, ArchiveLayout.PaxTar, volume), history, snapshot, volume);
    var manifest = completed.Manifest;
    var bytes = ManifestCodec.Encode(manifest);
    Check(bytes.AsSpan().SequenceEqual(ManifestCodec.Encode(ManifestCodec.DecodeBackup(bytes))));
    var json = Encoding.UTF8.GetString(bytes);
    Throws<InvalidDataException>(() => ManifestCodec.DecodeBackup(Encoding.UTF8.GetBytes(json.Replace("\"formatVersion\":1", "\"formatVersion\":9"))));
    Throws<InvalidDataException>(() => ManifestCodec.DecodeBackup(Encoding.UTF8.GetBytes(json.Replace("\"formatVersion\":1", "\"formatVersion\":1,\"formatVersion\":1"))));
    Throws<InvalidDataException>(() => ManifestCodec.DecodeBackup(Encoding.UTF8.GetBytes(json.Replace(",\"baselineBatchId\":null", ""))));
    Throws<InvalidDataException>(() => ManifestCodec.DecodeVolume(bytes));
    Throws<InvalidDataException>(() => ManifestCodec.Encode(manifest with { Entries = manifest.Entries.RemoveAt(0) }));
    Throws<InvalidDataException>(() => ManifestCodec.Encode(manifest with { Entries = manifest.Entries.Add(new("../escape", EntryKind.Directory, Times())) }));
    Throws<InvalidDataException>(() => CompletedBackup.OpenFromIndex(bytes, ManifestCodec.Encode(completed.Marker), tape.CurrentIndex(volume) with { VolumeId = Guid.NewGuid() }));
    Throws<InvalidDataException>(() => CompletedBackup.OpenFromIndex(bytes.Concat(new byte[] { 32 }).ToArray(), ManifestCodec.Encode(completed.Marker), tape.CurrentIndex(volume)));
}

static void Placement()
{
    var scope = BackupScope.Create("root", [""]);
    var a = Guid.NewGuid();
    var b = Guid.NewGuid();
    var input = Snap(Dir(""), Dir("d"), File("a", "a", "alt"), File("b", "b"), File("d/c", "c"));
    var options = new PlannerOptions(TargetPackBytes: 1_000_000, MaxPackMembers: 2, EstimatedPaxHeaderBytes: 512);
    var p = BackupPlanner.Plan(Guid.NewGuid(), scope, BackupMode.Full, ArchiveLayout.PaxTar, ComparisonMode.Strict,
        input.Entries, new BackupHistory(), [new(a, 4096, 1024), new(b, 10000, 1024)], options);
    Equal(3, p.Units.Length);
    Equal(a, p.Placement.Assignments[0].VolumeId);
    Equal(b, p.Placement.Assignments[1].VolumeId);
    Equal(3, p.Placement.IndexCommitPoints.Length);
    var huge = new SourceEntry("large", EntryKind.File, Times(), [new("", 5L << 30, new string('a', 64))]);
    var h = BackupPlanner.Plan(Guid.NewGuid(), scope, BackupMode.Full, ArchiveLayout.PaxTar, ComparisonMode.Strict,
        [Dir(""), huge], new BackupHistory(), [new(a, 4L << 30, 1024)]);
    Check(h.Units[0].EstimatedBytes > uint.MaxValue && h.Placement.Unplaced.Single().ExceedsEverySelectedVolume);
    var moved = h.EstimatePlacement([new(b, 6L << 30, 1024)]);
    Equal(b, moved.Assignments.Single().VolumeId);
    var noVolumes = h.EstimatePlacement([]);
    Check(noVolumes.EstimatedCompletionVolume is null && !noVolumes.Unplaced.Single().ExceedsEverySelectedVolume);
}

static FileTimes Times(long offset = 0) => new(133_900_000_000_000_001 + offset, 133_900_000_000_000_002 + offset, 133_900_000_000_000_003 + offset);
static SourceEntry Dir(string path) => new(path, EntryKind.Directory, Times());
static SourceEntry File(string path, string text, string? ads = null)
{
    var streams = new[] { ("", text), ("metadata", ads) }.Where(x => x.Item2 is not null)
        .Select(x => new SourceStream(x.Item1, Encoding.UTF8.GetByteCount(x.Item2!), ManifestCodec.Sha256(Encoding.UTF8.GetBytes(x.Item2!))));
    var entry = new SourceEntry(path, EntryKind.File, Times(), streams.ToImmutableArray());
    Snapshot.Payloads[entry.Streams[0].Sha256!] = Encoding.UTF8.GetBytes(text);
    if (ads is not null) Snapshot.Payloads[entry.Streams[1].Sha256!] = Encoding.UTF8.GetBytes(ads);
    return entry;
}
static Snapshot Snap(params SourceEntry[] entries) => new(entries);
static VolumeBudget Budget(Guid volume) => new(volume, 1_000_000, 50_000);
static BackupPlan Plan(Snapshot snapshot, BackupHistory history, BackupScope scope, BackupMode mode, ArchiveLayout layout, Guid volume) =>
    BackupPlanner.Plan(Guid.NewGuid(), scope, mode, layout, ComparisonMode.Strict, snapshot.Entries, history, [Budget(volume)]);
static void Check(bool actual) { if (!actual) throw new Exception("Assertion failed."); }
static void Equal<T>(T expected, T actual) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}, got {actual}."); }
static void SetEqual<T>(IEnumerable<T> expected, IEnumerable<T> actual) => Check(expected.ToHashSet().SetEquals(actual));
static void Throws<T>(Action action) where T : Exception
{
    try { action(); } catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}.");
}

sealed record Snapshot(SourceEntry[] Entries)
{
    public static Dictionary<string, byte[]> Payloads { get; } = new(StringComparer.Ordinal);
}

sealed class FixtureTape
{
    private readonly Dictionary<Guid, Dictionary<string, byte[]>> volumes = [];
    private readonly Dictionary<Guid, ulong> generations = [];
    private Dictionary<string, byte[]> Objects(Guid id) => volumes.TryGetValue(id, out var result) ? result : volumes[id] = new(StringComparer.Ordinal);

    public WriteReceipt Write(WriteUnit unit, Guid id, Snapshot snapshot)
    {
        var tape = Objects(id);
        var offsets = new Dictionary<string, long>(StringComparer.Ordinal);
        long storedBytes;
        if (unit.Layout == ArchiveLayout.PaxTar)
        {
            using var tar = new MemoryStream();
            using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
                foreach (var file in unit.Files)
                    foreach (var stream in file.Streams)
                    {
                        using var data = new MemoryStream(Snapshot.Payloads[stream.ExpectedSha256!]);
                        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, stream.StoragePath) { DataStream = data });
                    }
            tape[unit.TarTapePath!] = tar.ToArray();
            storedBytes = tar.Length;
            tar.Position = 0;
            using var reader = new TarReader(tar);
            while (reader.GetNextEntry(copyData: false) is { } entry) offsets.Add(entry.Name, tar.Position - entry.Length - (512 - entry.Length % 512) % 512);
        }
        else
        {
            foreach (var stream in unit.Files.SelectMany(f => f.Streams)) tape[stream.StoragePath] = Snapshot.Payloads[stream.ExpectedSha256!];
            storedBytes = unit.Files.SelectMany(f => f.Streams).Sum(s => s.Length);
        }
        return new(unit.Id, id, storedBytes, unit.Files.Select(file => new WrittenFile(file.Path,
            snapshot.Entries.Single(e => e.Path == file.Path), file.Streams.Select(s =>
                new WrittenStream(s.Name, s.Length, s.ExpectedSha256!, offsets.GetValueOrDefault(s.StoragePath))).ToImmutableArray())).ToImmutableArray());
    }

    public IndexReceipt CurrentIndex(Guid volume) => new(volume, generations[volume], IndexCommitOutcome.Committed,
        Objects(volume).Select(e => new IndexedObject(e.Key, e.Value.LongLength, ManifestCodec.Sha256(e.Value))).ToImmutableArray());

    private IndexReceipt Commit(Guid id)
    {
        generations[id] = generations.GetValueOrDefault(id) + 1;
        return CurrentIndex(id);
    }

    public IndexReceipt Checkpoint(VolumeManifest volume)
    {
        Objects(volume.VolumeId)[ManifestCodec.VolumePath(volume.BatchId)] = ManifestCodec.Encode(volume);
        return Commit(volume.VolumeId);
    }

    public IndexReceipt Publish(CompletionDraft draft)
    {
        var tape = Objects(draft.Marker.VolumeId);
        tape[ManifestCodec.BackupPath(draft.Manifest.BatchId)] = ManifestCodec.Encode(draft.Manifest);
        tape[ManifestCodec.CompletionPath(draft.Manifest.BatchId)] = ManifestCodec.Encode(draft.Marker);
        return Commit(draft.Marker.VolumeId);
    }

    public byte[] VolumeBytes(Guid batch, Guid volume) => Objects(volume)[ManifestCodec.VolumePath(batch)];

    public CompletedBackup Open(Guid batch, Guid volume) => CompletedBackup.OpenFromIndex(Objects(volume)[ManifestCodec.BackupPath(batch)],
        Objects(volume)[ManifestCodec.CompletionPath(batch)], CurrentIndex(volume));

    public CompletedBackup Finish(BackupPlan plan, BackupHistory history, Snapshot snapshot, Guid finalVolume, Guid[]? actualVolumes = null)
    {
        using var session = new BackupCommitSession(plan, history);
        for (int i = 0; i < plan.Units.Length; i++)
        {
            var volume = actualVolumes?[i] ?? finalVolume;
            session.Stage(Write(plan.Units[i], volume, snapshot));
            session.ConfirmVolume(volume, Checkpoint(session.PrepareVolume(volume)));
        }
        if (plan.Units.Length == 0 || (actualVolumes is not null && !actualVolumes.Contains(finalVolume)))
            session.ConfirmVolume(finalVolume, Checkpoint(session.PrepareVolume(finalVolume)));
        return session.ConfirmCompletion(Publish(session.PrepareCompletion(finalVolume, snapshot.Entries)));
    }

    public void CheckRestore(CompletedBackup backup, Snapshot expected)
    {
        var restore = RestorePlanner.Plan(backup);
        if (restore.Entries.Length != expected.Entries.Length) throw new Exception("Tree count mismatch.");
        foreach (var source in expected.Entries)
        {
            var entry = restore.Entries.Single(e => e.Path == source.Path);
            var kind = source.HardLinkCount > 1 ? EntryKind.Skipped : source.Kind;
            if (entry.Kind != kind || entry.Times != source.Times || entry.LinkTarget != source.LinkTarget)
                throw new Exception($"Metadata mismatch at '{source.Path}'.");
            if (kind != EntryKind.File) continue;
            var reads = restore.Volumes.SelectMany(v => v.Reads).Where(r => r.Path == source.Path).ToArray();
            if (reads.Length != source.Streams.Length) throw new Exception("Stream inventory mismatch.");
            foreach (var read in reads)
            {
                var expectedStream = source.Streams.Single(s => s.Name == read.Stream.Name);
                var location = read.Stream.Location;
                var bytes = Objects(location.VolumeId)[location.TapePath].AsSpan((int)location.DataOffset, (int)location.Length);
                if (ManifestCodec.Sha256(bytes) != expectedStream.Sha256 || read.Stream.Sha256 != expectedStream.Sha256)
                    throw new Exception($"Content mismatch at '{source.Path}' stream '{read.Stream.Name}'.");
            }
        }
    }
}



