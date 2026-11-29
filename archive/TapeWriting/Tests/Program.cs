using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using System.Security.Cryptography;
using System.Text;
using LTEXP.Archive.TapeWriting;
using LTEXP.Archive.Planning;
using LTEXP.Archive.Writing;

if (args.Length is < 1 or > 2 || args.Any(path => !Path.IsPathFullyQualified(path)))
    throw new ArgumentException("Supply the absolute file-driver writer path and, optionally, the absolute native headless reader path.");

string executable = args[0];
string? readerExecutable = args.Length == 2 ? args[1] : null;
var uuid = Guid.Parse("43e87143-3aa9-4afb-884e-c546d7a7f151");
var batch = Guid.NewGuid();
string root = $"/LTEXP/{batch:N}/";
string fixture = Path.Combine(Path.GetTempPath(), "LTEXP-writer-fixture-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fixture);
try
{
    BuildFixture(fixture, uuid);
    string before = HashRecords(fixture);
    await Throws<ArgumentException>(() => NativeArchiveVolume.OpenAsync(executable, "file:" + fixture, uuid, batch));
    try
    {
        await using var wrong = await NativeArchiveVolume.OpenFileFixtureAsync(executable, fixture, Guid.NewGuid(), batch);
        throw new Exception("Wrong UUID unexpectedly accepted.");
    }
    catch (IOException e) when (e.Message.Contains("validate_labels_and_index (-1014)", StringComparison.Ordinal)) { }
    Equal(before, HashRecords(fixture));
    Console.WriteLine("PASS wrong UUID rejected before fixture mutation");

    byte[] payload = new byte[2 * 1024 * 1024 + 321];
    new Random(1701).NextBytes(payload);
    string staged = root + "pending/session/0";
    string final = root + "files/nested/data.bin";
    uint committedGeneration;
    await using (var volume = await NativeArchiveVolume.OpenFileFixtureAsync(executable, fixture, uuid, batch))
    {
        Equal(9U, volume.InitialIndexGeneration);
        Equal(4096, volume.BlockSize);
        Equal<long?>(null, await volume.GetLengthAsync(final, default));
        Check(await volume.GetAvailableBytesAsync(default) > 0, "capacity query");
        Equal(VolumeCommitStatus.AlreadyCommitted, (await volume.CommitAsync(default)).Status);
        Check(volume.LastCommitEvidence is { EngineSkippedWrite: true, BeforeDirty: false }, "clean skipped sync");
        await Throws<ArgumentException>(() => volume.CreateStagingAsync(root + "pending/../escape", default).AsTask());
        await Write(volume, staged, payload);
        Equal<long?>(payload.Length, await volume.GetLengthAsync(staged, default));
        await volume.PublishAsync(staged, final, false, default);
        Equal<long?>(null, await volume.GetLengthAsync(staged, default));
        string discard = root + "pending/incomplete";
        await Write(volume, discard, new byte[] { 3, 4, 5 });
        await volume.DiscardAsync(discard, default);
        await volume.DiscardAsync(discard, default);
        Equal<long?>(null, await volume.GetLengthAsync(discard, default));
        var committed = await volume.CommitAsync(default);
        Console.WriteLine(committed.Detail);
        Equal(VolumeCommitStatus.Committed, committed.Status);
        Check(volume.LastCommitEvidence is { BeforeDirty: true, AfterDirty: false, SuccessfulIndexWrites: > 0 }, "explicit write evidence");
        committedGeneration = checked((uint)committed.IndexGeneration);
    }
    Console.WriteLine("PASS streamed write, rename, discard and committed generation");
    if (readerExecutable is not null)
        await CheckWithNativeReader(readerExecutable, fixture, uuid, committedGeneration, final, 0, payload);

    await using (var reopened = await NativeArchiveVolume.OpenFileFixtureAsync(executable, fixture, uuid, batch))
    {
        Equal(committedGeneration, reopened.InitialIndexGeneration);
        Equal<long?>(payload.Length, await reopened.GetLengthAsync(final, default));
        await using var stream = await reopened.OpenReadAsync(final, default);
        byte[] actual = await SHA256.HashDataAsync(stream);
        Check(actual.SequenceEqual(SHA256.HashData(payload)), "payload readback digest");
    }
    Console.WriteLine("PASS reopened index and matching streamed payload digest");

    // A new checkpoint replaces its old file atomically. Closing with staged data does not commit it.
    await using (var reopened = await NativeArchiveVolume.OpenFileFixtureAsync(executable, fixture, uuid, batch))
    {
        string receiptPath = root + "volume.json";
        await Write(reopened, staged, new byte[] { 1 });
        await reopened.PublishAsync(staged, receiptPath, false, default);
        Equal(VolumeCommitStatus.Committed, (await reopened.CommitAsync(default)).Status);
        await Write(reopened, staged, new byte[] { 2, 3 });
        await Throws<IOException>(() => reopened.PublishAsync(staged, receiptPath, false, default).AsTask());
        await reopened.PublishAsync(staged, receiptPath, true, default);
        var evidence = await reopened.CommitAsync(default);
        Equal(VolumeCommitStatus.Committed, evidence.Status);
        committedGeneration = checked((uint)evidence.IndexGeneration);
        await Write(reopened, staged, new byte[] { 4, 5, 6 });
    }
    await using (var reopened = await NativeArchiveVolume.OpenFileFixtureAsync(executable, fixture, uuid, batch))
    {
        Equal(committedGeneration, reopened.InitialIndexGeneration);
        Equal<long?>(null, await reopened.GetLengthAsync(staged, default));
        Equal<long?>(2L, await reopened.GetLengthAsync(root + "volume.json", default));
        await Write(reopened, staged, new byte[] { 7, 8 });
        await reopened.PublishAsync(staged, root + "files/retried", false, default);
        Equal(VolumeCommitStatus.Committed, (await reopened.CommitAsync(default)).Status);
    }
    Console.WriteLine("PASS cumulative checkpoint replacement and reopen after uncommitted payload");

    await WithFixtureFault("LTEXP_FIXTURE_NO_SPACE", async () =>
    {
        await using var volume = await NativeArchiveVolume.OpenFileFixtureAsync(executable, fixture, uuid, batch);
        await Throws<ArchiveVolumeFullException>(() => Write(volume, staged, [1, 2, 3]));
        await volume.DiscardAsync(staged, default);
        Equal<long?>(null, await volume.GetLengthAsync(staged, default));
    });
    Console.WriteLine("PASS simulated no-space result maps to ArchiveVolumeFullException");

    await WithFixtureFault("LTEXP_FIXTURE_SKIP_DIRTY_SYNC", async () =>
    {
        await using var volume = await NativeArchiveVolume.OpenFileFixtureAsync(executable, fixture, uuid, batch);
        uint generation = volume.InitialIndexGeneration;
        await Write(volume, staged, [1, 2, 3]);
        var skipped = await volume.CommitAsync(default);
        Equal(VolumeCommitStatus.Uncertain, skipped.Status);
        Equal((ulong)generation, skipped.IndexGeneration);
        Check(volume.LastCommitEvidence is { EngineSkippedWrite: true, BeforeDirty: true, AfterDirty: true }, "dirty skipped sync");
        await Throws<IOException>(() => volume.GetLengthAsync(staged, default).AsTask());
    });
    Console.WriteLine("PASS simulated dirty sync skip stays uncertain and requires reopen");

    byte[] contents = Encoding.UTF8.GetBytes("through ArchiveWriter");
    DataLocation tarMember;
    uint completionGeneration;
    await using (var volume = await NativeArchiveVolume.OpenFileFixtureAsync(executable, fixture, uuid, Guid.NewGuid()))
    {

        var times = new FileTimes(133_900_000_000_000_000, 133_900_000_000_000_002, 133_900_000_000_000_003);
        SourceEntry[] source = [new("", EntryKind.Directory, times), new("source.txt", EntryKind.File, times,
            [new("", contents.Length, ManifestCodec.Sha256(contents))])];
        var history = new BackupHistory();
        var plan = BackupPlanner.Plan(volume.BatchId, BackupScope.Create("fixture", [""]), BackupMode.Full,
            ArchiveLayout.PaxTar, ComparisonMode.Strict, source, history,
            [new(uuid, await volume.GetAvailableBytesAsync(default), 0)]);
        var result = await ArchiveWriter.WriteAsync(plan, history, [volume],
            (_, _, _) => ValueTask.FromResult<Stream>(new MemoryStream(contents)),
            _ => ValueTask.FromResult<IEnumerable<SourceEntry>>(source));
        Equal(plan.BatchId, result.Manifest.BatchId);
        Equal(plan.BatchId, history.ForScope(plan.Scope).Latest!.BatchId);
        tarMember = result.Manifest.Entries.Single(entry => entry.Path == "source.txt").Version!.Streams.Single().Location;
        completionGeneration = (volume.LastCommitEvidence ?? throw new Exception("Missing completion generation.")).AfterGeneration;
    }
    Console.WriteLine("PASS ArchiveWriter publishes portable completion records through the managed backend");
    if (readerExecutable is not null)
        await CheckWithNativeReader(readerExecutable, fixture, uuid, completionGeneration, tarMember.TapePath, tarMember.DataOffset, contents);
}
finally
{
    string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
    if (string.Equals(Path.GetDirectoryName(fixture), temp, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(fixture).StartsWith("LTEXP-writer-fixture-", StringComparison.Ordinal))
        Directory.Delete(fixture, recursive: true);
}

static async Task CheckWithNativeReader(string executable, string fixture, Guid uuid, uint generation,
    string tapePath, long offset, byte[] expected)
{
    string snapshot = HashRecords(fixture);
    var start = new ProcessStartInfo(executable)
    {
        UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        WorkingDirectory = Path.GetDirectoryName(executable)!
    };
    start.ArgumentList.Add("file");
    start.ArgumentList.Add(fixture);
    start.Environment["PATH"] = Environment.SystemDirectory;
    using var reader = Process.Start(start) ?? throw new IOException("Could not start native reader.");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var ct = timeout.Token;
    var diagnostics = reader.StandardError.ReadToEndAsync(ct);
    var output = reader.StandardOutput.BaseStream;
    reader.StandardInput.NewLine = "\n";
    reader.StandardInput.AutoFlush = true;
    try
    {
        var (ready, _) = await ReadReaderFrame(output, ct);
        Check(ready.GetProperty("event").GetString() == "ready", $"Reader startup failed: {ready}");
        Equal(uuid, ready.GetProperty("uuid").GetGuid());
        Equal(generation, ready.GetProperty("generation").GetUInt32());

        await reader.StandardInput.WriteLineAsync("index".AsMemory(), ct);
        using var indexBytes = new MemoryStream();
        while (true)
        {
            var (header, chunk) = await ReadReaderFrame(output, ct);
            Equal("ok", header.GetProperty("status").GetString());
            if (header.GetProperty("event").GetString() == "index") break;
            Equal("index_chunk", header.GetProperty("event").GetString());
            indexBytes.Write(chunk);
        }
        indexBytes.Position = 0;
        var xml = XDocument.Load(indexBytes).Root!;
        Equal(uuid, Guid.Parse(xml.Element("volumeuuid")!.Value));
        Equal(generation, (uint)xml.Element("generationnumber")!);

        await reader.StandardInput.WriteLineAsync($"read\t{offset}\t{expected.Length}\t{tapePath}".AsMemory(), ct);
        var (read, actual) = await ReadReaderFrame(output, ct);
        Equal("read", read.GetProperty("event").GetString());
        Equal("ok", read.GetProperty("status").GetString());
        Check(expected.AsSpan().SequenceEqual(actual), "Native reader returned different bytes.");

        await reader.StandardInput.WriteLineAsync("close".AsMemory(), ct);
        var (closed, _) = await ReadReaderFrame(output, ct);
        Equal("closed", closed.GetProperty("event").GetString());
        Equal("ok", closed.GetProperty("status").GetString());
        foreach (string counter in new[] { "blockedWrites", "indexWriteAttempts", "releaseErrors" })
            Equal(0, closed.GetProperty(counter).GetInt32());
        await reader.WaitForExitAsync(ct);
        Equal(0, reader.ExitCode);
        Equal(snapshot, HashRecords(fixture));
        Console.WriteLine($"PASS fresh native reader at generation {generation} matched {actual.Length} bytes (SHA-256 {ManifestCodec.Sha256(actual)}); fixture unchanged");
    }
    catch (Exception error)
    {
        reader.StandardInput.Close();
        if (!reader.HasExited) reader.Kill();
        await reader.WaitForExitAsync(CancellationToken.None);
        string detail = diagnostics.IsCompletedSuccessfully ? diagnostics.Result : "(reader diagnostics unavailable)";
        throw new IOException($"Cross-engine fixture validation failed. {detail}", error);
    }
}

static async Task<(JsonElement Header, byte[] Data)> ReadReaderFrame(Stream output, CancellationToken ct)
{
    var line = new List<byte>();
    var single = new byte[1];
    while (true)
    {
        await output.ReadExactlyAsync(single, ct);
        if (single[0] == '\n') break;
        if (line.Count == 8192) throw new InvalidDataException("Reader response header is too long.");
        line.Add(single[0]);
    }
    using var json = JsonDocument.Parse(line.ToArray());
    var header = json.RootElement.Clone();
    int length = header.GetProperty("bytes").GetInt32();
    if (length is < 0 or > 4 * 1024 * 1024) throw new InvalidDataException("Invalid reader frame length.");
    var data = new byte[length];
    await output.ReadExactlyAsync(data, ct);
    return (header, data);
}

static async Task WithFixtureFault(string setting, Func<Task> call)
{
    string? prior = Environment.GetEnvironmentVariable(setting);
    Environment.SetEnvironmentVariable(setting, "1");
    try { await call(); }
    finally { Environment.SetEnvironmentVariable(setting, prior); }
}

static async Task Write(IArchiveVolume volume, string path, byte[] payload)
{
    await using (var stream = await volume.CreateStagingAsync(path, default))
    {
        for (int position = 0; position < payload.Length; position += 7001)
            await stream.WriteAsync(payload.AsMemory(position, Math.Min(7001, payload.Length - position)));
    }
    await volume.FlushStagingAsync(path, default);
}

static void BuildFixture(string root, Guid uuid)
{
    File.WriteAllBytes(Path.Combine(root, "attr_0_9"), new byte[] { 0, 9, 0, 0, 4, 0, 0, 0, 1 });
    const string time = "2020-01-01T00:00:00.000000000Z";
    string ansi = ("VOL1ABC123".PadRight(24) + "LTFS").PadRight(80);
    string times = string.Concat(new[] { "creationtime", "changetime", "modifytime", "accesstime", "backuptime" }
        .Select(key => $"<{key}>{time}</{key}>"));
    void Record(int partition, int block, char kind, string value = "") =>
        File.WriteAllBytes(Path.Combine(root, $"{partition}_{block}_{kind}"), Encoding.UTF8.GetBytes(value));
    for (int part = 0; part < 2; part++)
    {
        char id = "ab"[part];
        Record(part, 0, 'R', ansi);
        Record(part, 1, 'F');
        Record(part, 2, 'R', $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <ltfslabel version="2.4.0"><creator>LTEXP file fixture</creator><formattime>{time}</formattime><volumeuuid>{uuid}</volumeuuid><location><partition>{id}</partition></location><partitions><index>a</index><data>b</data></partitions><blocksize>4096</blocksize><compression>false</compression></ltfslabel>
            """);
        Record(part, 3, 'F');
        Record(part, 4, 'F');
        string back = part == 0 ? "<previousgenerationlocation><partition>b</partition><startblock>5</startblock></previousgenerationlocation>" : "";
        Record(part, 5, 'R', $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <ltfsindex version="2.4.0"><creator>LTEXP file fixture</creator><volumeuuid>{uuid}</volumeuuid><generationnumber>9</generationnumber><updatetime>{time}</updatetime><location><partition>{id}</partition><startblock>5</startblock></location>{back}<allowpolicyupdate>false</allowpolicyupdate><highestfileuid>1</highestfileuid><directory><name>fixture</name><readonly>false</readonly>{times}<fileuid>1</fileuid><contents></contents></directory></ltfsindex>
            """);
        Record(part, 6, 'F');
        Record(part, 7, 'E');
    }
}

static string HashRecords(string directory) => string.Join('\n', Directory.EnumerateFiles(directory).Order(StringComparer.Ordinal)
    .Select(path => Path.GetFileName(path) + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))));

static async Task Throws<T>(Func<Task> call) where T : Exception
{
    try { await call(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}.");
}

static void Check(bool value, string description)
{
    if (!value) throw new Exception(description);
}

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}, observed {actual}.");
}




