using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using LTEXP.Archive.Planning;
using LTEXP.Cli;
using LTEXP.Restore;

internal static partial class Program
{
    private static async Task RecoversAcrossTapeSwaps()
    {
        using var scratch = new Scratch();
        var fixture = new RecoveryFixture(scratch);
        var first = fixture.Session(fixture.A);
        var report = await fixture.Run(first);
        Equal("awaiting-volume", report.Status);
        Equal(fixture.A, report.Inserted);
        True(report.Pending.SequenceEqual([fixture.B]));
        True(first.Closed && first.Calls.SequenceEqual([4096L, 3072, 512]));
        True(!Directory.Exists(fixture.Destination));
        Equal("9", report.MainBytes);
        Equal("7", report.AlternateBytes);
        string state = fixture.Destination + ".ltexp-tape-recover";
        string baseFile = Path.Join(state, "tree", "picked", "b.txt");
        Equal("beta", File.ReadAllText(baseFile));
        Equal("sidecar", File.ReadAllText(baseFile + ":notes:$DATA"));
        True(!Directory.EnumerateFiles(state, "stream-*").Any());
        FileIdentity before = FileId(baseFile);

        var wrong = fixture.Session(Guid.NewGuid());
        report = await fixture.Run(wrong);
        Equal("awaiting-volume", report.Status);
        True(wrong.Closed && wrong.Calls.Count == 0);
        await Throws<IOException>(() => fixture.Run(null, "picked/a.txt"));
        var second = fixture.Session(fixture.B);
        report = await fixture.Run(second);
        Equal("complete", report.Status);
        True(second.Closed && second.Calls.SequenceEqual([512L]));
        Equal("alpha", File.ReadAllText(Path.Join(fixture.Destination, "picked", "a.txt")));
        Equal("beta", File.ReadAllText(Path.Join(fixture.Destination, "picked", "b.txt")));
        Equal("other", File.ReadAllText(Path.Join(fixture.Destination, "picked", "c.txt")));
        Equal("5", report.MainBytes);
        Equal("0", report.AlternateBytes);
        Equal(before, FileId(Path.Join(fixture.Destination, "picked", "b.txt")));
        Equal("sidecar", File.ReadAllText(Path.Join(fixture.Destination, "picked", "b.txt") + ":notes:$DATA"));
        True(Directory.Exists(Path.Join(fixture.Destination, "picked", "empty")));
        Equal(fixture.Times.Modified, Directory.GetLastWriteTimeUtc(Path.Join(fixture.Destination, "picked", "empty")).ToFileTimeUtc());
        True(!File.Exists(Path.Join(fixture.Destination, "unselected.txt")));
        Equal("complete", (await fixture.Run(null)).Status);
        // Replay a crash after the tree rename but before the completed marker was written.
        File.Delete(Path.Join(state, "complete"));
        Equal("complete", (await fixture.Run(null)).Status);
        Equal(before, FileId(Path.Join(fixture.Destination, "picked", "b.txt")));

    }

    private static async Task RecoveryChecksHistoryBeforeOpeningMedia()
    {
        using var scratch = new Scratch();
        var fixture = new RecoveryFixture(scratch);
        await Throws<ArgumentException>(() => fixture.Run(null, "missing"));
        File.Delete(fixture.ReceiptPath);
        await Throws<FileNotFoundException>(() => fixture.Run(null));
        var foreign = fixture.Destination + ".ltexp-tape-recover";
        Directory.CreateDirectory(foreign);
        File.WriteAllText(Path.Join(foreign, "keep"), "owned by someone else");
        fixture.SaveReceipt();
        Directory.CreateDirectory(fixture.Destination);
        string stream = fixture.Destination + ":keep:$DATA";
        File.WriteAllText(stream, "directory stream");
        await Throws<IOException>(() => fixture.Run(null), error => error.Message.Contains("named stream", StringComparison.Ordinal));
        Equal("directory stream", File.ReadAllText(stream));
        File.Delete(stream);
        await Throws<IOException>(() => fixture.Run(null));
        Equal("owned by someone else", File.ReadAllText(Path.Join(foreign, "keep")));
    }

    private static async Task RecoveryRetriesFailedCloseAndDamagedCheckpoint()
    {
        using var scratch = new Scratch();
        var fixture = new RecoveryFixture(scratch);
        var first = fixture.Session(fixture.A, failClose: true);
        await Throws<IOException>(() => fixture.Run(first), error => error.Message == "Fixture close failed.");
        True(first.Closed && first.Calls.Count == 3);
        var aReceipt = Path.Join(fixture.Destination + ".ltexp-tape-recover", "volume-" + fixture.A.ToString("N"));
        True(File.Exists(aReceipt));
        var retry = fixture.Session(fixture.A);
        var resumed = await fixture.Run(retry);
        Equal("awaiting-volume", resumed.Status);
        Equal("0", resumed.MainBytes);
        Equal("0", resumed.AlternateBytes);
        True(retry.Closed && retry.Calls.Count == 0 && File.Exists(aReceipt));
        string state = fixture.Destination + ".ltexp-tape-recover";
        string damaged = Path.Join(state, "tree", "picked", "a.txt");
        File.WriteAllText(damaged, "wrong");
        var second = fixture.Session(fixture.B);
        var report = await fixture.Run(second);
        True(report.Pending.SequenceEqual([fixture.A]) && !Directory.Exists(fixture.Destination));
        var repair = fixture.Session(fixture.A);
        Equal("complete", (await fixture.Run(repair)).Status);
        True(repair.Calls.SequenceEqual([512L]));
    }

    private sealed class RecoveryFixture
    {
        public Guid A { get; } = Guid.NewGuid();
        public Guid B { get; } = Guid.NewGuid();
        private Guid Batch { get; } = Guid.NewGuid();
        public FileTimes Times { get; } = new(133177819971234567, 133177819971234568, 133177819971234569);
        private string Manifest { get; }
        private string History { get; }
        public string Destination { get; }
        public string ReceiptPath => Path.Join(History, Batch.ToString("N") + ".ltexp-record");
        private CatalogRecord Receipt { get; }
        private const ulong CurrentGeneration = 6;
        private readonly Dictionary<Guid, List<FixtureStream>> datasets = [];

        public RecoveryFixture(Scratch scratch)
        {
            Manifest = scratch.Child("manifest.json");
            History = scratch.Child("history");
            Destination = scratch.Child("restored");
            Directory.CreateDirectory(History);
            Guid Unit(string firstPath) => new(System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes($"{Batch:N}\0{ArchiveLayout.PaxTar}\0{firstPath}")).AsSpan(0, 16), bigEndian: true);
            Guid unitA = Unit("picked/a.txt"), unitB = Unit("picked/c.txt");
            ManifestEntry first = FileEntry("picked/a.txt", A, unitA, ("", 512, 50, "alpha"));
            ManifestEntry second = FileEntry("picked/b.txt", A, unitA, ("", 3072, 40, "beta"), ("notes", 4096, 30, "sidecar"));
            ManifestEntry third = FileEntry("picked/c.txt", B, unitB, ("", 512, 40, "other"));
            ManifestEntry unselected = FileEntry("unselected.txt", B, unitB, ("", 2048, 50, "unselected"));
            ManifestEntry DirectoryEntry(string path) => new(path, EntryKind.Directory, Times);
            var manifest = new BackupManifest(ManifestCodec.CurrentVersion, Batch, BackupScope.Create("fixture", [""]),
                BackupMode.Full, ArchiveLayout.PaxTar, ComparisonMode.Strict, null, null, B,
                [DirectoryEntry(""), DirectoryEntry("picked"), first, second, third, DirectoryEntry("picked/empty"), unselected]);
            string hash = new('a', 64);
            byte[] manifestBytes = ManifestCodec.Encode(manifest);
            byte[] a = MakeVolume(A, unitA, [first, second]);
            byte[] b = MakeVolume(B, unitB, [third, unselected]);
            byte[] marker = ManifestCodec.Encode(new CompletionMarker(ManifestCodec.CurrentVersion, Batch, B,
                ManifestCodec.Sha256(manifestBytes), [new(A, ManifestCodec.Sha256(a), 3), new(B, ManifestCodec.Sha256(b), 3)]));
            var receipt = new IndexReceipt(B, CurrentGeneration, IndexCommitOutcome.PreviouslyVerified,
                [Indexed(ManifestCodec.BackupPath(Batch), manifestBytes), Indexed(ManifestCodec.CompletionPath(Batch), marker),
                Indexed(ManifestCodec.VolumePath(Batch), b)]);
            Receipt = new CatalogRecord(manifestBytes, marker, b, receipt);
            File.WriteAllBytes(Manifest, manifestBytes);
            SaveReceipt();

            byte[] MakeVolume(Guid volume, Guid unit, ManifestEntry[] entries) => ManifestCodec.Encode(new VolumeManifest(
                ManifestCodec.CurrentVersion, Batch, volume, hash,
                [new CommittedUnit(unit, 8192, entries.Select(e => new CommittedFile(e.Path, e.Version!)).ToImmutableArray())]));
            static IndexedObject Indexed(string path, byte[] data) => new(path, data.Length, ManifestCodec.Sha256(data));
        }

        public void SaveReceipt() => File.WriteAllBytes(ReceiptPath, JsonSerializer.SerializeToUtf8Bytes(Receipt));

        private ManifestEntry FileEntry(string path, Guid volume, Guid unit, params (string Name, long Offset, int Block, string Text)[] streams)
        {
            string version = ManifestCodec.Sha256(Encoding.UTF8.GetBytes(Batch.ToString("N") + "\0" + path));
            string tapePath = $"/LTEXP/{Batch:N}/packs/{unit:N}.tar";
            if (!datasets.TryGetValue(volume, out var data)) datasets.Add(volume, data = []);
            var result = new List<ArchivedStream>();
            foreach (var stream in streams)
            {
                string member = stream.Name == "" ? "files/" + path : ExternalMemberNaming(version, stream.Name);
                byte[] bytes = Encoding.UTF8.GetBytes(stream.Text);
                data.Add(new FixtureStream(tapePath, stream.Offset, stream.Block, bytes));
                result.Add(new ArchivedStream(stream.Name, bytes.Length, ManifestCodec.Sha256(bytes),
                    new DataLocation(volume, unit, ArchiveLayout.PaxTar, tapePath, member, stream.Offset, bytes.Length)));
            }
            return new ManifestEntry(path, EntryKind.File, Times, new FileVersion(version, Batch, result.ToImmutableArray()));
        }

        private static string ExternalMemberNaming(string version, string stream) => "streams/" + version + "/" +
            ManifestCodec.Sha256(Encoding.UTF8.GetBytes(stream));

        public RecoverySession Session(Guid volume, bool failClose = false) => new(volume, CurrentGeneration,
            datasets.GetValueOrDefault(volume) ?? [], failClose);

        public async Task<(string Status, Guid? Inserted, Guid[] Pending, string MainBytes, string AlternateBytes)> Run(RecoverySession? session, string selection = "picked")
        {
            var args = new Arguments(["--manifest", Manifest, "--history", History, "--device", "TAPE0", "--destination", Destination, "--select", selection],
                ["--manifest", "--history", "--device", "--destination", "--select"]);
            using var writer = new StringWriter();
            await TapeRestoreJob.Run(args, (_, _) => Task.FromResult<TapeJob.ITapeSession>(session ??
                throw new ContractFailure("Opened a session where no volume should be read.")), writer, default);
            using JsonDocument report = JsonDocument.Parse(writer.ToString());
            JsonElement root = report.RootElement;
            return (root.GetProperty("status").GetString()!,
                root.GetProperty("insertedVolumeUuid") is { ValueKind: JsonValueKind.String } inserted ? inserted.GetGuid() : null,
                root.GetProperty("pendingVolumeUuids").EnumerateArray().Select(item => item.GetGuid()).ToArray(),
                root.GetProperty("mainPayloadBytesWritten").GetString()!, root.GetProperty("alternatePayloadBytesWritten").GetString()!);
        }
    }

    private static FileIdentity FileId(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        True(GetIdentity(handle, 18, out FileIdentity id, 24));
        return id;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private readonly record struct FileIdentity(ulong Volume, ulong Low, ulong High);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetIdentity(Microsoft.Win32.SafeHandles.SafeFileHandle handle, int kind, out FileIdentity identity, uint size);

    private sealed record FixtureStream(string Path, long Offset, int Block, byte[] Bytes);

    private sealed class RecoverySession : TapeJob.ITapeSession
    {
        private readonly IReadOnlyList<FixtureStream> dataset;
        private readonly bool failClose;
        public LtfsIndex Index { get; }
        public LtfsVolumeVersion Version => Index.Version;
        public bool Closed { get; private set; }
        public List<long> Calls { get; } = [];

        public RecoverySession(Guid volume, ulong generation, IReadOnlyList<FixtureStream> dataset, bool failClose)
        {
            this.dataset = dataset;
            this.failClose = failClose;
            string entries = string.Concat(dataset.GroupBy(item => item.Path).Select(group =>
                $"<file><name>{Path.GetFileName(group.Key)}</name><length>8192</length><extentinfo>" +
                string.Concat(group.Select(item => Extent(item.Block, item.Offset, item.Bytes.Length))) + "</extentinfo></file>"));
            string tree = dataset.Count == 0 ? "" : "<directory><name>LTEXP</name><contents><directory><name>" +
                dataset[0].Path.Split('/')[2] + "</name><contents><directory><name>packs</name><contents>" + entries +
                "</contents></directory></contents></directory></contents></directory>";
            using var xml = new MemoryStream(Encoding.UTF8.GetBytes($"<ltfsindex><volumeuuid>{volume}</volumeuuid><generationnumber>{generation}</generationnumber><directory><contents>{tree}</contents></directory></ltfsindex>"));
            Index = LtfsXml.ParseIndex(xml, new LtfsVolumeLabel(volume, 8));
        }

        public ValueTask DisposeAsync()
        {
            Closed = true;
            if (failClose) throw new IOException("Fixture close failed.");
            return ValueTask.CompletedTask;
        }

        public ValueTask<int> ReadAsync(string path, long offset, Memory<byte> destination, CancellationToken token)
        {
            Calls.Add(offset);
            FixtureStream source = dataset.Single(item => item.Path == path && item.Offset == offset);
            source.Bytes.CopyTo(destination);
            return ValueTask.FromResult(source.Bytes.Length);
        }
    }
}





