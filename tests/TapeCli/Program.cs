using System.Text;
using System.Text.Json;
using LTEXP.Cli;
using LTEXP.Restore;

internal static partial class Program
{
    private static readonly Guid Volume = Guid.Parse("88b0f469-2f38-4d48-99be-3247a661d3a4");
    private const ulong Generation = 7;
    private const long Large = 5_368_709_120;
    private static string LabelText => $"<ltfslabel><volumeuuid>{Volume}</volumeuuid><blocksize>8</blocksize></ltfslabel>";
    private static string IndexText => $"""
        <ltfsindex version="2.4.0"><volumeuuid>{Volume}</volumeuuid><generationnumber>{Generation}</generationnumber>
          <directory><contents>
            <file><name>hello world.txt</name><length>5</length><fileuid>7</fileuid><extentinfo>{Extent(77, 0, 5)}</extentinfo></file>
            <file><name>pack.tar</name><length>{Large + 10}</length><fileuid>8</fileuid><extentinfo>
               {Extent(60, Large, 3)}{Extent(40, Large + 5, 3)}
            </extentinfo></file>
          </contents></directory>
        </ltfsindex>
        """;
    private static string Extent(int block, long offset, int length) => $"""
        <extent><partition>b</partition><startblock>{block}</startblock><byteoffset>0</byteoffset>
        <bytecount>{length}</bytecount><fileoffset>{offset}</fileoffset></extent>
        """;

    private static async Task<int> Main(string[] args)
    {
        if (args is ["--native-fixture", var helper, var fixture, var output])
        {
            await NativeFixture(helper, fixture, output);
            return 0;
        }
        if (args.Length != 0) return await FakeHelper(args);
        (string Name, Func<Task> Test)[] tests = [
            (nameof(InfoUsesBoundIndex), InfoUsesBoundIndex),
            (nameof(InfoExportsIndexedExtents), InfoExportsIndexedExtents),
            (nameof(ReadExportsFullFile), ReadExportsFullFile),
            (nameof(RestorePlansRangesInPhysicalOrder), RestorePlansRangesInPhysicalOrder),
            (nameof(RejectsWrongVolumeOrGeneration), RejectsWrongVolumeOrGeneration),
            (nameof(RejectsUnsafeOutputsAndMalformedRange), RejectsUnsafeOutputsAndMalformedRange),
            (nameof(CancelsAndClosesSession), CancelsAndClosesSession),
            (nameof(NativeProtocolRoundTrip), NativeProtocolRoundTrip),
            (nameof(NativeProtocolRejectsBadAndShortFrames), NativeProtocolRejectsBadAndShortFrames),
            (nameof(NativeProtocolCooperativeCancel), NativeProtocolCooperativeCancel),
            (nameof(RecoversAcrossTapeSwaps), RecoversAcrossTapeSwaps),
            (nameof(RecoveryChecksHistoryBeforeOpeningMedia), RecoveryChecksHistoryBeforeOpeningMedia),
            (nameof(RecoveryRetriesFailedCloseAndDamagedCheckpoint), RecoveryRetriesFailedCloseAndDamagedCheckpoint),
        ];
        int failures = 0;
        foreach (var test in tests)
        {
            try { await test.Test(); Console.WriteLine($"PASS {test.Name}"); }
            catch (Exception e) { Console.Error.WriteLine($"FAIL {test.Name}: {e}"); failures++; }
        }
        Console.WriteLine($"{tests.Length - failures}/{tests.Length} tests passed.");
        return failures == 0 ? 0 : 1;
    }

    private static async Task InfoUsesBoundIndex()
    {
        var fixture = new Session();
        using var output = new StringWriter();
        await Run("tape-info", fixture, output, ["--device", @"\\.\tape000"]);
        using var report = JsonDocument.Parse(output.ToString());
        Equal("TAPE0", report.RootElement.GetProperty("device").GetString());
        Equal(Volume, report.RootElement.GetProperty("volumeUuid").GetGuid());
        Equal(Generation, report.RootElement.GetProperty("generation").GetUInt64());
        Equal(2, report.RootElement.GetProperty("fileCount").GetInt32());
        True(fixture.Closed && fixture.Calls.Count == 0);
    }

    private static async Task InfoExportsIndexedExtents()
    {
        using var scratch = new Scratch();
        var fixture = new Session();
        string path = scratch.Child("extents.json");
        using var output = new StringWriter();
        await Run("tape-info", fixture, output, ["--device", "TAPE0", "--map-out", path]);
        using var map = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = map.RootElement;
        Equal(Volume, root.GetProperty("VolumeUuid").GetGuid());
        Equal(Generation, root.GetProperty("Generation").GetUInt64());
        var file = root.GetProperty("Files").EnumerateArray().Single(item => item.GetProperty("Path").GetString() == "/hello world.txt");
        var extent = file.GetProperty("Extents")[0];
        Equal(5L, file.GetProperty("Length").GetInt64());
        Equal("b", extent.GetProperty("Partition").GetString());
        Equal(0L, extent.GetProperty("FileOffset").GetInt64());
        True(fixture.Closed && fixture.Calls.Count == 0);
    }

    private static async Task ReadExportsFullFile()
    {
        using var scratch = new Scratch();
        var fixture = new Session();
        string path = scratch.Child("hello.txt");
        using var output = new StringWriter();
        await Run("tape-read", fixture, output, ["--device", "TAPE0", "--path", "/hello world.txt", "--output", path]);
        Equal("hello", File.ReadAllText(path));
        True(fixture.Calls.All(call => call.Path == "/hello world.txt") && fixture.Closed);
        using var report = JsonDocument.Parse(output.ToString());
        Equal("3", report.RootElement.GetProperty("readCalls").GetString());
        Equal("5", report.RootElement.GetProperty("sourceBytesRead").GetString());
    }

    private static async Task RestorePlansRangesInPhysicalOrder()
    {
        using var scratch = new Scratch();
        var fixture = new Session();
        string ranges = scratch.Document(Ranges(Volume, Generation, "nested/one.bin", "two.bin"));
        string target = scratch.Child("restore");
        using var output = new StringWriter();
        await Run("tape-restore", fixture, output, ["--device", "TAPE0", "--ranges", ranges, "--destination", target]);
        True(File.ReadAllBytes(Path.Join(target, "nested", "one.bin")).SequenceEqual(new byte[] { 11, 12, 13, 0, 0, 16, 17, 18 }));
        True(File.ReadAllBytes(Path.Join(target, "two.bin")).SequenceEqual(new byte[] { 16, 17 }));
        True(fixture.Calls.Select(call => call.Offset).SequenceEqual(new long[] { Large + 5, Large + 7, Large, Large + 2 }));
        True(fixture.Closed);
    }

    private static async Task RejectsWrongVolumeOrGeneration()
    {
        using var scratch = new Scratch();
        foreach (string json in new[] { Ranges(Guid.NewGuid(), Generation, "one.bin"), Ranges(Volume, Generation + 1, "one.bin") })
        {
            var fixture = new Session();
            string ranges = scratch.Document(json);
            string output = scratch.Child("restore");
            await Throws<InvalidDataException>(() => Run("tape-restore", fixture, TextWriter.Null,
                ["--device", "TAPE0", "--ranges", ranges, "--destination", output]));
            True(fixture.Closed && fixture.Calls.Count == 0 && !Directory.Exists(output));
        }
    }

    private static async Task RejectsUnsafeOutputsAndMalformedRange()
    {
        using var scratch = new Scratch();
        string target = scratch.Child("restore");
        string[] invalid = [Ranges(Volume, Generation, "../escape"), Ranges(Volume, Generation, "out:ads"),
            Ranges(Volume, Generation, "one").Replace("\"length\":8,", ""),
            Ranges(Volume, Generation, "one").Replace("\"fileUid\":8", "\"typo\":8")];
        foreach (string json in invalid)
        {
            string path = scratch.Document(json);
            await Throws<Exception>(async () => await TapeJob.Run("tape-restore",
                Args(["--device", "TAPE0", "--ranges", path, "--destination", target]),
                (_, _) => throw new ContractFailure("Opened helper for malformed input."), TextWriter.Null, default),
                error => error is InvalidDataException or JsonException);
        }
        foreach ((string first, string second) in new[] { ("One", "one"), ("one", "one/two") })
        {
            var fixture = new Session();
            string path = scratch.Document(Ranges(Volume, Generation, first, second));
            await Throws<IOException>(() => Run("tape-restore", fixture, TextWriter.Null,
                ["--device", "TAPE0", "--ranges", path, "--destination", target]));
            True(fixture.Closed && fixture.Calls.Count == 0 && !Directory.Exists(target));
        }
    }

    private static async Task CancelsAndClosesSession()
    {
        using var scratch = new Scratch();
        using var cts = new CancellationTokenSource();
        var fixture = new Session { OnRead = cts.Cancel };
        string path = scratch.Child("out");
        await Throws<OperationCanceledException>(() => Run("tape-read", fixture, TextWriter.Null,
            ["--device", "TAPE0", "--path", "/hello world.txt", "--output", path], cts.Token));
        True(fixture.Closed && !File.Exists(path));
        Equal(0, Directory.GetFiles(Path.GetDirectoryName(path)!).Length);
    }

    private static Arguments Args(string[] args) => new(args, ["--device", "--path", "--output", "--ranges", "--destination", "--map-out"]);
    private static Task Run(string command, Session fixture, TextWriter output, string[] args, CancellationToken token = default)
        => TapeJob.Run(command, Args(args), (device, _) =>
        {
            Equal("TAPE0", device);
            return Task.FromResult<TapeJob.ITapeSession>(fixture);
        }, output, token);

    private static string Ranges(Guid uuid, ulong generation, string first, string? second = null)
        => "{\"volumeUuid\":\"" + uuid + "\",\"generation\":" + generation + ",\"ranges\":[" +
        "{\"path\":\"/pack.tar\",\"offset\":" + Large + ",\"length\":8,\"fileUid\":8,\"output\":" + JsonSerializer.Serialize(first) + "}" +
        (second is null ? "" : ",{\"path\":\"/pack.tar\",\"offset\":" + (Large + 5) + ",\"length\":2,\"output\":" + JsonSerializer.Serialize(second) + "}") + "]}";

    private static LtfsIndex MakeIndex()
    {
        using var label = new MemoryStream(Encoding.UTF8.GetBytes(LabelText));
        using var index = new MemoryStream(Encoding.UTF8.GetBytes(IndexText));
        return LtfsXml.ParseIndex(index, LtfsXml.ParseLabel(label));
    }

    private sealed class Session : TapeJob.ITapeSession
    {
        public LtfsIndex Index { get; } = MakeIndex();
        public LtfsVolumeVersion Version => Index.Version;
        public bool Closed { get; private set; }
        public Action? OnRead { get; init; }
        public List<(string Path, long Offset)> Calls { get; } = [];

        public ValueTask DisposeAsync() { Closed = true; return ValueTask.CompletedTask; }

        public ValueTask<int> ReadAsync(string ltfsPath, long fileOffset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            Calls.Add((ltfsPath, fileOffset));
            OnRead?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(2, destination.Length);
            for (int index = 0; index < count; index++)
                destination.Span[index] = ltfsPath == "/pack.tar" ? (byte)(fileOffset - Large + 11 + index) : (byte)"hello"[(int)fileOffset + index];
            return ValueTask.FromResult(count);
        }
    }

    private sealed class Scratch : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("ltexp-tape-cli-");
        public string Child(string name) => Path.Combine(directory.FullName, name);
        public string Document(string json)
        {
            string path = Child("ranges.json");
            File.WriteAllText(path, json);
            return path;
        }

        public void Dispose()
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            string path = Path.GetFullPath(directory.FullName);
            if (!string.Equals(Path.GetDirectoryName(path), root, StringComparison.OrdinalIgnoreCase) ||
                !directory.Name.StartsWith("ltexp-tape-cli-", StringComparison.Ordinal))
                throw new InvalidOperationException($"Unexpected test directory '{path}'.");
            directory.Delete(recursive: true);
        }
    }

    private sealed class ContractFailure(string message) : Exception(message);
    private static void True(bool value) { if (!value) throw new ContractFailure("Assertion failed."); }
    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new ContractFailure($"Expected {expected}, got {actual}.");
    }
    private static async Task Throws<T>(Func<Task> action, Func<T, bool>? match = null) where T : Exception
    {
        try { await action(); }
        catch (T error) when (match?.Invoke(error) ?? true) { return; }
        throw new ContractFailure($"Expected {typeof(T).Name}.");
    }
}


