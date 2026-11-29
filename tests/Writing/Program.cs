using System.Collections.Immutable;
using System.Diagnostics;
using System.Formats.Tar;
using LTEXP.Archive.Planning;
using LTEXP.Archive.Writing;

await using var scratch = new Scratch();
await Test("PAX interoperability and indexed byte offsets", async dir =>
{
    string longName = new string('界', 190) + ".txt";
    var fixture = new Fixture(ArchiveLayout.PaxTar, [(longName, Bytes(300_123)), ("empty", []), ("plain", [7, 2, 8])], ads: true);
    var volume = new DirectoryArchiveVolume(Guid.NewGuid(), dir);
    var wrapped = new FaultVolume(volume);
    var result = await fixture.Run(wrapped);
    var current = result.Manifest.Entries.Where(x => x.Version is not null).SelectMany(x => x.Version!.Streams).ToArray();
    Eq(4, current.Length);
    Eq(1, wrapped.PayloadCreates);
    var pack = current[0].Location.TapePath;
    await using var file = await volume.OpenReadAsync(pack, default);
    using var tar = new TarReader(file, leaveOpen: true);
    int count = 0;
    while (tar.GetNextEntry(copyData: true) is { } member)
    {
        Eq(TarEntryFormat.Pax, member.Format);
        var archived = current.Single(x => x.Location.MemberPath == member.Name);
        Eq(archived.Length, member.Length);
        using var data = new MemoryStream();
        member.DataStream?.CopyTo(data);
        Eq(archived.Sha256, ManifestCodec.Sha256(data.ToArray()));
        var next = file.Position;
        file.Position = archived.Location.DataOffset;
        byte[] raw = new byte[archived.Length];
        await file.ReadExactlyAsync(raw);
        Eq(archived.Sha256, ManifestCodec.Sha256(raw));
        file.Position = next;
        count++;
    }
    Eq(current.Length, count);
    file.Position = file.Length - 1024;
    var tail = new byte[1024];
    await file.ReadExactlyAsync(tail);
    True(tail.All(b => b == 0));
    if (OperatingSystem.IsWindows() && File.Exists(Path.Combine(Environment.SystemDirectory, "tar.exe")))
    {
        // Some localized Windows bsdtar builds cannot print Chinese pathnames in the active ANSI code page.
        // On CI also check the independent Python PAX reader, including the exact Unicode name and content.
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" || Environment.GetEnvironmentVariable("LTEXP_TEST_PYTHON") is not null)
        {
            var python = new ProcessStartInfo(Environment.GetEnvironmentVariable("LTEXP_TEST_PYTHON") ?? "python") { UseShellExecute = false };
            python.ArgumentList.Add("-c");
            python.ArgumentList.Add("import sys,tarfile,hashlib; t=tarfile.open(sys.argv[1],mode='r:'); m=t.getmember(sys.argv[2]); assert len(t.getmembers())==4; assert hashlib.sha256(t.extractfile(m).read()).hexdigest()==sys.argv[3]");
            var target = current.Single(x => x.Location.MemberPath!.EndsWith(longName,StringComparison.Ordinal));
            python.ArgumentList.Add(Path.Combine(dir, pack.TrimStart('/')));
            python.ArgumentList.Add(target.Location.MemberPath!);
            python.ArgumentList.Add(target.Sha256);
            using var check = Process.Start(python)!;
            await check.WaitForExitAsync();
            if (check.ExitCode != 0) throw new Exception("Independent UTF-8 PAX archive read failed.");
        }
        var portable = new Fixture(ArchiveLayout.PaxTar, [(new string('a',190) + ".txt", Bytes(300_123)), ("empty", []), ("plain", [7,2,8])], ads: true);
        var ascii = await portable.Run(wrapped);
        string asciiPack = ascii.Manifest.Entries.First(e => e.Version != null).Version!.Streams[0].Location.TapePath;
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "tar.exe"))
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add("-tf");
        info.ArgumentList.Add(Path.Combine(dir, asciiPack.TrimStart('/')));
        using var tool = Process.Start(info)!;
        var list = tool.StandardOutput.ReadToEndAsync();
        var error = tool.StandardError.ReadToEndAsync();
        await tool.WaitForExitAsync();
        if (tool.ExitCode != 0) throw new Exception(await error);
        Eq(current.Length, (await list).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }
});
await Test("loose files, ADS, empty files and grouped checkpoints", async dir =>
{
    var fixture = new Fixture(ArchiveLayout.LooseFiles, [("a", [1]), ("b", []), ("c", [2, 3])], ads: true,
        options: new(LooseFilesPerCommit: 2));
    var volume = new DirectoryArchiveVolume(Guid.NewGuid(), dir);
    var wrapped = new FaultVolume(volume);
    var result = await fixture.Run(wrapped);
    Eq(3, wrapped.CommitCalls); // two payload checkpoints and completion
    foreach (var entry in result.Manifest.Entries.Where(x => x.Version is not null))
    foreach (var stream in entry.Version!.Streams)
    {
        Eq(0L, stream.Location.DataOffset);
        Eq<string?>(null, stream.Location.MemberPath);
        await using var input = await volume.OpenReadAsync(stream.Location.TapePath, default);
        var bytes = new byte[stream.Length];
        await input.ReadExactlyAsync(bytes);
        Eq(stream.Sha256, ManifestCodec.Sha256(bytes));
    }
});
await Test("restart a partial package and skip a committed package", async dir =>
{
    var fixture = new Fixture(ArchiveLayout.PaxTar, [("a", Bytes(260_000)), ("b", Bytes(270_000))], options: new(MaxPackMembers: 1));
    var id = Guid.NewGuid();
    var interrupted = new FaultVolume(new DirectoryArchiveVolume(id, dir)) { FailDataWriteOn = 2 };
    await Throws<TestInterruption>(() => fixture.Run(interrupted));
    Eq(1, interrupted.CommitCalls);
    var partial = Directory.EnumerateFiles(dir, "0", SearchOption.AllDirectories).Single();
    True(new FileInfo(partial).Length > 0);
    var resumed = new FaultVolume(new DirectoryArchiveVolume(id, dir));
    var result = await fixture.Run(resumed);
    Eq(1, resumed.PayloadCreates);
    Eq(2, result.Manifest.Entries.Count(e => e.Version is not null));
    var reloadedHistory = new BackupHistory();
    var replay = await fixture.RunWith(reloadedHistory, [resumed], allowSource: false);
    True(replay.AlreadyCompleted);
    Eq(result.Backup.MarkerSha256, replay.Backup.MarkerSha256);
    Eq(result.Manifest.BatchId, reloadedHistory.ForScope(fixture.Plan.Scope).Latest!.BatchId);
});
await Test("resume publication before checkpoint and reject corrupt committed length", async dir =>
{
    var fixture = new Fixture(ArchiveLayout.PaxTar, [("a", [10])]);
    var volume = new DirectoryArchiveVolume(Guid.NewGuid(), dir);
    var crashing = new FaultVolume(volume) { FailBeforeReceiptPublish = true };
    await Throws<TestInterruption>(() => fixture.Run(crashing));
    Eq(1, Directory.GetFiles(dir, "*.tar", SearchOption.AllDirectories).Length);
    var retry = new FaultVolume(volume);
    await fixture.Run(retry);
    Eq(1, retry.PayloadCreates);
    File.AppendAllText(Directory.GetFiles(dir, "*.tar", SearchOption.AllDirectories).Single(), "extra");
    await Throws<InvalidDataException>(() => fixture.Run(retry));
    Eq(1, retry.PayloadCreates);
});
await Test("uncertain index commit and recovery without rewriting", async dir =>
{
    var fixture = new Fixture(ArchiveLayout.PaxTar, [("a", [1])]);
    var volume = new DirectoryArchiveVolume(Guid.NewGuid(), dir);
    var uncertain = new FaultVolume(volume) { UncertainAfterCommit = 1 };
    await Throws<ArchiveCommitException>(() => fixture.Run(uncertain));
    Eq<BackupManifest?>(null, fixture.History.ForScope(fixture.Plan.Scope).Latest);
    var resumed = new FaultVolume(volume);
    var result = await fixture.RunWith(fixture.History, [resumed], allowOpen: false);
    True(!result.AlreadyCompleted);
    Eq(0, resumed.PayloadCreates);
});
await Test("uncertain final commit is recovered into empty history", async dir =>
{
    var fixture = new Fixture(ArchiveLayout.LooseFiles, [("a", [1])]);
    var volume = new DirectoryArchiveVolume(Guid.NewGuid(), dir);
    var uncertain = new FaultVolume(volume) { UncertainBeforeCommit = 2 };
    await Throws<ArchiveCommitException>(() => fixture.Run(uncertain));
    Eq<BackupManifest?>(null, fixture.History.ForScope(fixture.Plan.Scope).Latest);
    var resumed = new FaultVolume(volume);
    var result = await fixture.RunWith(new(), [resumed], allowSource: false);
    True(result.AlreadyCompleted);
    Eq(0, resumed.PayloadCreates);
});
await Test("resume when only the final manifest was published", async dir =>
{
    var fixture = new Fixture(ArchiveLayout.PaxTar, [("a", [1, 2, 3])]);
    var volume = new DirectoryArchiveVolume(Guid.NewGuid(), dir);
    var interrupted = new FaultVolume(volume) { FailBeforeMarkerPublish = true };
    await Throws<TestInterruption>(() => fixture.Run(interrupted));
    Eq<BackupManifest?>(null, fixture.History.ForScope(fixture.Plan.Scope).Latest);
    True(await volume.GetLengthAsync(ManifestCodec.BackupPath(fixture.Plan.BatchId), default) is > 0);
    Eq<long?>(null, await volume.GetLengthAsync(ManifestCodec.CompletionPath(fixture.Plan.BatchId), default));
    var resumed = new FaultVolume(volume);
    True(!(await fixture.RunWith(fixture.History, [resumed], allowOpen: false)).AlreadyCompleted);
    Eq(0, resumed.PayloadCreates);
});
await Test("final snapshot change does not advance history", async dir =>
{
    var fixture = new Fixture(ArchiveLayout.LooseFiles, [("a", [1])]);
    var volume = new DirectoryArchiveVolume(Guid.NewGuid(), dir);
    await Throws<SourceChangedException>(() => ArchiveWriter.WriteAsync(fixture.Plan, fixture.History, [volume],
        (_, _, _) => ValueTask.FromResult<Stream>(new MemoryStream([1])),
        _ => ValueTask.FromResult(fixture.Plan.Source.AsEnumerable().Where(e => e.Path != "a"))));
    Eq<BackupManifest?>(null, fixture.History.ForScope(fixture.Plan.Scope).Latest);
    Eq<long?>(null, await volume.GetLengthAsync(ManifestCodec.CompletionPath(fixture.Plan.BatchId), default));
    var resumed = new FaultVolume(volume);
    await fixture.RunWith(fixture.History, [resumed], allowOpen: false);
    Eq(0, resumed.PayloadCreates);
});
await Test("fill a volume, append another, and verify both seals", async dir =>
{
    var fixture = new Fixture(ArchiveLayout.PaxTar, [("a", Bytes(32_000)), ("b", Bytes(32_000))], options: new(MaxPackMembers: 1));
    var first = new DirectoryArchiveVolume(Guid.NewGuid(), Path.Combine(dir, "one"), capacityBytes: 48_000, reservedBytes: 5_000);
    var second = new DirectoryArchiveVolume(Guid.NewGuid(), Path.Combine(dir, "two"), capacityBytes: 120_000, reservedBytes: 5_000);
    await Throws<ArchiveNeedsVolumeException>(() => fixture.Run(first));
    var retry = new FaultVolume(first);
    var result = await fixture.Run(retry, second);
    Eq(0, retry.PayloadCreates);
    Eq(first.VolumeId, result.Manifest.Entries.Single(e => e.Path == "a").Version!.Streams[0].Location.VolumeId);
    Eq(second.VolumeId, result.Manifest.CompletionVolumeId);
    Eq(2, result.Completion.VolumeSeals.Length);
    await Throws<InvalidDataException>(() => fixture.Run(second));
    await Throws<InvalidDataException>(() => fixture.Run(second, first));
});
await Test("mid-package media-full rolls over at a package boundary", async dir =>
{
    var fixture = new Fixture(ArchiveLayout.PaxTar, [("a", Bytes(200_000))]);
    var first = new FaultVolume(new DirectoryArchiveVolume(Guid.NewGuid(), Path.Combine(dir, "one")))
        { FailDataWriteOn = 1, InjectFull = true };
    var second = new DirectoryArchiveVolume(Guid.NewGuid(), Path.Combine(dir, "two"));
    var result = await fixture.Run(first, second);
    Eq(second.VolumeId, result.Manifest.CompletionVolumeId);
    Eq(1, result.Completion.VolumeSeals.Length);
    Eq(0, first.CommitCalls);
    Eq(1, Directory.EnumerateFiles(Path.Combine(dir, "one"), "0", SearchOption.AllDirectories).Count());
    var newHistory = new BackupHistory();
    True((await fixture.RunWith(newHistory, [first, second], allowSource: false)).AlreadyCompleted);
});
await Test("reject changed source and changed plan", async dir =>
{
    var fixture = new Fixture(ArchiveLayout.LooseFiles, [("a", [1, 2])]);
    var volume = new DirectoryArchiveVolume(Guid.NewGuid(), dir);
    await Throws<ArchiveSourceChangedException>(() => ArchiveWriter.WriteAsync(fixture.Plan, fixture.History, [volume],
        (_, _, _) => ValueTask.FromResult<Stream>(new MemoryStream([2, 1])), fixture.Observe));
    Eq<BackupManifest?>(null, fixture.History.ForScope(fixture.Plan.Scope).Latest);
    var different = new Fixture(ArchiveLayout.LooseFiles, [("a", [2, 1])], batch: fixture.Plan.BatchId);
    await Throws<InvalidDataException>(() => different.Run(volume));
    await fixture.Run(volume);
});
await Test("metadata-only incremental retains references and checkpoints", async dir =>
{
    var source = new (string, byte[])[] { ("a", [1, 2, 3]) };
    var full = new Fixture(ArchiveLayout.PaxTar, source);
    var first = new DirectoryArchiveVolume(Guid.NewGuid(), Path.Combine(dir, "one"));
    var second = new DirectoryArchiveVolume(Guid.NewGuid(), Path.Combine(dir, "two"));
    var prior = await full.Run(first);
    var next = new Fixture(ArchiveLayout.LooseFiles, source, history: full.History, mode: BackupMode.Incremental);
    var result = await next.RunWith(full.History, [second], allowOpen: false);
    Eq(prior.Manifest.BatchId, result.Manifest.BaselineBatchId);
    Eq(first.VolumeId, result.Manifest.Entries.Single(e => e.Path == "a").Version!.Streams[0].Location.VolumeId);
    Eq(second.VolumeId, result.Completion.VolumeSeals.Single().VolumeId);
    True(result.Manifest.Entries.Any(e => e.Path == "empty-dir" && e.Kind == EntryKind.Directory));
});

async Task Test(string name, Func<string, Task> run)
{
    await run(scratch.UniquePath());
    Console.WriteLine($"PASS {name}");
}

static async Task Throws<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}.");
}
static void Eq<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}, got {actual}.");
}
static void True(bool value) => Eq(true, value);
static byte[] Bytes(int n) => Enumerable.Range(0, n).Select(i => (byte)i).ToArray();

sealed class Fixture
{
    private static readonly FileTimes Times = new(133800000000000001, 133800000000000002, 133800000000000003);
    private readonly Dictionary<(string, string), byte[]> data = [];
    private readonly SourceEntry[] source;
    public BackupHistory History { get; }
    public BackupPlan Plan { get; }

    public Fixture(ArchiveLayout layout, (string Name, byte[] Bytes)[] files, bool ads = false, PlannerOptions? options = null,
        Guid? batch = null, BackupHistory? history = null, BackupMode mode = BackupMode.Full)
    {
        History = history ?? new BackupHistory();
        List<SourceEntry> entries = [new("", EntryKind.Directory, Times), new("empty-dir", EntryKind.Directory, Times)];
        foreach (var (name, bytes) in files)
        {
            var streams = ImmutableArray.CreateBuilder<SourceStream>();
            streams.Add(new("", bytes.Length, ManifestCodec.Sha256(bytes)));
            data.Add((name, ""), bytes);
            if (ads && name == files[0].Name)
            {
                byte[] alternate = [8, 9, 1];
                data.Add((name, "alt"), alternate);
                streams.Add(new("alt", alternate.Length, ManifestCodec.Sha256(alternate)));
            }
            entries.Add(new(name, EntryKind.File, Times, streams.ToImmutable()));
        }
        source = entries.ToArray();
        Plan = BackupPlanner.Plan(batch ?? Guid.NewGuid(), BackupScope.Create("fixture", [""]), mode, layout,
            ComparisonMode.Strict, source, History, [], options);
    }

    public ValueTask<IEnumerable<SourceEntry>> Observe(CancellationToken ct) => ValueTask.FromResult<IEnumerable<SourceEntry>>(source);
    public Task<ArchiveWriteResult> Run(params IArchiveVolume[] volumes) => RunWith(History, volumes);
    public Task<ArchiveWriteResult> RunWith(BackupHistory history, IArchiveVolume[] volumes, bool allowSource = true, bool allowOpen = true) =>
        ArchiveWriter.WriteAsync(Plan, history, volumes,
            (entry, stream, _) => ValueTask.FromResult<Stream>(allowSource && allowOpen
                ? new ForwardOnly(new MemoryStream(data[(entry.Path, stream.Name)])) : throw new Exception("Unexpected source open.")),
            ct => allowSource ? Observe(ct) : throw new Exception("Unexpected source observation."));
}

sealed class TestInterruption : IOException;

sealed class FaultVolume(DirectoryArchiveVolume inner) : IArchiveVolume
{
    public int PayloadCreates { get; private set; }
    public int CommitCalls { get; private set; }
    public int FailDataWriteOn { get; init; }
    public bool FailBeforeReceiptPublish { get; init; }
    public bool FailBeforeMarkerPublish { get; init; }
    public int UncertainAfterCommit { get; init; }
    public int UncertainBeforeCommit { get; init; }
    public bool InjectFull { get; init; }
    public Guid VolumeId => inner.VolumeId;
    public ValueTask<long> GetAvailableBytesAsync(CancellationToken ct) => inner.GetAvailableBytesAsync(ct);
    public ValueTask<long?> GetLengthAsync(string path, CancellationToken ct) => inner.GetLengthAsync(path, ct);
    public ValueTask<Stream> OpenReadAsync(string path, CancellationToken ct) => inner.OpenReadAsync(path, ct);
    public async ValueTask<Stream> CreateStagingAsync(string path, CancellationToken ct)
    {
        var native = await inner.CreateStagingAsync(path, ct);
        bool payload = path.Split('/').Length == 6;
        if (payload) PayloadCreates++;
        return new ForwardOnly(native, payload && PayloadCreates == FailDataWriteOn
            ? InjectFull ? new ArchiveVolumeFullException("Injected volume full.") : new TestInterruption() : null);
    }
    public ValueTask FlushStagingAsync(string path, CancellationToken ct) => inner.FlushStagingAsync(path, ct);
    public ValueTask PublishAsync(string staged, string final, bool replace, CancellationToken ct) =>
        (FailBeforeReceiptPublish && final.EndsWith("/volume.json", StringComparison.Ordinal)) ||
        (FailBeforeMarkerPublish && final.EndsWith("/complete.json", StringComparison.Ordinal))
            ? throw new TestInterruption() : inner.PublishAsync(staged, final, replace, ct);
    public ValueTask DiscardAsync(string path, CancellationToken ct) => inner.DiscardAsync(path, ct);
    public async ValueTask<VolumeCommit> CommitAsync(CancellationToken ct)
    {
        CommitCalls++;
        if (CommitCalls == UncertainBeforeCommit) return new(VolumeCommitStatus.Uncertain, 0);
        var committed = await inner.CommitAsync(ct);
        return CommitCalls == UncertainAfterCommit ? new(VolumeCommitStatus.Uncertain, 0) : committed;
    }
}

sealed class ForwardOnly(Stream stream, Exception? fail = null) : Stream
{
    public override bool CanRead => stream.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => stream.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Flush() => stream.Flush();
    public override int Read(byte[] buffer, int offset, int count) => stream.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => stream.ReadAsync(buffer, ct);
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        if (fail is not null && buffer.Length >= 4096)
        {
            await stream.WriteAsync(buffer[..1024], ct);
            throw fail;
        }
        await stream.WriteAsync(buffer, ct);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) stream.Dispose();
        base.Dispose(disposing);
    }
}

sealed class Scratch : IAsyncDisposable
{
    private readonly string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"ltexp-writing-{Guid.NewGuid():N}"));
    public string UniquePath() => Path.Combine(root, Guid.NewGuid().ToString("N"));
    public ValueTask DisposeAsync()
    {
        if (Path.GetDirectoryName(root) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
            throw new InvalidOperationException("Scratch path is outside the temporary directory.");
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        return ValueTask.CompletedTask;
    }
}
