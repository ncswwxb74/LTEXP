using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using LTEXP.Restore;

internal static class Program
{
    private const string Uuid = "7a2b41a4-b77c-4cb6-88a2-649cf92f7e12";
    private const long Large = 5_368_709_120;
    private static readonly LtfsVolumeLabel Label = LtfsXml.ParseLabel(Xml($"""
        <ltfslabel xmlns="urn:offline-label" version="2.5.0">
          <volumeuuid>{Uuid}</volumeuuid><blocksize>8</blocksize>
          <partitions><index>a</index><data>b</data></partitions>
        </ltfslabel>
        """));

    private static async Task<int> Main()
    {
        (string, Func<Task>)[] tests =
        [
            (nameof(ParsesFullIndex), Sync(ParsesFullIndex)),
            (nameof(RejectsInvalidXmlAndExtents), Sync(RejectsInvalidXmlAndExtents)),
            (nameof(ValidatesRestoreRequests), Sync(ValidatesRestoreRequests)),
            (nameof(SortsPhysicalStarts), Sync(SortsPhysicalStarts)),
            (nameof(RebindsByUid), Sync(RebindsByUid)),
            (nameof(RestoresPhysicalOrderAcrossExtents), RestoresPhysicalOrderAcrossExtents),
            (nameof(CoalescesAndDiscards), CoalescesAndDiscards),
            (nameof(ExportsPaxTarAndSelectedMember), ExportsPaxTarAndSelectedMember),
            (nameof(RestoresAtLargeSourceOffset), RestoresAtLargeSourceOffset),
            (nameof(RestoresEmptyAndAllHole), RestoresEmptyAndAllHole),
            (nameof(UnexpectedEofPreservesExistingOutput), UnexpectedEofPreservesExistingOutput),
            (nameof(HashMismatchPublishesNothing), HashMismatchPublishesNothing),
            (nameof(CancellationAndInvalidReadCountsCleanUp), CancellationAndInvalidReadCountsCleanUp),
            (nameof(RejectsStaleSessionAndDestinationAliases), RejectsStaleSessionAndDestinationAliases),
        ];
        int failures = 0;
        foreach ((string name, Func<Task> test) in tests)
        {
            try { await test(); Console.WriteLine($"PASS {name}"); }
            catch (Exception ex) { failures++; Console.Error.WriteLine($"FAIL {name}: {ex}"); }
        }
        Console.WriteLine($"{tests.Length - failures}/{tests.Length} tests passed.");
        return failures == 0 ? 0 : 1;
    }

    private static Func<Task> Sync(Action test) => () => { test(); return Task.CompletedTask; };

    private static LtfsIndex Sample(ulong generation = 7, string name = "pack%20%25.tar", ulong uid = 42, ulong block = 60)
        => Index($"""
            <directory><name>archive</name><contents>
              {FileEntry(name, 19, Extent('a', 4, 7, 5, 11) + Extent('b', block, 6, 7, 2), uid, " percentencoded='true'")}
              {FileEntry("empty", 0)}
            </contents></directory>
            """, generation);

    private static void ParsesFullIndex()
    {
        LtfsIndex index = Sample();
        LtfsFile file = index.Files["/archive/pack %.tar"];
        Equal(new LtfsVolumeVersion(Guid.Parse(Uuid), 7), index.Version);
        Equal(8L, index.BlockSize);
        Equal(19L, file.Length);
        Equal<ulong?>(42, file.FileUid);
        Seq(new[] { new LtfsExtent('b', 60, 6, 7, 2), new LtfsExtent('a', 4, 7, 5, 11) }, file.Extents);
        Equal(0, index.Files["/archive/empty"].Extents.Count);
        string legacy = Extent('b', 13, 0, 3, 0).Replace("<fileoffset>0</fileoffset>", "") +
            Extent('b', 11, 0, 2, 0).Replace("<fileoffset>0</fileoffset>", "");
        LtfsFile old = Index(FileEntry(" old ", 5, legacy), version: "1.0.0").Files["/ old "];
        Seq(new long[] { 0, 3 }, old.Extents.Select(e => e.FileOffset));
        LtfsIndex names = Index(FileEntry("c%3a%2525", 0, attrs: " percentencoded='1'") +
            FileEntry("literal%3a", 0));
        True(names.Files.ContainsKey("/c:%25"));
        True(names.Files.ContainsKey("/literal%3a"));
        var link = Index("<file><name>link</name><length>0</length><symlink>other</symlink></file>");
        True(link.Files["/link"].IsSymbolicLink);
        Throws<InvalidDataException>(() => RestorePlanner.Build(link, [new("link", "/link")]));
        var stream = Xml(IndexText(""));
        _ = LtfsXml.ParseIndex(stream, Label);
        True(stream.CanRead);
        stream.Dispose();
    }

    private static void RejectsInvalidXmlAndExtents()
    {
        Throws<XmlException>(() => LtfsXml.ParseIndex(Xml("<!DOCTYPE ltfsindex []>" + IndexText("")), Label));
        Throws<InvalidDataException>(() => LtfsXml.ParseIndex(Xml(IndexText("").Replace("ltfsindex", "ltfsincrementalindex")), Label));
        Throws<InvalidDataException>(() => LtfsXml.ParseIndex(Xml(IndexText("").Replace(Uuid, Guid.Empty.ToString())), Label));
        Throws<InvalidDataException>(() => Index(FileEntry("x", 10, Extent('c', 1, 0, 2, 0))));
        Throws<InvalidDataException>(() => Index(FileEntry("x", 10, Extent('a', 1, 8, 2, 0))));
        Throws<InvalidDataException>(() => Index(FileEntry("x", 10, Extent('a', ulong.MaxValue, 7, 2, 0))));
        Throws<InvalidDataException>(() => Index(FileEntry("x", 10, Extent('a', 1, 0, 2, 9))));
        Throws<InvalidDataException>(() => Index(FileEntry("x", long.MaxValue, Extent('a', 1, 0, 2, long.MaxValue - 1))));
        Throws<InvalidDataException>(() => Index(FileEntry("x", 10, Extent('a', 1, 0, 5, 0) + Extent('b', 2, 0, 5, 4))));
        Throws<InvalidDataException>(() => Index(FileEntry("x", 10, Extent('a', 1, 0, 0, 0))));
        Throws<InvalidDataException>(() => Index(FileEntry("x", 1, Extent('a', 1, 0, 1, 0).Replace("<fileoffset>0</fileoffset>", ""))));
        Throws<InvalidDataException>(() => Index(FileEntry("x", 0) + FileEntry("x", 0)));
        Throws<InvalidDataException>(() => Index(FileEntry("x", 0, uid: 7) + FileEntry("y", 0, uid: 7)));
    }

    private static void ValidatesRestoreRequests()
    {
        LtfsIndex index = Sample();
        Throws<FileNotFoundException>(() => RestorePlanner.Build(index, [new("x", "/archive/PACK %.tar")]));
        Throws<ArgumentOutOfRangeException>(() => RestorePlanner.Build(index, [new("x", "/archive/pack %.tar", 1, long.MaxValue)]));
        Throws<ArgumentOutOfRangeException>(() => RestorePlanner.Build(index, [new("x", "/archive/pack %.tar", -1, 0)]));
        Throws<ArgumentException>(() => RestorePlanner.Build(index, [new("x", "/archive/pack %.tar", ExpectedSha256: "bad")]));
        Throws<InvalidDataException>(() => RestorePlanner.Build(index, [new("x", "/archive/pack %.tar", ExpectedFileUid: 99)]));
        Throws<ArgumentException>(() => RestorePlanner.Build(index, [new("x", "/archive/empty"), new("x", "/archive/empty")]));
    }

    private static void SortsPhysicalStarts()
    {
        LtfsIndex index = Index(FileEntry("z", 16, Extent('b', ulong.MaxValue - 2, 7, 16, 0)) +
            FileEntry("a", 4, Extent('a', ulong.MaxValue, 4, 4, 0)) +
            FileEntry("near", 1, Extent('a', ulong.MaxValue, 0, 1, 0)));
        RestorePlan plan = RestorePlanner.Build(index, [new("late", "/z", 9, 1), new("tie", "/a"), new("near", "/near")]);
        Seq(new[] { new TapePosition('a', ulong.MaxValue, 0), new TapePosition('a', ulong.MaxValue, 4),
            new TapePosition('b', ulong.MaxValue, 0) }, plan.Reads.Select(r => r.Position));
    }

    private static void RebindsByUid()
    {
        RestorePlan planned = RestorePlanner.Build(Sample(), [new("member", "/archive/pack %.tar", 3, 2)]);
        RestorePlan rebound = RestorePlanner.Rebind(planned, Sample(8, "renamed.tar", block: 19));
        Equal(8UL, rebound.Version.Generation);
        Equal("/archive/renamed.tar", rebound.Reads.Single().LtfsPath);
        Equal(new TapePosition('b', 19, 7), rebound.Reads.Single().Position);
        Throws<InvalidDataException>(() => RestorePlanner.Rebind(planned, Sample(6)));
        Throws<InvalidDataException>(() => RestorePlanner.Rebind(planned, Sample(8, uid: 99)));
        Throws<InvalidDataException>(() => RestorePlanner.Rebind(planned, Index(FileEntry("new", 20, uid: 42), 8)));
        Throws<InvalidDataException>(() => RestorePlanner.Rebind(planned, Index("", 8, label: Label with { BlockSize = 16 })));
        LtfsVolumeLabel other = Label with { VolumeUuid = Guid.Empty };
        LtfsIndex otherIndex = LtfsXml.ParseIndex(Xml(IndexText("").Replace(Uuid, other.VolumeUuid.ToString())), other);
        Throws<InvalidDataException>(() => RestorePlanner.Rebind(planned, otherIndex));
        RestorePlan noUid = RestorePlanner.Build(Sample(), [new("empty", "/archive/empty")]);
        Throws<InvalidDataException>(() => RestorePlanner.Rebind(noUid, Sample(8)));
    }

    private static async Task RestoresPhysicalOrderAcrossExtents()
    {
        using var scratch = new Scratch();
        byte[] logical = [0, 0, 12, 13, 14, 15, 16, 17, 18, 0, 0, 21, 22, 23, 24, 25, 0, 0, 0];
        byte[] member = logical[4..17];
        RestorePlan plan = RestorePlanner.Build(Sample(), [new("member", "/archive/pack %.tar", 4, 13, Hash(member)),
            new("whole", "/archive/pack %.tar", ExpectedSha256: Hash(logical))]);
        Seq(new[] { new RestoreHole(5, 2), new RestoreHole(12, 1) }, plan.Outputs[0].Holes);
        Seq(new long[] { 11, 2 }, plan.Reads.Select(r => r.SourceOffset));
        var reader = new FakeReader(plan.Version, (offset, buffer, _) =>
        {
            True(offset is >= 11 and < 16 or >= 2 and < 9);
            int count = Math.Min(buffer.Length, 2);
            logical.AsMemory((int)offset, count).CopyTo(buffer);
            return count;
        });
        var paths = scratch.Paths("member", "whole");
        RestoreResult result = await RestoreExecutor.ExecuteAsync(plan, reader, paths, new(3));
        Seq(member, File.ReadAllBytes(paths["member"]));
        Seq(logical, File.ReadAllBytes(paths["whole"]));
        Seq(new long[] { 11, 13, 15, 2, 4, 6, 8 }, reader.Calls.Select(x => x.Offset));
        True(reader.Calls.All(x => x.Length <= 3));
        Equal((UInt128)7, result.ReadCalls);
        Equal((UInt128)12, result.SourceBytesRead);
        Seq(new[] { Hash(member), Hash(logical) }, result.Files.Select(f => f.Sha256));
        scratch.AssertNoPartials();
    }

    private static async Task CoalescesAndDiscards()
    {
        using var scratch = new Scratch();
        byte[] bytes = Encoding.ASCII.GetBytes("abcdefghijklmnop");
        LtfsIndex index = Index(FileEntry("x", 16, Extent('b', 5, 0, 16, 0)));
        RestoreRequest[] requests = [new("a", "/x", 1, 2), new("b", "/x", 6, 3), new("c", "/x", 8, 3), new("d", "/x", 11, 1)];
        Equal(2, RestorePlanner.Build(index, requests).Reads.Count);
        RestorePlan plan = RestorePlanner.Build(index, requests, new(3));
        RestoreRead read = plan.Reads.Single();
        Equal(1L, read.SourceOffset);
        Equal(11L, read.Length);
        Equal(3L, read.DiscardBytes);
        var reader = new FakeReader(plan.Version, (offset, buffer, _) =>
        {
            bytes.AsMemory((int)offset, buffer.Length).CopyTo(buffer);
            return buffer.Length;
        });
        var paths = scratch.Paths("a", "b", "c", "d");
        RestoreResult result = await RestoreExecutor.ExecuteAsync(plan, reader, paths, new(2));
        Seq(new[] { "bc", "ghi", "ijk", "l" }, paths.Values.Select(File.ReadAllText));
        Equal((UInt128)3, result.DiscardedSourceBytes);
        Equal((UInt128)11, result.SourceBytesRead);
    }

    private static async Task ExportsPaxTarAndSelectedMember()
    {
        using var scratch = new Scratch();
        byte[] member = Encoding.UTF8.GetBytes("Payload from the second PAX TAR member.");
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "first.txt")
            {
                DataStream = new MemoryStream(new byte[] { 7, 8, 9 }),
            });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "nested/second.txt")
            {
                DataStream = new MemoryStream(member),
            });
        }
        byte[] bytes = tar.ToArray();
        // The fixture has a unique payload. A production CLI takes the byte range from its manifest.
        int memberOffset = bytes.AsSpan().IndexOf(member);
        True(memberOffset > 0);
        long split = memberOffset + 11;
        LtfsIndex index = Index(FileEntry("pack.tar", bytes.LongLength,
            Extent('b', 1000, 3, split, 0) + Extent('b', 10, 0, bytes.LongLength - split, split), uid: 51));
        RestorePlan plan = RestorePlanner.Build(index, [new("tar", "/pack.tar", ExpectedSha256: Hash(bytes)),
            new("member", "/pack.tar", memberOffset, member.Length, Hash(member), ExpectedFileUid: 51)]);
        Seq(new[] { split, 0L }, plan.Reads.Select(r => r.SourceOffset));
        var reader = new FakeReader(plan.Version, (offset, buffer, _) =>
        {
            True(offset < split ? offset + buffer.Length <= split : offset + buffer.Length <= bytes.LongLength);
            int count = Math.Min(buffer.Length, 37);
            bytes.AsMemory((int)offset, count).CopyTo(buffer);
            return count;
        });
        var paths = scratch.Paths("tar", "member");
        await RestoreExecutor.ExecuteAsync(plan, reader, paths, new(83));
        Seq(bytes, File.ReadAllBytes(paths["tar"]));
        Seq(member, File.ReadAllBytes(paths["member"]));
        using var exportedTar = new TarReader(File.OpenRead(paths["tar"]));
        Equal("first.txt", exportedTar.GetNextEntry()!.Name);
        Equal("nested/second.txt", exportedTar.GetNextEntry()!.Name);
        Equal<TarEntry?>(null, exportedTar.GetNextEntry());
    }

    private static async Task RestoresAtLargeSourceOffset()
    {
        using var scratch = new Scratch();
        LtfsIndex index = Index(FileEntry("huge", Large + 25, Extent('b', 7, 3, Large + 8, 0) +
            Extent('a', 100, 0, 3, Large + 10)));
        RestorePlan plan = RestorePlanner.Build(index, [new("member", "/huge", Large + 5, 10)]);
        Equal(new TapePosition('b', 7 + (ulong)(Large + 8) / 8, 0), plan.Reads[1].Position);
        Equal(Large + 5, plan.Reads[1].SourceOffset);
        Equal(Large + 25, RestorePlanner.Build(index, [new("whole", "/huge")]).Outputs.Single().Length);
        var reader = new FakeReader(plan.Version, (offset, buffer, _) =>
        {
            True(offset > uint.MaxValue);
            for (int i = 0; i < buffer.Length; i++) buffer.Span[i] = (byte)(offset - Large + i);
            return buffer.Length;
        });
        var paths = scratch.Paths("member");
        await RestoreExecutor.ExecuteAsync(plan, reader, paths, new(2));
        Seq(new byte[] { 5, 6, 7, 0, 0, 10, 11, 12, 0, 0 }, File.ReadAllBytes(paths["member"]));
    }

    private static async Task RestoresEmptyAndAllHole()
    {
        using var scratch = new Scratch();
        LtfsIndex index = Index(FileEntry("empty", 0) + FileEntry("hole", 17));
        RestorePlan plan = RestorePlanner.Build(index, [new("empty", "/empty"), new("hole", "/hole"), new("eof", "/hole", 17)]);
        var paths = scratch.Paths("empty", "hole", "eof");
        File.WriteAllText(paths["hole"], "replace me");
        var reader = new FakeReader(plan.Version, (_, _, _) => throw new Exception("Read must not occur."));
        RestoreResult result = await RestoreExecutor.ExecuteAsync(plan, reader, paths, new(5, Overwrite: true));
        Seq(new long[] { 0, 17, 0 }, result.Files.Select(f => f.Length));
        Seq(new byte[17], File.ReadAllBytes(paths["hole"]));
        Equal(Hash([]), result.Files[0].Sha256);
        Equal((UInt128)0, result.ReadCalls);
    }

    private static async Task UnexpectedEofPreservesExistingOutput()
    {
        using var scratch = new Scratch();
        RestorePlan plan = SimplePlan();
        var reader = new FakeReader(plan.Version, (offset, buffer, _) =>
        {
            if (offset != 0) return 0;
            buffer.Span[0] = 5;
            return 1;
        });
        var paths = scratch.Paths("x");
        File.WriteAllText(paths["x"], "original");
        await ThrowsAsync<EndOfStreamException>(() => RestoreExecutor.ExecuteAsync(plan, reader, paths, new(Overwrite: true)));
        Equal("original", File.ReadAllText(paths["x"]));
        scratch.AssertNoPartials();
    }

    private static async Task HashMismatchPublishesNothing()
    {
        using var scratch = new Scratch();
        LtfsIndex index = Index(FileEntry("x", 4, Extent('a', 1, 0, 4, 0)));
        RestorePlan plan = RestorePlanner.Build(index, [new("first", "/x", ExpectedSha256: Hash(new byte[4])),
            new("last", "/x", ExpectedSha256: new string('0', 64))]);
        var reader = new FakeReader(plan.Version, (_, buffer, _) => { buffer.Span.Clear(); return buffer.Length; });
        var paths = scratch.Paths("first", "last");
        await ThrowsAsync<InvalidDataException>(() => RestoreExecutor.ExecuteAsync(plan, reader, paths));
        True(paths.Values.All(path => !File.Exists(path)));
        scratch.AssertNoPartials();
    }

    private static async Task CancellationAndInvalidReadCountsCleanUp()
    {
        using var scratch = new Scratch();
        using var cancellation = new CancellationTokenSource();
        RestorePlan plan = SimplePlan();
        var paths = scratch.Paths("x");
        var reader = new FakeReader(plan.Version, (_, _, token) =>
        {
            Equal(cancellation.Token, token);
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return 1;
        });
        await ThrowsAsync<OperationCanceledException>(() => RestoreExecutor.ExecuteAsync(plan, reader, paths,
            cancellationToken: cancellation.Token));
        foreach (int invalidCount in new[] { -1, 5 })
        {
            reader = new FakeReader(plan.Version, (_, _, _) => invalidCount);
            await ThrowsAsync<InvalidDataException>(() => RestoreExecutor.ExecuteAsync(plan, reader, paths));
        }
        True(!File.Exists(paths["x"]));
        scratch.AssertNoPartials();
    }

    private static async Task RejectsStaleSessionAndDestinationAliases()
    {
        using var scratch = new Scratch();
        RestorePlan plan = SimplePlan();
        var paths = scratch.Paths("x");
        var reader = new FakeReader(plan.Version with { Generation = 9 }, (_, _, _) => throw new Exception("Stale reader called."));
        await ThrowsAsync<InvalidDataException>(() => RestoreExecutor.ExecuteAsync(plan, reader, paths));
        reader = new FakeReader(plan.Version with { VolumeUuid = Guid.Empty }, (_, _, _) => throw new Exception("Foreign reader called."));
        await ThrowsAsync<InvalidDataException>(() => RestoreExecutor.ExecuteAsync(plan, reader, paths));
        reader = new FakeReader(plan.Version, (_, _, _) => throw new Exception("Reader called after output collision."));
        File.WriteAllText(paths["x"], "original");
        await ThrowsAsync<IOException>(() => RestoreExecutor.ExecuteAsync(plan, reader, paths));
        Equal("original", File.ReadAllText(paths["x"]));
        RestorePlan pair = RestorePlanner.Build(Index(FileEntry("e", 0)), [new("x", "/e"), new("y", "/e")]);
        paths["y"] = paths["x"];
        await ThrowsAsync<ArgumentException>(() => RestoreExecutor.ExecuteAsync(pair, reader, paths, new(Overwrite: true)));
        scratch.AssertNoPartials();
    }

    private static RestorePlan SimplePlan() => RestorePlanner.Build(
        Index(FileEntry("x", 4, Extent('a', 1, 0, 4, 0))), [new("x", "/x")]);

    private static LtfsIndex Index(string content, ulong generation = 7, string version = "2.5.0", LtfsVolumeLabel? label = null)
        => LtfsXml.ParseIndex(Xml(IndexText(content, generation, version)), label ?? Label);

    private static string IndexText(string content, ulong generation = 7, string version = "2.5.0") => $"""
        <ltfsindex xmlns="urn:offline-index" version="{version}">
          <volumeuuid>{Uuid}</volumeuuid><generationnumber>{generation}</generationnumber>
          <directory><name>volume root</name><contents>{content}</contents></directory>
        </ltfsindex>
        """;

    private static string FileEntry(string name, long length, string? extents = null, ulong? uid = null, string attrs = "") =>
        $"<file><name{attrs}>{name}</name><length>{length}</length>" +
        (uid.HasValue ? $"<fileuid>{uid}</fileuid>" : "") +
        (extents is null ? "" : $"<extentinfo>{extents}</extentinfo>") + "</file>";

    private static string Extent(char partition, ulong block, long byteOffset, long bytes, long offset) => $"""
        <extent><partition>{partition}</partition><startblock>{block}</startblock>
          <byteoffset>{byteOffset}</byteoffset><bytecount>{bytes}</bytecount><fileoffset>{offset}</fileoffset></extent>
        """;

    private static MemoryStream Xml(string text) => new(Encoding.UTF8.GetBytes(text));
    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static void Equal<T>(T expected, T actual) =>
        True(EqualityComparer<T>.Default.Equals(expected, actual), $"Expected {expected}, got {actual}.");

    private static void Seq<T>(IEnumerable<T> expected, IEnumerable<T> actual) =>
        True(expected.SequenceEqual(actual), $"Expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}].");

    private static void True(bool condition, string message = "Assertion failed.")
    {
        if (!condition) throw new Exception(message);
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private sealed class FakeReader(LtfsVolumeVersion version, Func<long, Memory<byte>, CancellationToken, int> read)
        : IRestoreRangeReader
    {
        public LtfsVolumeVersion Version { get; } = version;
        public List<(string Path, long Offset, int Length)> Calls { get; } = [];

        public ValueTask<int> ReadAsync(string ltfsPath, long fileOffset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            Calls.Add((ltfsPath, fileOffset, destination.Length));
            return ValueTask.FromResult(read(fileOffset, destination, cancellationToken));
        }
    }

    private sealed class Scratch : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("ltexp-restore-tests-");

        public Dictionary<string, string> Paths(params string[] ids) => ids.ToDictionary(id => id,
            id => Path.Combine(directory.FullName, id + ".out"));

        public void AssertNoPartials() => True(!directory.EnumerateFiles("*.partial").Any());

        public void Dispose()
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            string path = Path.GetFullPath(directory.FullName);
            if (!string.Equals(Path.GetDirectoryName(path), root, StringComparison.OrdinalIgnoreCase) ||
                !directory.Name.StartsWith("ltexp-restore-tests-", StringComparison.Ordinal))
                throw new InvalidOperationException($"Unexpected test directory '{path}'.");
            directory.Delete(recursive: true);
        }
    }
}


