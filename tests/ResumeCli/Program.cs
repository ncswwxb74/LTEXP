using System.Text.Json;
using LTEXP.Archive.Planning;
using LTEXP.Archive.Writing;
using LTEXP.Cli;

using var temp = new Scratch();
await Test("directory job preserves original time and appends media after a checkpoint", async fixture =>
{
    var first = fixture.Volume("first", capacity: 56_000);
    var firstRun = fixture.DirectoryArgs("first");
    var settings = BackupSettings.Parse(firstRun, "directory");
    using (Media.Lock(fixture.History, ".ltexp-history-lock"))
    {
        var history = CatalogRecord.History(fixture.History);
        var source = new BackupJob.JobSource(settings, null);
        var budgets = await BackupJob.ReadBudgets([first], default);
        var plan = BackupJob.MakePlan(settings, history, null, source, budgets, default);
        BackupJob.NewState(settings, plan, source, budgets, [first.VolumeId], default).Save(settings);
        await Throws<ArchiveNeedsVolumeException>(() => BackupJob.Execute(settings, history, plan, source, [first], default));
    }
    var state = BackupJobState.Load(settings)!;
    long access = state.OriginalSource.Single(e => e.RelativePath == "a/file.txt").Times.LastAccessFileTime;
    File.SetLastAccessTimeUtc(Path.Combine(fixture.Source, "a", "file.txt"), DateTime.UtcNow.AddDays(-10));
    await Throws<IOException>(() => BackupJob.Run(true, fixture.DirectoryArgs("absent", "second"), default));
    // A real local volume now has more space. The old indexed TAR remains on the first volume and is reused.
    await BackupJob.Run(true, fixture.DirectoryArgs("first", "second"), default);
    var record = fixture.ReadCatalog();
    var backup = record.Open();
    var archived = backup.Manifest.Entries.Single(e => e.Path == "a/file.txt");
    Assert(archived.Times!.Accessed == access, "Original access timestamp was lost.");
    Assert(archived.Version!.Streams[0].Location.VolumeId == first.VolumeId, "The verified first unit was replaced.");
    Assert(BackupJobState.Load(settings)!.VolumeIds.Length == 2, "The added volume was not recorded.");
    Assert(record.Index.Generation > backup.Marker.VolumeSeals.Single(s => s.VolumeId == record.Index.VolumeId).IndexGeneration,
        "The catalog is missing the completion generation.");
    // A completed rerun only needs the catalog and the original arguments.
    File.Delete(Path.Combine(fixture.Source, "a", "file.txt"));
    await BackupJob.Run(true, fixture.DirectoryArgs("unknown"), default);
    Assert(!Directory.Exists(fixture.VolumePath("unknown")), "An idempotent run opened a destination.");
});
await Test("tape resume refuses a new UUID while the old commit is uncertain", async fixture =>
{
    var first = fixture.Volume("tape-one", capacity: 56_000);
    var second = fixture.Volume("tape-two", capacity: 160_000);
    var faulty = new Wrapper(first, uncertainCommit: 1);
    await Throws<ArchiveCommitException>(() => PhysicalBackup.Run(fixture.TapeArgs(first.VolumeId),
        (_, _, _, _) => Mount(faulty), default));
    var saved = BackupJobState.Load(BackupSettings.Parse(fixture.TapeArgs(first.VolumeId), "tape"))!;
    Assert(saved.VolumeIds.SequenceEqual([first.VolumeId]) && saved.RetiredTapes.Length == 0,
        "An uncertain commit incorrectly retired the tape.");
    await Throws<InvalidDataException>(() => PhysicalBackup.Run(fixture.TapeArgs(second.VolumeId),
        (_, _, _, _) => throw new Exception("An unexpected tape was opened."), default));
    var reopened = new Wrapper(first);
    await Throws<IOException>(() => PhysicalBackup.Run(fixture.TapeArgs(first.VolumeId),
        (_, _, _, _) => Mount(reopened), default), e => e.InnerException is ArchiveNeedsVolumeException);
    Assert(reopened.PayloadCreates == 0, "An already indexed TAR was rewritten.");
    saved = BackupJobState.Load(BackupSettings.Parse(fixture.TapeArgs(first.VolumeId), "tape"))!;
    Assert(saved.RetiredTapes.Single().Checkpoint?.Index.Generation > 0, "Missing prior tape generation.");
    await PhysicalBackup.Run(fixture.TapeArgs(second.VolumeId), (_, _, _, _) => Mount(second), default);
    var record = fixture.ReadCatalog();
    var backup = record.Open();
    Assert(backup.Manifest.CompletionVolumeId == second.VolumeId, "Wrong completion volume.");
    Assert(backup.Marker.VolumeSeals.Select(s => s.VolumeId).ToHashSet().SetEquals([first.VolumeId, second.VolumeId]), "Missing tape seal.");
    await PhysicalBackup.Run(fixture.TapeArgs(first.VolumeId),
        (_, _, _, _) => throw new Exception("An idempotent tape run opened a device."), default);
});
await Test("a too-small first tape can be retired with no receipt", async fixture =>
{
    var first = fixture.Volume("tiny", capacity: 6000);
    var second = fixture.Volume("large", capacity: 160_000);
    await Throws<IOException>(() => PhysicalBackup.Run(fixture.TapeArgs(first.VolumeId),
        (_, _, _, _) => Mount(first), default), e => e.InnerException is ArchiveNeedsVolumeException);
    await PhysicalBackup.Run(fixture.TapeArgs(second.VolumeId), (_, _, _, _) => Mount(second), default);
    Assert(fixture.ReadCatalog().Open().Marker.VolumeSeals.Single().VolumeId == second.VolumeId, "An unused tape was sealed.");
});
await Test("changed source is rejected before resuming payload", async fixture =>
{
    var volume = fixture.Volume("tape", capacity: 160_000);
    await Throws<ArchiveCommitException>(() => PhysicalBackup.Run(fixture.TapeArgs(volume.VolumeId),
        (_, _, _, _) => Mount(new Wrapper(volume, uncertainCommit: 1)), default));
    File.WriteAllText(Path.Combine(fixture.Source, "b", "file.txt"), "changed");
    await Throws<SourceChangedException>(() => PhysicalBackup.Run(fixture.TapeArgs(volume.VolumeId),
        (_, _, _, _) => Mount(volume), default));
    Assert(!File.Exists(fixture.CatalogPath), "A changed source advanced the catalog.");
});
await Test("completion recovers on-media evidence before rescanning a removed source", async fixture =>
{
    var volume = fixture.Volume("tape", capacity: 160_000);
    await Throws<ArchiveCommitException>(() => PhysicalBackup.Run(fixture.TapeArgs(volume.VolumeId),
        (_, _, _, _) => Mount(new Wrapper(volume, uncertainCommit: 3)), default));
    File.Delete(Path.Combine(fixture.Source, "b", "file.txt"));
    await PhysicalBackup.Run(fixture.TapeArgs(volume.VolumeId), (_, _, _, _) => Mount(volume), default);
    Assert(fixture.ReadCatalog().Open().Manifest.Entries.Any(e => e.Path == "b/file.txt"), "The original snapshot was lost.");
});

await Test("repeatable selections persist across resume without including siblings", async fixture =>
{
    var volume = fixture.Volume("selected", capacity: 160_000);
    var selectedFile = Path.Combine(fixture.Source, "a", "file.txt");
    var sibling = Path.Combine(fixture.Source, "a", "sibling.txt");
    File.WriteAllText(sibling, "unselected");
    Directory.CreateDirectory(Path.Combine(fixture.Source, "selected-empty"));
    var args = fixture.TapeArgs(volume.VolumeId, "a/file.txt", "selected-empty");
    await Throws<ArchiveCommitException>(() => PhysicalBackup.Run(args,
        (_, _, _, _) => Mount(new Wrapper(volume, uncertainCommit: 1)), default));
    var state = BackupJobState.Load(BackupSettings.Parse(args, "tape"))!;
    Assert(state.Selection!.SequenceEqual(["a/file.txt", "selected-empty"]), "Selection was not persisted.");
    Assert(state.OriginalSource.Select(e => e.RelativePath).ToHashSet().SetEquals(["", "a", "a/file.txt", "selected-empty"]),
        "The selected source scan included a sibling.");
    File.Delete(sibling);
    File.SetLastAccessTimeUtc(selectedFile, DateTime.UtcNow.AddDays(-10));
    File.WriteAllText(Path.Combine(fixture.Source, "a", "different-sibling.txt"), "still unselected");
    await Throws<InvalidDataException>(() => PhysicalBackup.Run(fixture.TapeArgs(volume.VolumeId, "a"),
        (_, _, _, _) => throw new Exception("Changed selection opened a device."), default));
    // The order of the same selections does not change the scope.
    await PhysicalBackup.Run(fixture.TapeArgs(volume.VolumeId, "selected-empty", "a/file.txt"),
        (_, _, _, _) => Mount(volume), default);
    var manifest = fixture.ReadCatalog().Open().Manifest;
    Assert(manifest.Entries.Select(e => e.Path).ToHashSet().SetEquals(["", "a", "a/file.txt", "selected-empty"]),
        "The archived tree included a sibling.");
});
if (args.Length != 0)
{
    if (args.Length != 1 || !Path.IsPathFullyQualified(args[0]))
        throw new ArgumentException("Supply the absolute path to the file-driver build of ltexp-write.exe.");
    await Test("native file-driver tape resumes a real LTFS index commit", async fixture =>
    {
        string tape = Directory.CreateDirectory(fixture.VolumePath("file-driver")).FullName;
        var volumeId = Guid.NewGuid();
        NativeFixture.Build(tape, volumeId);
        var request = fixture.TapeArgs(volumeId);
        await Throws<ArchiveCommitException>(() => PhysicalBackup.Run(request,
            (_, volume, batch, token) => NativeFixture.Open(args[0], tape, volume, batch, token,
                adapter => new Wrapper(adapter, uncertainCommit: 1)), default));
        await PhysicalBackup.Run(request,
            (_, volume, batch, token) => NativeFixture.Open(args[0], tape, volume, batch, token,
                adapter => adapter), default);
        var record = fixture.ReadCatalog();
        var saved = record.Open();
        Assert(saved.Manifest.Entries.Count(e => e.Kind == EntryKind.File) == 2, "Missing file versions.");
        Assert(record.Index.Generation > saved.Marker.VolumeSeals.Single().IndexGeneration,
            "Completion did not retain the native index generation.");
        await using var reopened = await NativeFixture.Open(args[0], tape, volumeId, fixture.BatchId, default, adapter => adapter);
        foreach (var entry in saved.Manifest.Entries.Where(e => e.Version is not null))
        {
            var expected = entry.Version!.Streams.Single();
            await using var stream = await reopened.Volume.OpenReadAsync(expected.Location.TapePath, default);
            byte[] offset = new byte[checked((int)expected.Location.DataOffset)];
            byte[] bytes = new byte[checked((int)expected.Length)];
            await stream.ReadExactlyAsync(offset);
            await stream.ReadExactlyAsync(bytes);
            Assert(ManifestCodec.Sha256(bytes) == expected.Sha256, "Native payload readback differed.");
        }
    });
}
async Task Test(string name, Func<Fixture, Task> body)
{
    using var output = new StringWriter();
    var original = Console.Out;
    Console.SetOut(output);
    try { await body(new Fixture(temp.NewPath())); }
    catch { original.WriteLine(output.ToString()); throw; }
    finally { Console.SetOut(original); }
    Console.WriteLine($"PASS {name}");
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static ValueTask<PhysicalBackup.TapeLease> Mount(IArchiveVolume volume) => new(new PhysicalBackup.TapeLease(volume, new NullLease()));

static async Task Throws<T>(Func<Task> body, Func<T, bool>? predicate = null) where T : Exception
{
    try { await body(); }
    catch (T e) when (predicate?.Invoke(e) ?? true) { return; }
    throw new Exception($"Expected {typeof(T).Name}.");
}

sealed class Fixture
{
    private static readonly string[] Allowed = ["--source", "--history", "--mode", "--layout", "--batch", "--strict", "--volume-dir", "--device", "--volume-uuid", "--select"];
    public Fixture(string root)
    {
        Root = root;
        foreach (string name in new[] { "a", "b" })
        {
            var path = Directory.CreateDirectory(Path.Combine(Source, name)).FullName;
            File.WriteAllBytes(Path.Combine(path, "file.txt"), new byte[32_000]);
        }
    }
    public string Root { get; }
    public string Source => Path.Combine(Root, "source");
    public string History => Path.Combine(Root, "history");
    public Guid BatchId { get; } = Guid.NewGuid();
    public string CatalogPath => Path.Combine(History, BatchId.ToString("N") + ".ltexp-record");
    public string VolumePath(string name) => Path.Combine(Root, name);
    public DirectoryArchiveVolume Volume(string name, long capacity) => new(Guid.NewGuid(), VolumePath(name), capacity, reservedBytes: 5000);
    private string[] Common => ["--source", Source, "--history", History, "--mode", "full", "--layout", "tar", "--batch", BatchId.ToString("D"), "--strict"];
    public Arguments DirectoryArgs(params string[] names) => new([.. Common, .. names.SelectMany(name => new[] { "--volume-dir", VolumePath(name) })], Allowed);
    public Arguments TapeArgs(Guid volumeId, params string[] selections) => new([.. Common, "--device", "TAPE0", "--volume-uuid", volumeId.ToString("D"),
        .. selections.SelectMany(path => new[] { "--select", path })], Allowed);
    public CatalogRecord ReadCatalog() => JsonSerializer.Deserialize<CatalogRecord>(File.ReadAllBytes(CatalogPath))!;
}

sealed class NullLease : IAsyncDisposable
{
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

sealed class Wrapper(IArchiveVolume inner, int uncertainCommit = 0) : IArchiveVolume
{
    private int commits;
    public int PayloadCreates { get; private set; }
    public Guid VolumeId => inner.VolumeId;
    public ValueTask<long> GetAvailableBytesAsync(CancellationToken token) => inner.GetAvailableBytesAsync(token);
    public ValueTask<long?> GetLengthAsync(string path, CancellationToken token) => inner.GetLengthAsync(path, token);
    public ValueTask<Stream> OpenReadAsync(string path, CancellationToken token) => inner.OpenReadAsync(path, token);
    public ValueTask<Stream> CreateStagingAsync(string path, CancellationToken token)
    {
        if (path.EndsWith("/0", StringComparison.Ordinal)) PayloadCreates++;
        return inner.CreateStagingAsync(path, token);
    }
    public ValueTask FlushStagingAsync(string path, CancellationToken token) => inner.FlushStagingAsync(path, token);
    public ValueTask PublishAsync(string stage, string final, bool replace, CancellationToken token) => inner.PublishAsync(stage, final, replace, token);
    public ValueTask DiscardAsync(string path, CancellationToken token) => inner.DiscardAsync(path, token);
    public async ValueTask<VolumeCommit> CommitAsync(CancellationToken token)
    {
        var commit = await inner.CommitAsync(token);
        return ++commits == uncertainCommit ? new(VolumeCommitStatus.Uncertain, 0, "Injected lost commit confirmation.") : commit;
    }
}

sealed class Scratch : IDisposable
{
    private readonly string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"ltexp-resume-{Guid.NewGuid():N}"));
    public string NewPath() => Path.Combine(root, Guid.NewGuid().ToString("N"));
    public void Dispose()
    {
        if (Path.GetDirectoryName(root) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
            throw new InvalidOperationException("Scratch path is outside the temporary directory.");
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
