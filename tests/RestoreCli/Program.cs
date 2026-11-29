using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using LTEXP.Archive.Planning;
using LTEXP.Archive.Sources;
using LTEXP.Archive.Writing;
using LTEXP.Cli;
using SourceEntry = LTEXP.Archive.Planning.SourceEntry;
using ScannerEntry = LTEXP.Archive.Sources.SourceEntry;

if (!OperatingSystem.IsWindows() || new DriveInfo(Path.GetPathRoot(Path.GetTempPath())!).DriveFormat != "NTFS")
    throw new PlatformNotSupportedException("The restore fixtures require a Windows temp directory on NTFS.");

var tests = new (string Name, Func<Sandbox, Task> Execute)[]
{
    ("completion generation, exact receipt, and forged manifest", TestCompletion),
    ("cached selected restore with the completion volume absent", TestCachedSelection),
    ("loose and PAX payloads, file ADS and exact NTFS times", TestDataAndTimes),
    ("junction reparse buffer and timestamps roundtrip", TestJunction),
    ("symbolic link type, target and unavailable privilege reporting", TestSymbolicLinks),
    ("case, ADS, unsafe paths and preexisting target collisions", TestCollisions),
    ("directory ADS policy", TestDirectoryStreams),
    ("standalone staged payloads verify complete stream lengths", TestStandalonePayloads),
    ("recovery finalization preserves staged file identities and supports retries", TestFinalizeRecoveredTree),
    ("failed payload hash does not publish its file", TestCorruption)
};
int failed = 0;
foreach (var (name, execute) in tests)
{
    try
    {
        using var scratch = new Sandbox();
        await execute(scratch);
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception error)
    {
        failed++;
        Console.Error.WriteLine($"FAIL {name}\n{error}");
    }
}
Console.WriteLine($"{tests.Length - failed}/{tests.Length} passed");
return failed == 0 ? 0 : 1;

static async Task TestCompletion(Sandbox s)
{
    var volume = s.Volume("volume");
    var backup = await Fixture.Write(volume, [Fixture.Directory("")], []);
    string manifest = s.Manifest(volume, backup);
    await Restore(manifest, s.At("verified"), [volume.Root]);
    Check(Directory.Exists(s.At("verified")), "Missing verified destination");
    await Throws<IOException>(() => Restore(manifest, s.At("no-receipt")), "Completion evidence");
    Check(!Directory.Exists(s.At("no-receipt")), "Created output without completion evidence");

    var record = CatalogRecord.ReadDirectory(volume.Root, backup.Manifest.BatchId);
    var verified = record.Open();
    ulong beforeCompletion = verified.Marker.VolumeSeals.Single().IndexGeneration;
    File.WriteAllText(Path.Join(volume.Root, ".ltexp-index-generation"), beforeCompletion.ToString(System.Globalization.CultureInfo.InvariantCulture));
    await Throws<InvalidDataException>(() => Restore(manifest, s.At("stale"), [volume.Root]), "predates");
    Check(!Directory.Exists(s.At("stale")), "Created output from stale generation");

    string cached = s.Cache(record);
    var reopened = await DirectoryRestore.OpenCompleted(cached, null, new Dictionary<Guid, string>(), default);
    Check(reopened.MarkerSha256 == verified.MarkerSha256, "Shared completion loader returned the wrong receipt");
    string modified = s.At("modified.json");
    var changed = backup.Manifest with { Entries = [Fixture.ManifestDirectory("", Fixture.Times with { Modified = Fixture.Times.Modified + 2 })] };
    File.WriteAllBytes(modified, ManifestCodec.Encode(changed));
    await Throws<InvalidDataException>(() => Restore(modified, s.At("forged"), history: Path.GetDirectoryName(cached)), "differs");
    var cachedVolume = record.Index.Objects.Single(item => item.TapePath == ManifestCodec.VolumePath(verified.Manifest.BatchId));
    var badLength = record with { Index = record.Index with { Objects = record.Index.Objects.Replace(cachedVolume, cachedVolume with { Length = cachedVolume.Length + 1 }) } };
    string invalid = s.At("invalid.ltexp-record");
    File.WriteAllBytes(invalid, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(badLength));
    await Throws<InvalidDataException>(() => Restore(invalid, s.At("bad-receipt")), "indexed volume manifest");
    Check(!Directory.Exists(s.At("bad-receipt")), "Created output from invalid indexed evidence");
}

static async Task TestCachedSelection(Sandbox s)
{
    var historical = s.Volume("historical");
    var completion = s.Volume("completion");
    var history = new BackupHistory();
    byte[] old = [1, 23, 45];
    var original = new[] { Fixture.Directory(""), Fixture.Directory("dir"), Fixture.FileEntry("dir/old", ("", old)) };
    await Fixture.Write(historical, original, [("dir/old", "", old)], history: history);
    byte[] newer = [7, 8, 9];
    var backup = await Fixture.Write(completion, [.. original, Fixture.FileEntry("new", ("", newer))],
        [("dir/old", "", old), ("new", "", newer)], mode: BackupMode.Incremental, history: history);
    var record = CatalogRecord.ReadDirectory(completion.Root, backup.Manifest.BatchId);
    string cached = s.Cache(record);
    string copiedManifest = s.At("copied-manifest.json");
    File.WriteAllBytes(copiedManifest, record.Manifest);
    await Restore(cached, s.At("selected"), [historical.Root], ["dir/old"]);
    await Restore(copiedManifest, s.At("selected-by-history"), [historical.Root], ["dir"], Path.GetDirectoryName(cached));
    foreach (string name in new[] { "selected", "selected-by-history" })
    {
        Check(File.ReadAllBytes(s.At(name + "/dir/old")).SequenceEqual(old), "Selected data mismatch");
        Check(!File.Exists(s.At(name + "/new")), "Restored a file outside selection");
    }
    await Throws<IOException>(() => Restore(cached, s.At("missing-volume"), [historical.Root]), completion.Value.VolumeId.ToString());
    await Throws<ArgumentException>(() => Restore(cached, s.At("missing-path"), [historical.Root], ["absent"]), "absent");
    Check(!Directory.Exists(s.At("missing-volume")) && !Directory.Exists(s.At("missing-path")), "Failed plan created output");
}

static async Task TestDataAndTimes(Sandbox s)
{
    foreach (var layout in new[] { ArchiveLayout.LooseFiles, ArchiveLayout.PaxTar })
    {
        var volume = s.Volume(layout.ToString());
        var files = new[] { Fixture.Directory(""), Fixture.Directory("a"), Fixture.Directory("a/empty"),
            Fixture.FileEntry("a/file", ("", [4, 2, 0]), ("meta", [7, 6]), ("zero", [])), Fixture.FileEntry("zero", ("", [])) };
        var backup = await Fixture.Write(volume, files,
            [("a/file", "", [4, 2, 0]), ("a/file", "meta", [7, 6]), ("a/file", "zero", []), ("zero", "", [])], layout);
        string output = s.At("restore-" + layout);
        Directory.CreateDirectory(output);
        await Restore(s.Manifest(volume, backup), output, [volume.Root]);
        var scanned = new WindowsSourceScanner().Scan(output);
        Check(scanned.Issues.Count == 0, string.Join("; ", scanned.Issues));
        foreach (var entry in scanned.Entries) CheckTimes(entry, Fixture.Times);
        Check(File.ReadAllBytes(Path.Join(output, "a", "file")).SequenceEqual(new byte[] { 4, 2, 0 }), "Default stream mismatch");
        Check(File.ReadAllBytes(Path.Join(output, "a", "file:meta")).SequenceEqual(new byte[] { 7, 6 }), "ADS mismatch");
        Check(File.ReadAllBytes(Path.Join(output, "a", "file:zero")).Length == 0, "Empty ADS mismatch");
        Check(Directory.Exists(Path.Join(output, "a", "empty")), "Lost empty directory");
    }
}

static async Task TestJunction(Sandbox s)
{
    string target = Directory.CreateDirectory(s.At("outside")).FullName;
    string sentinel = Path.Join(target, "sentinel");
    File.WriteAllText(sentinel, "stays outside");
    var volume = s.Volume("volume");
    var first = await Fixture.Write(volume, [Fixture.Directory(""), new("link", EntryKind.Junction, Fixture.Times, LinkTarget: target)], []);
    string oldOutput = s.At("old");
    await Restore(s.Manifest(volume, first), oldOutput, [volume.Root]);
    s.TrackLink(Path.Join(oldOutput, "link"), true);
    var scanner = new WindowsSourceScanner();
    ScannerEntry original = scanner.Scan(oldOutput).Entries.Single(entry => entry.RelativePath == "link");
    CheckTimes(original, Fixture.Times);
    Check(original.ReparsePoint?.PrintName == target, "Target name mismatch");
    var second = await Fixture.Write(volume, [Fixture.Directory(""), new("link", EntryKind.Junction, Fixture.Times,
        LinkTarget: DirectoryRestore.EncodeLinkTarget(original))], []);
    string output = s.At("new");
    await Restore(s.Manifest(volume, second), output, [volume.Root]);
    s.TrackLink(Path.Join(output, "link"), true);
    var restored = scanner.Scan(output);
    Check(restored.Entries.Count == 2 && restored.Issues.Count == 0, "Junction was followed or invalid");
    Check(restored.Entries[1].ReparsePoint == original.ReparsePoint, "Raw junction buffer mismatch");
    CheckTimes(restored.Entries[1], Fixture.Times);
    Check(File.ReadAllText(sentinel) == "stays outside", "Modified link target");
}

static async Task TestSymbolicLinks(Sandbox s)
{
    var volume = s.Volume("volume");
    var fileLink = Fixture.SymbolicLink("file-link", false, "dangling-file");
    var dirLink = Fixture.SymbolicLink("dir-link", true, "dangling-directory");
    var backup = await Fixture.Write(volume, [Fixture.Directory(""), fileLink, dirLink], []);
    string output = s.At("output");
    using var diagnostics = new StringWriter();
    var previous = Console.Error;
    try
    {
        Console.SetError(diagnostics);
        await Restore(s.Manifest(volume, backup), output, [volume.Root]);
        s.TrackLink(Path.Join(output, "file-link"), false);
        s.TrackLink(Path.Join(output, "dir-link"), true);
        var entries = new WindowsSourceScanner().Scan(output).Entries;
        foreach (var link in new[] { fileLink, dirLink })
        {
            var entry = entries.Single(item => item.RelativePath == link.Path);
            Check(DirectoryRestore.EncodeLinkTarget(entry) == link.LinkTarget, "Symbolic link buffer or type mismatch");
            CheckTimes(entry, Fixture.Times);
        }
    }
    catch (IOException error) when (error.Message.Contains("Partial restore", StringComparison.Ordinal))
    {
        var reports = diagnostics.ToString();
        Check(reports.Contains("file-link") && reports.Contains("dir-link") && reports.Contains("Win32 1314"), reports);
        Check(!Directory.EnumerateFileSystemEntries(output).Any(), "Privilege denial left a staged entry");
        Console.WriteLine("SKIP symbolic link creation roundtrip (privilege unavailable). Verified explicit partial-restore reporting.");
    }
    finally { Console.SetError(previous); }
}

static async Task TestCollisions(Sandbox s)
{
    var volume = s.Volume("volume");
    var backup = await Fixture.Write(volume, [Fixture.Directory(""), Fixture.Directory("Name"), Fixture.Directory("name")], []);
    await Throws<IOException>(() => Restore(s.Manifest(volume, backup), s.At("alias"), [volume.Root]), "Names collide");
    backup = await Fixture.Write(volume, [Fixture.Directory(""), Fixture.Directory("NUL.txt")], []);
    await Throws<InvalidDataException>(() => Restore(s.Manifest(volume, backup), s.At("unsafe"), [volume.Root]), "Unrepresentable Windows name");
    backup = await Fixture.Write(volume, [Fixture.Directory(""), Fixture.FileEntry("file", ("", [1]), ("Tag", [2]), ("tag", [3]))],
        [("file", "", [1]), ("file", "Tag", [2]), ("file", "tag", [3])], ArchiveLayout.PaxTar);
    await Throws<IOException>(() => Restore(s.Manifest(volume, backup), s.At("ads-alias"), [volume.Root]), "Stream names collide");
    backup = await Fixture.Write(volume, [Fixture.Directory(""), Fixture.FileEntry("file", ("", [1]))], [("file", "", [1])]);
    string existing = Directory.CreateDirectory(s.At("existing")).FullName;
    File.WriteAllText(Path.Join(existing, "file"), "original");
    await Throws<IOException>(() => Restore(s.Manifest(volume, backup), existing, [volume.Root]), "empty restore directory");
    Check(File.ReadAllText(Path.Join(existing, "file")) == "original", "Existing file overwritten");
}

static async Task TestDirectoryStreams(Sandbox s)
{
    var volume = s.Volume("volume");
    var backup = await Fixture.Write(volume, [Fixture.Directory("")], []);
    string output = Directory.CreateDirectory(s.At("destination")).FullName;
    File.WriteAllText(output + ":preserve", "alternate");
    await Throws<IOException>(() => Restore(s.Manifest(volume, backup), output, [volume.Root]), "already has a named stream");
    Check(File.ReadAllText(output + ":preserve") == "alternate", "Existing directory stream overwritten");
    var counterfeit = new FileVersion("directory-ads", backup.Manifest.BatchId,
        [new("named", 0, ManifestCodec.Sha256([]), new(volume.Value.VolumeId, Guid.NewGuid(), ArchiveLayout.LooseFiles, "/path", null, 0, 0))]);
    var invalid = backup.Manifest with { Entries = [Fixture.ManifestDirectory("", Fixture.Times) with { Version = counterfeit }] };
    await Throws<InvalidDataException>(() => Task.Run(() => ManifestCodec.Encode(invalid)), "Invalid file version field");
}

static async Task TestStandalonePayloads(Sandbox s)
{
    var volume = s.Volume("volume");
    var result = await Fixture.Write(volume,
        [Fixture.Directory(""), Fixture.FileEntry("file", ("", [1, 2, 3]), ("empty", []))],
        [("file", "", [1, 2, 3]), ("file", "empty", [])], ArchiveLayout.PaxTar);
    var backup = CatalogRecord.ReadDirectory(volume.Root, result.Manifest.BatchId).Open();
    var plan = RestorePlanner.Plan(backup);
    ValueTask<Stream> Open(RestoreRead read, CancellationToken _) =>
        ValueTask.FromResult<Stream>(new MemoryStream(read.Stream.Name == "" ? [1, 2, 3] : []));
    string output = s.At("output");
    await DirectoryRestore.RestoreFromPayloads(backup, plan, output, Open, default);
    Check(File.ReadAllBytes(Path.Join(output, "file")).SequenceEqual(new byte[] { 1, 2, 3 }), "Staged PAX payload mismatch");
    Check(File.ReadAllBytes(Path.Join(output, "file:empty")).Length == 0, "Staged empty ADS mismatch");

    string excess = s.At("excess");
    await Throws<InvalidDataException>(() => DirectoryRestore.RestoreFromPayloads(backup, plan, excess,
        (read, token) => read.Stream.Name == "empty" ? ValueTask.FromResult<Stream>(new MemoryStream([9])) : Open(read, token),
        default), "exceeds the archived length");
    Check(!Directory.EnumerateFileSystemEntries(excess).Any(), "Oversized staged stream published a file");
}
static async Task TestFinalizeRecoveredTree(Sandbox s)
{
    var volume = s.Volume("volume");
    string outside = Directory.CreateDirectory(s.At("outside")).FullName;
    var result = await Fixture.Write(volume,
        [Fixture.Directory(""), Fixture.Directory("dir"), Fixture.Directory("empty"),
         new("junction", EntryKind.Junction, Fixture.Times, LinkTarget: outside),
         Fixture.FileEntry("dir/file", ("", [1, 2, 3]), ("tag", [7]))],
        [("dir/file", "", [1, 2, 3]), ("dir/file", "tag", [7])]);
    var backup = CatalogRecord.ReadDirectory(volume.Root, result.Manifest.BatchId).Open();
    var plan = RestorePlanner.Plan(backup);
    string tree = s.At("tree");
    string file = Path.Join(Directory.CreateDirectory(Path.Join(tree, "dir")).FullName, "file");
    File.WriteAllBytes(file, [1, 2, 3]);
    File.WriteAllBytes(file + ":tag", [7]);
    var scanner = new WindowsSourceScanner();
    var original = scanner.Scan(tree).Entries.Single(entry => entry.RelativePath == "dir/file");

    string stray = Path.Join(tree, "stray");
    File.WriteAllText(stray, "unplanned");
    await Throws<IOException>(() => DirectoryRestore.FinalizeRecoveredTree(backup, plan, tree, default), "Unexpected entry");
    File.Delete(stray);
    await DirectoryRestore.FinalizeRecoveredTree(backup, plan, tree, default);
    s.TrackLink(Path.Join(tree, "junction"), true);
    await DirectoryRestore.FinalizeRecoveredTree(backup, plan, tree, default);
    var finalized = scanner.Scan(tree);
    var recovered = finalized.Entries.Single(entry => entry.RelativePath == "dir/file");
    Check(original.Identity == recovered.Identity, "Finalization replaced the recovered file");
    Check(File.ReadAllBytes(file).SequenceEqual(new byte[] { 1, 2, 3 }) && File.ReadAllBytes(file + ":tag").SequenceEqual(new byte[] { 7 }),
        "Finalization modified payload bytes");
    Check(finalized.Entries.Single(entry => entry.RelativePath == "junction").ReparsePoint?.PrintName == outside, "Missing recovered junction");
    foreach (var entry in finalized.Entries) CheckTimes(entry, Fixture.Times);
}
static async Task TestCorruption(Sandbox s)
{
    var volume = s.Volume("volume");
    var backup = await Fixture.Write(volume, [Fixture.Directory(""), Fixture.FileEntry("file", ("", [1, 2, 3]))], [("file", "", [1, 2, 3])]);
    string tapePath = backup.Manifest.Entries.Single(entry => entry.Path == "file").Version!.Streams[0].Location.TapePath;
    File.WriteAllBytes(Path.Join(volume.Root, tapePath[1..].Replace('/', '\\')), [3, 2, 1]);
    string output = s.At("output");
    await Throws<InvalidDataException>(() => Restore(s.Manifest(volume, backup), output, [volume.Root]), "Hash mismatch");
    Check(!Directory.EnumerateFileSystemEntries(output).Any(), "Corrupt restore published a file or left a staging path");
}

static Task Restore(string manifest, string destination, string[]? volumes = null, string[]? selection = null, string? history = null)
{
    List<string> args = ["--manifest", manifest, "--destination", destination];
    foreach (string volume in volumes ?? []) args.AddRange(["--volume-dir", volume]);
    foreach (string path in selection ?? []) args.AddRange(["--select", path]);
    if (history is not null) args.AddRange(["--history", history]);
    return DirectoryRestore.Run(new Arguments(args, ["--manifest", "--destination", "--volume-dir", "--select", "--history"]), default);
}

static void CheckTimes(ScannerEntry entry, FileTimes times) => Check(
    entry.Times.CreationFileTime == times.Created && entry.Times.LastWriteFileTime == times.Modified && entry.Times.LastAccessFileTime == times.Accessed,
    $"Timestamp mismatch for '{entry.RelativePath}': {entry.Times}");

static void Check(bool ok, string why) { if (!ok) throw new Exception(why); }
static async Task Throws<T>(Func<Task> action, string message) where T : Exception
{
    try { await action(); }
    catch (T error) when (error.Message.Contains(message, StringComparison.OrdinalIgnoreCase)) { return; }
    throw new Exception($"Expected {typeof(T).Name} containing '{message}'.");
}

sealed class Sandbox : IDisposable
{
    private readonly List<(string Path, bool Directory)> links = [];
    private readonly string root = Directory.CreateTempSubdirectory("ltexp-restore-cli-").FullName;
    public string At(string child) => Path.GetFullPath(child, root);
    public Volume Volume(string child) => new(At(child));
    public string Manifest(Volume volume, ArchiveWriteResult backup) => Path.Join(volume.Root, ManifestCodec.BackupPath(backup.Manifest.BatchId)[1..]);
    public void TrackLink(string path, bool directory) => links.Add((path, directory));
    public string Cache(CatalogRecord record)
    {
        string catalog = Directory.CreateDirectory(At("catalog")).FullName;
        record.Save(catalog);
        return Path.Join(catalog, record.Open().Manifest.BatchId.ToString("N") + ".ltexp-record");
    }
    public void Dispose()
    {
        foreach (var (path, directory) in links)
            if (directory) Directory.Delete(path); else File.Delete(path);
        string absolute = Path.GetFullPath(root);
        string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (Path.GetDirectoryName(absolute) != temp || !Path.GetFileName(absolute).StartsWith("ltexp-restore-cli-", StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected scratch path.");
        Directory.Delete(absolute, recursive: true);
    }
}

sealed class Volume(string root)
{
    public string Root { get; } = root;
    public DirectoryArchiveVolume Value { get; } = new(Guid.NewGuid(), root);
}

static class Fixture
{
    internal static readonly FileTimes Times = new(133800000000000001, 133800000000000002, 133800000000000003);
    internal static SourceEntry Directory(string path) => new(path, EntryKind.Directory, Times);
    internal static ManifestEntry ManifestDirectory(string path, FileTimes times) => new(path, EntryKind.Directory, times);
    internal static SourceEntry FileEntry(string path, params (string Name, byte[] Bytes)[] streams) => new(path, EntryKind.File, Times,
        streams.Select(stream => new SourceStream(stream.Name, stream.Bytes.LongLength, ManifestCodec.Sha256(stream.Bytes))).ToImmutableArray());

    internal static SourceEntry SymbolicLink(string path, bool directory, string target)
    {
        byte[] name = Encoding.Unicode.GetBytes(target);
        byte[] raw = new byte[20 + name.Length * 2];
        BinaryPrimitives.WriteUInt32LittleEndian(raw, 0xA000000C);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(4), (ushort)(raw.Length - 8));
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(10), (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(12), (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(14), (ushort)name.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(16), 1);
        name.CopyTo(raw, 20);
        name.CopyTo(raw, 20 + name.Length);
        var scannerEntry = new ScannerEntry(path, SourceEntryKind.ReparsePoint, directory ? FileAttributes.Directory : 0,
            new(Times.Created, Times.Modified, Times.Accessed, 0), new(0, 0, 0), 1, [], new(0xA000000C, target, target, true, Convert.ToBase64String(raw)));
        return new(path, EntryKind.SymbolicLink, Times, LinkTarget: DirectoryRestore.EncodeLinkTarget(scannerEntry));
    }

    internal static Task<ArchiveWriteResult> Write(Volume volume, SourceEntry[] entries, (string Path, string Name, byte[] Bytes)[] content,
        ArchiveLayout layout = ArchiveLayout.LooseFiles, BackupMode mode = BackupMode.Full, BackupHistory? history = null)
    {
        history ??= new BackupHistory();
        var data = content.ToDictionary(value => (value.Path, value.Name), value => value.Bytes);
        var plan = BackupPlanner.Plan(Guid.NewGuid(), BackupScope.Create("restore-fixture", [""]), mode, layout,
            ComparisonMode.Strict, entries, history, []);
        return ArchiveWriter.WriteAsync(plan, history, [volume.Value], (entry, stream, _) =>
            ValueTask.FromResult<Stream>(new MemoryStream(data[(entry.Path, stream.Name)], writable: false)),
            _ => ValueTask.FromResult<IEnumerable<SourceEntry>>(entries));
    }
}




