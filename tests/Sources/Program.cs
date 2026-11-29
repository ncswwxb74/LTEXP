using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LTEXP.Archive.Sources;
using Microsoft.Win32.SafeHandles;

if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The source fixtures require Windows.");
if (!string.Equals(new DriveInfo(Path.GetPathRoot(Path.GetTempPath())!).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
    throw new PlatformNotSupportedException("The source fixtures require a Windows temp directory on NTFS.");

var tests = new (string Name, Func<Sandbox, Task> Run)[]
{
    ("tree, empty entries, NTFS times, alternate streams and hashes", TestTree),
    ("sparse stream lengths beyond 4 GiB", TestLargeLength),
    ("hard links, including a link outside the selected root", TestHardLinks),
    ("junctions and symbolic links are recorded without traversal", TestReparsePoints),
    ("unsafe paths, long paths and source entry provenance", TestPaths),
    ("selection prunes unrelated siblings and preserves its validation scope", TestSelection),
    ("file, stream and tree changes invalidate scans", TestChanges),
    ("verified stream detects changes before returning final bytes", TestFinalRead),
    ("cancellation, partial disposal and destination I/O failures", TestLifetime),
};
int failures = 0;
foreach (var (name, run) in tests)
{
    try
    {
        using var sandbox = new Sandbox();
        await run(sandbox);
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception error)
    {
        failures++;
        Console.Error.WriteLine($"FAIL {name}\n{error}");
    }
}
Console.WriteLine($"{tests.Length - failures}/{tests.Length} passed");
return failures == 0 ? 0 : 1;

static async Task TestTree(Sandbox s)
{
    Directory.CreateDirectory(s.At("empty"));
    string folder = Directory.CreateDirectory(s.At("nested")).FullName;
    string file = Path.Combine(folder, "Résumé.bin");
    byte[] payload = Enumerable.Range(0, 400_000).Select(i => (byte)i).ToArray();
    File.WriteAllBytes(file, payload);
    File.WriteAllText(file + ":metadata", "alternate");
    File.WriteAllBytes(file + ":empty", []);
    File.WriteAllText(folder + ":notes", "directory stream");
    File.WriteAllText(s.Root + ":root-notes", "root stream");
    File.WriteAllBytes(s.At("zero"), []);
    var time = new DateTime(2024, 10, 1, 1, 2, 3, DateTimeKind.Utc).AddTicks(1_234_567);
    File.SetCreationTimeUtc(file, time);
    File.SetLastWriteTimeUtc(file, time.AddTicks(1));
    File.SetLastAccessTimeUtc(file, time.AddTicks(2));
    Directory.SetCreationTimeUtc(folder, time);
    Directory.SetLastWriteTimeUtc(folder, time.AddTicks(1));
    Directory.SetLastAccessTimeUtc(folder, time.AddTicks(2));
    var scanner = new WindowsSourceScanner();
    var quick = scanner.Scan(s.Root);
    Clean(quick);
    Equal("|empty|nested|nested/Résumé.bin|zero", string.Join('|', quick.Entries.Select(e => e.RelativePath)));
    foreach (string path in new[] { "nested", "nested/Résumé.bin" })
    {
        var entry = Entry(quick, path);
        Equal(time.ToFileTimeUtc(), entry.Times.CreationFileTime);
        Equal(time.AddTicks(1).ToFileTimeUtc(), entry.Times.LastWriteFileTime);
        Equal(time.AddTicks(2).ToFileTimeUtc(), entry.Times.LastAccessFileTime);
        Require(entry.Times.ChangeFileTime > 0, "Missing change time");
    }
    Require(quick.Entries.SelectMany(e => e.Streams).All(x => x.Sha256 is null), "Quick scan hashed content");
    Equal(SourceEntryKind.Directory, Entry(quick, "empty").Kind);
    Equal(0, Entry(quick, "empty").Streams.Count);

    var strict = scanner.Scan(s.Root, SourceScanMode.Strict);
    Clean(strict);
    var data = new Dictionary<(string Path, string Stream), byte[]>
    {
        [("", "root-notes")] = Encoding.UTF8.GetBytes("root stream"),
        [("nested", "notes")] = Encoding.UTF8.GetBytes("directory stream"),
        [("nested/Résumé.bin", "")] = payload,
        [("nested/Résumé.bin", "empty")] = [],
        [("nested/Résumé.bin", "metadata")] = Encoding.UTF8.GetBytes("alternate"),
        [("zero", "")] = [],
    };
    Equal(data.Count, strict.Entries.Sum(e => e.Streams.Count));
    foreach (var entry in strict.Entries)
        foreach (var stream in entry.Streams)
        {
            byte[] expected = data[(entry.RelativePath, stream.Name)];
            Equal((long)expected.Length, stream.Length);
            Equal(Digest(expected), stream.Sha256);
            await using var source = await scanner.OpenStream(strict, entry, stream);
            Equal(stream.Length, source.Length);
            Require(!source.CanSeek && !source.CanWrite, "Source stream access flags");
            byte[] actual = new byte[expected.Length];
            await source.ReadExactlyAsync(actual);
            Require(expected.SequenceEqual(actual), "Copied payload differs");
            Equal(-1, source.ReadByte());
        }
    scanner.ValidateSnapshot(strict);
}

static async Task TestLargeLength(Sandbox s)
{
    const long length = (1L << 32) + 123;
    string path = s.At("large");
    using (var file = File.Create(path))
    {
        Fixtures.MakeSparse(file.SafeFileHandle);
        file.WriteByte(123);
        file.SetLength(length);
    }
    var scanner = new WindowsSourceScanner();
    var scan = scanner.Scan(s.Root);
    Clean(scan);
    var entry = Entry(scan, "large");
    Equal(length, entry.Streams.Single().Length);
    await using var source = await scanner.OpenStream(scan, entry, entry.Streams[0]);
    Equal(length, source.Length);
    Equal(123, source.ReadByte());
}
static Task TestHardLinks(Sandbox s)
{
    string original = s.At("one");
    File.WriteAllText(original, "content");
    Fixtures.HardLink(s.At("two"), original);
    Fixtures.HardLink(Path.Combine(s.Base, "outside-link"), original);
    string second = s.At("only-selected-link");
    File.WriteAllText(second, "more");
    Fixtures.HardLink(Path.Combine(s.Base, "other-outside-link"), second);
    var scanner = new WindowsSourceScanner();
    var scan = scanner.Scan(s.Root, SourceScanMode.Strict);
    Equal(3, scan.Issues.Count);
    Require(scan.Issues.All(i => i.Kind == SourceIssueKind.HardLinkSkipped), Describe(scan));
    Equal(Entry(scan, "one").Identity, Entry(scan, "two").Identity);
    foreach (var entry in scan.Entries.Where(e => e.Kind == SourceEntryKind.File))
    {
        Equal(entry.RelativePath == "only-selected-link" ? 2u : 3u, entry.LinkCount);
        Require(entry.IsSkipped && entry.Streams.All(x => x.Sha256 is null), "Hard link was eligible for payload");
        Throws<ArgumentException>(() => scanner.OpenStream(scan, entry, entry.Streams[0]));
    }
    scanner.ValidateSnapshot(scan);
    File.Delete(Path.Combine(s.Base, "outside-link"));
    Throws<SourceChangedException>(() => scanner.ValidateEntry(scan, Entry(scan, "one")));
    return Task.CompletedTask;
}

static Task TestReparsePoints(Sandbox s)
{
    string outside = Directory.CreateDirectory(Path.Combine(s.Base, "target")).FullName;
    File.WriteAllText(Path.Combine(outside, "outside.txt"), "must not be captured");
    Directory.CreateDirectory(Path.Combine(outside, "sub"));
    string junction = s.Junction("junction", outside);
    s.Junction("loop", s.Root);
    bool symbolicLinks = s.SymbolicLink("dangling", "does-not-exist");
    var scanner = new WindowsSourceScanner();
    var scan = scanner.Scan(s.Root, SourceScanMode.Strict);
    Clean(scan);
    Equal(symbolicLinks ? 4 : 3, scan.Entries.Count);
    var link = Entry(scan, "junction");
    Equal(SourceEntryKind.ReparsePoint, link.Kind);
    Equal(0xA0000003u, link.ReparsePoint!.Tag);
    Equal(outside, link.ReparsePoint.PrintName);
    Require(link.ReparsePoint.SubstituteName!.EndsWith(outside, StringComparison.Ordinal), "Missing junction substitute name");
    Require(Convert.FromBase64String(link.ReparsePoint.RawDataBase64).Length >= 16, "Truncated junction data");
    Equal(0, link.Streams.Count);
    if (symbolicLinks)
    {
        var dangling = Entry(scan, "dangling").ReparsePoint!;
        Equal(0xA000000Cu, dangling.Tag);
        Require(dangling.IsRelative, "Expected relative symbolic link");
        Equal("does-not-exist", dangling.SubstituteName);
    }
    else Console.WriteLine("SKIP symbolic link fixture (Windows account lacks symlink privileges)");
    Throws<IOException>(() => scanner.Scan(junction));
    Throws<IOException>(() => scanner.Scan(Path.Combine(junction, "sub")));
    scanner.ValidateEntry(scan, link);
    scanner.ValidateSnapshot(scan);
    return Task.CompletedTask;
}

static Task TestPaths(Sandbox s)
{
    var scanner = new WindowsSourceScanner();
    foreach (string bad in new[] { "relative", "C:relative", @"\\.\C:\anything", @"\\?\GLOBALROOT\Device\foo",
        s.Root + @"\..\target", s.Root + @"\.\target", s.Root + @"\NUL.txt", s.Root + @"\COM¹.txt",
        s.Root + @"\name:stream", s.Root + @"\trailing. ", s.Root + @"\\child" })
        Throws<ArgumentException>(() => scanner.Scan(bad));
    string longDirectory = s.Root;
    for (int i = 0; i < 7; i++) longDirectory = Path.Combine(longDirectory, new string((char)('a' + i), 50));
    Directory.CreateDirectory(longDirectory);
    string file = Path.Combine(longDirectory, "content.txt");
    File.WriteAllText(file, "long");
    var scan = scanner.Scan(s.Root.Replace('\\', '/') + "/", SourceScanMode.Strict);
    Clean(scan);
    var item = Entry(scan, Path.GetRelativePath(s.Root, file).Replace('\\', '/'));
    Equal(Digest(Encoding.UTF8.GetBytes("long")), item.Streams[0].Sha256);
    Throws<ArgumentException>(() => scanner.ValidateEntry(scan, item with { RelativePath = "../outside" }));
    Throws<ArgumentException>(() => scanner.ValidateEntry(scanner.Scan(s.Root), item));
    string unsafeChild = @"\\?\" + s.At("trailing.");
    File.WriteAllText(unsafeChild, "must be reported");
    try
    {
        var unsafeScan = scanner.Scan(s.Root);
        Require(unsafeScan.Issues.Any(i => i.Kind == SourceIssueKind.UnsafePath && i.RelativePath == "trailing."), Describe(unsafeScan));
    }
    finally { File.Delete(unsafeChild); }
    return Task.CompletedTask;
}

static async Task TestSelection(Sandbox s)
{
    Directory.CreateDirectory(s.At("left"));
    Directory.CreateDirectory(s.At("right/tree"));
    Directory.CreateDirectory(s.At("unselected"));
    File.WriteAllText(s.At("left/Chosen.txt"), "direct file");
    File.WriteAllText(s.At("left/ignored.txt"), "sibling");
    File.WriteAllText(s.At("right/tree/inside.txt"), "selected directory");
    File.WriteAllText(s.At("unselected/locked"), "do not read");
    string unsafeName = @"\\?\" + s.At("trailing.");
    File.WriteAllText(unsafeName, "do not discover");
    s.Junction("redirect", s.At("left"));
    try
    {
        using var locked = File.Open(s.At("unselected/locked"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var scanner = new WindowsSourceScanner();
        string[] selection = ["right/tree", "left/Chosen.txt", "right/tree/inside.txt", "left/Chosen.txt"];
        var scan = scanner.Scan(s.Root, SourceScanMode.Strict, selection: selection);
        Clean(scan);
        selection[0] = "unselected";
        Equal("left/Chosen.txt|right/tree", string.Join('|', scan.Selection!));
        Equal("|left|left/Chosen.txt|right|right/tree|right/tree/inside.txt", string.Join('|', scan.Entries.Select(e => e.RelativePath)));
        var chosen = Entry(scan, "left/Chosen.txt");
        await using (var source = await scanner.OpenStream(scan, chosen, chosen.Streams.Single()))
        using (var reader = new StreamReader(source)) Equal("direct file", await reader.ReadToEndAsync());

        File.WriteAllText(s.At("left/new-sibling"), "unrelated");
        File.Delete(s.At("left/ignored.txt"));
        File.WriteAllText(s.At("new-sibling"), "unrelated");
        scanner.ValidateSnapshot(scan);
        File.WriteAllText(s.At("right/tree/added.txt"), "selected subtree changed");
        Equal("right/tree/added.txt", Throws<SourceChangedException>(() => scanner.ValidateSnapshot(scan)).RelativePath);
        File.Delete(s.At("left/Chosen.txt"));
        Equal("left/Chosen.txt", Throws<SourceChangedException>(() => scanner.ValidateSnapshot(scan)).RelativePath);

        var blocked = scanner.Scan(s.Root, selection: ["redirect/Chosen.txt", "missing/file"]);
        Require(blocked.Issues.Any(issue => issue.RelativePath == "redirect" && issue.Kind == SourceIssueKind.SelectionUnavailable),
            Describe(blocked));
        Require(blocked.Issues.Any(issue => issue.RelativePath == "missing"), Describe(blocked));
        CheckNoFollow(blocked);
        var leaf = scanner.Scan(s.Root, selection: ["redirect"]);
        Clean(leaf);
        Equal(SourceEntryKind.ReparsePoint, Entry(leaf, "redirect").Kind);
        var alias = scanner.Scan(s.Root, selection: ["right/TREE"]);
        Require(alias.Issues.Any(issue => issue.RelativePath == "right/TREE"), Describe(alias));
        Throws<ArgumentException>(() => scanner.Scan(s.Root, selection: []));
        Throws<ArgumentException>(() => scanner.Scan(s.Root, selection: ["left/../right"]));
        Require(scanner.Scan(s.Root, selection: [""]).Issues.Any(issue => issue.RelativePath == "trailing."), "Empty root selection did not cover the whole root");
    }
    finally { File.Delete(unsafeName); }

    static void CheckNoFollow(SourceScanResult scan) => Require(scan.Entries.All(entry => !entry.RelativePath.StartsWith("redirect/", StringComparison.Ordinal)),
        "Followed a selected reparse point");
}
static Task TestChanges(Sandbox s)
{
    var scanner = new WindowsSourceScanner();
    string path = s.At("file");
    File.WriteAllText(path, "old");
    Fixtures.SetWriteAndChangeTimes(path, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToFileTimeUtc());
    var scan = scanner.Scan(s.Root);
    var item = Entry(scan, "file");
    File.WriteAllText(path, "new");
    File.SetLastWriteTimeUtc(path, DateTime.FromFileTimeUtc(item.Times.LastWriteFileTime));
    Throws<SourceChangedException>(() => scanner.ValidateEntry(scan, item));

    scan = scanner.Scan(s.Root, SourceScanMode.Strict);
    item = Entry(scan, "file");
    File.WriteAllText(path + ":new-ads", "change");
    Throws<SourceChangedException>(() => scanner.OpenStream(scan, item, item.Streams[0]));
    scan = scanner.Scan(s.Root);
    File.WriteAllText(s.At("inserted"), "added");
    Equal("inserted", Throws<SourceChangedException>(() => scanner.ValidateSnapshot(scan)).RelativePath);
    scan = scanner.Scan(s.Root);
    File.Delete(s.At("inserted"));
    Equal("inserted", Throws<SourceChangedException>(() => scanner.ValidateSnapshot(scan)).RelativePath);

    string nested = Directory.CreateDirectory(s.At("nested")).FullName;
    File.WriteAllText(Path.Combine(nested, "file"), "same");
    scan = scanner.Scan(s.Root);
    item = Entry(scan, "nested/file");
    string moved = Path.Combine(s.Base, "moved");
    Directory.Move(nested, moved);
    s.Junction("nested", moved);
    Throws<SourceChangedException>(() => scanner.OpenStream(scan, item, item.Streams[0]));
    return Task.CompletedTask;
}

static async Task TestFinalRead(Sandbox s)
{
    var scanner = new WindowsSourceScanner();
    string path = s.At("file");
    File.WriteAllBytes(path, [1, 2, 3, 4]);
    var scan = scanner.Scan(s.Root, SourceScanMode.Strict);
    var item = Entry(scan, "file");
    await using var opened = await scanner.OpenStream(scan, item, item.Streams[0]);
    Equal(1, opened.ReadByte());
    File.SetLastWriteTimeUtc(path, DateTime.FromFileTimeUtc(item.Times.LastWriteFileTime).AddMinutes(1));
    await ThrowsAsync<SourceChangedException>(async () => await opened.ReadExactlyAsync(new byte[3]));

    scan = scanner.Scan(s.Root, SourceScanMode.Strict);
    item = Entry(scan, "file");
    File.WriteAllBytes(path, [1, 8, 9, 4]);
    Fixtures.SetWriteAndChangeTimes(path, item.Times.LastWriteFileTime, item.Times.ChangeFileTime);
    var quick = scanner.Scan(s.Root);
    Equal(item.Times.ChangeFileTime, Entry(quick, "file").Times.ChangeFileTime);
    Equal(item.Times.LastWriteFileTime, Entry(quick, "file").Times.LastWriteFileTime);
    await using var hashCheck = await scanner.OpenStream(scan, item, item.Streams[0]);
    Equal(1, hashCheck.ReadByte());
    var mismatch = Throws<SourceChangedException>(() => hashCheck.Read(new byte[3]));
    Require(mismatch.Message.Contains("SHA-256", StringComparison.Ordinal), mismatch.Message);
}

static async Task TestLifetime(Sandbox s)
{
    var scanner = new WindowsSourceScanner();
    string path = s.At("file");
    File.WriteAllBytes(path, [1, 2, 3, 4]);
    using var cts = new CancellationTokenSource();
    var scan = scanner.Scan(s.Root);
    var item = Entry(scan, "file");
    await using (var opened = await scanner.OpenStream(scan, item, item.Streams[0], cts.Token))
    {
        Equal(1, opened.ReadByte());
        cts.Cancel();
        await ThrowsAsync<OperationCanceledException>(async () => await opened.ReadAsync(new byte[1]));
        Require(!opened.CanRead, "Canceled read left the source open");
    }
    Throws<OperationCanceledException>(() => scanner.Scan(s.Root, cancellationToken: cts.Token));
    await using (var earlyDispose = await scanner.OpenStream(scan, item, item.Streams[0])) Equal(1, earlyDispose.ReadByte());
    using var failedDestination = new FailingDestination();
    var error = Throws<IOException>(() => scanner.CopyStream(scan, item, item.Streams[0], failedDestination));
    Require(error is not SourceChangedException, "Destination failure was misclassified");
    using var copy = new MemoryStream();
    Equal(Digest([1, 2, 3, 4]), scanner.CopyStream(scan, item, item.Streams[0], copy));
    File.Delete(path);
    Require(!File.Exists(path), "Source handles remain open");
}

static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
static SourceEntry Entry(SourceScanResult scan, string path) => scan.Entries.Single(e => e.RelativePath == path);
static string Describe(SourceScanResult scan) => string.Join("; ", scan.Issues);
static void Clean(SourceScanResult scan) => Require(scan.Issues.Count == 0, Describe(scan));
static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
static void Equal<T>(T expected, T actual) => Require(EqualityComparer<T>.Default.Equals(expected, actual),
    $"Expected {expected}, got {actual}");
static T Throws<T>(Action action) where T : Exception
{
    try { action(); } catch (T error) { return error; }
    throw new Exception($"Expected {typeof(T).Name}");
}
static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
{
    try { await action(); } catch (T error) { return error; }
    throw new Exception($"Expected {typeof(T).Name}");
}

sealed class FailingDestination : MemoryStream
{
    public override void Write(byte[] buffer, int offset, int count) => throw new IOException("Simulated sink error");
}

sealed class Sandbox : IDisposable
{
    private readonly List<(string Path, bool Directory)> links = [];
    public string Base { get; } = Directory.CreateTempSubdirectory("ltexp-sources-").FullName;
    public string Root => Path.Combine(Base, "root");
    public Sandbox() => Directory.CreateDirectory(Root);
    public string At(string name) => Path.Combine(Root, name);
    public string Junction(string name, string target)
    {
        string path = At(name);
        Fixtures.Junction(path, target);
        links.Add((path, true));
        return path;
    }
    public bool SymbolicLink(string name, string target)
    {
        string path = At(name);
        if (!Fixtures.SymbolicLink(path, target)) return false;
        links.Add((path, false));
        return true;
    }
    public void Dispose()
    {
        foreach (var link in links)
            if (link.Directory) Directory.Delete(link.Path); else File.Delete(link.Path);
        string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        string absolute = Path.GetFullPath(Base);
        if (Path.GetDirectoryName(absolute) != temp || !Path.GetFileName(absolute).StartsWith("ltexp-sources-", StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected test scratch directory.");
        Directory.Delete(absolute, recursive: true);
    }
}

static class Fixtures
{
    public static void MakeSparse(SafeFileHandle file)
    {
        if (!DeviceIoControl(file, 0x000900C4, [], 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new Win32Exception();
    }
    public static void SetWriteAndChangeTimes(string path, long writeTime, long? changeTime = null)
    {
        using var handle = CreateFileW(path, 0x100, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception();
        var times = new BasicTimes { LastWriteTime = writeTime, ChangeTime = changeTime ?? writeTime };
        if (!SetFileInformationByHandle(handle, 0, ref times, (uint)Marshal.SizeOf<BasicTimes>()))
            throw new Win32Exception();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicTimes
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref BasicTimes times, uint size);
    public static void HardLink(string name, string original)
    {
        if (!CreateHardLinkW(name, original, IntPtr.Zero)) throw new Win32Exception();
    }

    public static bool SymbolicLink(string name, string target)
    {
        if (CreateSymbolicLinkW(name, target, 2)) return true;
        if (Marshal.GetLastWin32Error() == 1314) return false;
        throw new Win32Exception();
    }

    public static void Junction(string name, string target)
    {
        Directory.CreateDirectory(name);
        using var handle = CreateFileW(name, 0x40000000, 0, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception();
        var substitute = Encoding.Unicode.GetBytes(@"\??\" + target);
        var print = Encoding.Unicode.GetBytes(target);
        byte[] data = new byte[16 + substitute.Length + 2 + print.Length + 2];
        BitConverter.GetBytes(0xA0000003u).CopyTo(data, 0);
        BitConverter.GetBytes((ushort)(data.Length - 8)).CopyTo(data, 4);
        BitConverter.GetBytes((ushort)substitute.Length).CopyTo(data, 10);
        BitConverter.GetBytes((ushort)(substitute.Length + 2)).CopyTo(data, 12);
        BitConverter.GetBytes((ushort)print.Length).CopyTo(data, 14);
        substitute.CopyTo(data, 16);
        print.CopyTo(data, 16 + substitute.Length + 2);
        if (!DeviceIoControl(handle, 0x000900A4, data, (uint)data.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new Win32Exception();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateHardLinkW(string name, string original, IntPtr reserved);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool CreateSymbolicLinkW(string name, string target, int flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr attributes,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, byte[] input, uint inputLength,
        IntPtr output, uint outputLength, out uint bytes, IntPtr overlapped);
}




