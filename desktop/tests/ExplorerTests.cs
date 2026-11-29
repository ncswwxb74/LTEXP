using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.Json;
using LTEXP.Desktop.Core;

internal static class ExplorerTests
{
    internal static async Task Run(string root, string source, string history, string document, string? realCli)
    {
        var grouped = SourceScope.FromPaths([@"C:\one\a.txt", @"C:\two\folder", @"C:\two\folder\dup.txt", @"D:\x\b.txt"]);
        Check(grouped.Count == 2 && grouped[0].Source == @"C:\" && grouped[0].Selection.SequenceEqual(["one/a.txt", "two/folder"]) &&
            grouped[1].Source == @"D:\x" && grouped[1].Selection.SequenceEqual(["b.txt"]), "Root grouping with covered descendants");
        Check(SourceScope.FromPaths([@"C:\deep\one"]).Single().Selection.SequenceEqual(["one"]), "Single folder remains a scoped job");
        Check(TapeProgress.TryGetPending("{\"status\":\"awaiting-volume\",\"pendingVolumeUuids\":[\"acaa9e35-af84-4546-9b8f-a50a1875a80d\"]}", out _), "Awaiting tape result");
        var uuid = Guid.NewGuid();
        var index = new TapeIndex("Tests", uuid.ToString(), "77", null!, []);
        var sources = new ExplorerSelection.Source[]
        {
            new("base/Albums", true, null, null, null, true, null),
            new("base/Albums/Empty", true, null, null, null, true, null),
            new("base/Albums/a.txt", false, 4, 4, null, true, 81),
            new("base/z.txt", false, 4, 4, null, true, 82)
        };
        var selection = ExplorerSelection.Create(["base/Albums", "base/Albums/a.txt", "base/z.txt"], sources);
        Check(selection.Select(entry => entry.ShellName).SequenceEqual(["Albums", @"Albums\Empty", @"Albums\a.txt", "z.txt"]), "Stable selection and nested empty directory");
        var descriptor = ExplorerDataObject.DescriptorBytes(selection);
        Check(descriptor.Length == 4 + 592 * 4 && BinaryPrimitives.ReadInt32LittleEndian(descriptor) == 4, "FILEGROUPDESCRIPTORW size");
        Check(BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(4 + 592 + 36)) == 0x10, "Directory attribute");
        Check(Encoding.Unicode.GetString(descriptor.AsSpan(4 + 2 * 592 + 72, 520)).TrimEnd('\0') == @"Albums\a.txt", "Relative descriptor name");
        var large = ExplorerDataObject.DescriptorBytes([selection[2] with { Size = 0x1_0000_0003 }]);
        Check(BinaryPrimitives.ReadUInt32LittleEndian(large.AsSpan(4 + 64)) == 1 && BinaryPrimitives.ReadUInt32LittleEndian(large.AsSpan(4 + 68)) == 3, "64-bit descriptor size");
        using var ranges = JsonDocument.Parse(ExplorerSelection.TapeRanges(ExplorerSelection.TapeIdentity(index), selection));
        Check(ranges.RootElement.GetProperty("volumeUuid").GetGuid() == uuid && ranges.RootElement.GetProperty("generation").GetInt64() == 77, "Tape range document identity");
        var range = ranges.RootElement.GetProperty("ranges")[0];
        Check(range.GetProperty("path").GetString() == "/base/Albums/a.txt" && range.GetProperty("fileUid").GetInt64() == 81, "Tape range path and UID");
        var backup = JobRequest.Archive(JobKind.TapeBackup, source, history, "full", "tar", true, [], "TAPE0", uuid.ToString(), uuid.ToString());
        Check(backup.Arguments.SequenceEqual(["tape-backup", "--source", source, "--history", history, "--mode", "full", "--layout", "tar", "--device", "TAPE0", "--volume-uuid", uuid.ToString(), "--batch", uuid.ToString(), "--strict"]), "Tape backup command");
        var rotated = backup.ResumeTapeBackup("25c471e9-ecf3-4066-9aca-7902115d79ad");
        Check(rotated.Option("--batch") == uuid.ToString() && rotated.Option("--volume-uuid") != backup.Option("--volume-uuid") &&
            rotated.Option("--source") == source, "Tape backup resumes the same batch and scope with a new volume");
        var implicitBatch = JobRequest.Archive(JobKind.TapeBackup, source, history, "full", "tar", false, [], "TAPE0", uuid.ToString());
        Check(Guid.TryParse(implicitBatch.Option("--batch"), out _), "Desktop pins an initial tape backup batch ID");
        var rotationMessage = $"[stderr] Volume {uuid:D} is closed. Resume with --batch {uuid:D} and the next tape's --volume-uuid. Pending unit {uuid:D}.";
        Check(TapeProgress.NeedsNextBackupVolume(rotationMessage, uuid.ToString()) && !TapeProgress.NeedsNextBackupVolume(rotationMessage, Guid.Empty.ToString()), "Backup wait matches the queued batch");
        Check(JobRequest.TapeImport("TAPE0", history, uuid.ToString()).Arguments.SequenceEqual(["tape-import", "--device", "TAPE0", "--history", history, "--batch", uuid.ToString()]), "Tape import command");
        Check(JobRequest.TapeRestore("TAPE0", document, source).Arguments.SequenceEqual(["tape-restore", "--device", "TAPE0", "--ranges", document, "--destination", source]), "Tape restore command");
        Check(JobRequest.TapeRecover(document, history, "TAPE0", source, ["a", "b"]).Arguments.SequenceEqual(["tape-recover", "--manifest", document, "--history", history, "--device", "TAPE0", "--destination", source, "--select", "a", "--select", "b"]), "Tape recovery command");

        var staged = new List<string>();
        var cacheRoot = Path.Combine(root, "cache");
        await using (var cache = new ExplorerCache(cacheRoot, 4, (entry, destination, _) =>
        {
            staged.Add(entry.ShellName);
            Check(Directory.GetDirectories(cacheRoot).Length == 1, "Eviction before expansion");
            return WriteFile(destination, entry.ManifestPath, entry.ManifestPath.EndsWith("z.txt") ? "WXYZ" : "ABCD");
        }))
        {
            var data = new ExplorerDataObject(selection, cache, error => throw new InvalidOperationException("Stream failed", error));
            var content = OleDrag.Format(OleDrag.Contents, TYMED.TYMED_ISTREAM, 1);
            Check(data.QueryGetData(ref content) == OleDrag.InvalidIndex, "Directories have no IStream");
            content.lindex = selection.Count;
            Check(data.QueryGetData(ref content) == OleDrag.InvalidIndex, "Out-of-bounds lindex");
            content.lindex = 3;
            data.GetData(ref content, out var last);
            content.lindex = 2;
            data.GetData(ref content, out var first);
            Check(staged.Count == 0, "GetData is lazy");
            try
            {
                Check(ReadNative(last.unionmember, 2) == (0, "WX"), "Native IStream requested last file first");
                Check(ReadNative(first.unionmember, 6) == (1, "ABCD"), "Native IStream EOF contract");
                Check(ReadNative(last.unionmember, 2) == (0, "YZ"), "Previously opened stream rehydrates after eviction");
                var target = Path.Combine(root, "native-copy.txt");
                Check(SeekNative(last.unionmember, 0) == 0 && CopyNative(last.unionmember, target) == 0 && File.ReadAllText(target) == "WXYZ", "CopyTo accepts a native IStream target");
            }
            finally { OleDrag.ReleaseStgMedium(ref last); OleDrag.ReleaseStgMedium(ref first); }
            Check(staged.SequenceEqual(["z.txt", @"Albums\a.txt", "z.txt"]), "Requested-first staging order");
            var iid = typeof(IOleAsyncData).GUID;
            var unknown = Marshal.GetIUnknownForObject(data);
            try
            {
                Check(Marshal.QueryInterface(unknown, ref iid, out var asyncInterface) == 0, "Native async capability QI");
                try
                {
                    Check(GetSlot<StartCallback>(asyncInterface, 5)(asyncInterface, 0) == 0, "Start native async operation");
                    var completion = data.CompleteDrag(OleDrag.Drop, OleDrag.Copy);
                    Check(!completion.IsCompleted && Directory.Exists(cacheRoot), "Drop return retains the active cache");
                    Check(GetSlot<EndCallback>(asyncInterface, 7)(asyncInterface, 0, 0, OleDrag.Copy) == 0 &&
                        await completion == (0, (uint)OleDrag.Copy), "Native EndOperation completes transfer");
                }
                finally { Marshal.Release(asyncInterface); }
            }
            finally { Marshal.Release(unknown); }
        }
        Check(!Directory.Exists(cacheRoot), "Cache cleanup after async transfer");

        var cancelRoot = Path.Combine(root, "canceled-cache");
        var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelCache = new ExplorerCache(cancelRoot, 4, async (_, _, token) =>
        {
            began.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        });
        var blocked = cancelCache.ReadAsync(selection[2], 0, new byte[4], 4);
        await began.Task;
        await cancelCache.DisposeAsync();
        try { await blocked; throw new InvalidOperationException("Expected the transfer to cancel"); }
        catch (OperationCanceledException) { }
        Check(!Directory.Exists(cancelRoot), "Canceled stage cleaned up");

        string shellTarget = Directory.CreateDirectory(Path.Combine(root, "shell target")).FullName;
        await using (var shellCache = new ExplorerCache(Path.Combine(root, "shell cache"), 4, (entry, destination, _) =>
            WriteFile(destination, entry.ManifestPath, entry.ManifestPath.EndsWith("z.txt") ? "WXYZ" : "ABCD")))
        {
            await ShellDropTest.Run(shellTarget, new ExplorerDataObject(selection, shellCache, _ => { }));
            Check(Directory.Exists(Path.Combine(shellTarget, "Albums", "Empty")) &&
                File.ReadAllText(Path.Combine(shellTarget, "Albums", "a.txt")) == "ABCD" &&
                File.ReadAllText(Path.Combine(shellTarget, "z.txt")) == "WXYZ", "Shell filesystem drop target creates nested directories and files");
        }
        if (realCli is not null) await RunRealCli(root, realCli);
    }

    private static async Task RunRealCli(string root, string cliPath)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "real source")).FullName;
        var history = Path.Combine(root, "real history");
        var media = Path.Combine(root, "real media");
        Directory.CreateDirectory(Path.Combine(source, "Albums", "Empty"));
        await WriteFile(source, "Albums/a.txt", "ABCD");
        await WriteFile(source, "z.txt", "WXYZ");
        var scopes = SourceScope.FromPaths([Path.Combine(source, "Albums"), Path.Combine(source, "Albums", "a.txt"), Path.Combine(source, "z.txt")]);
        Check(scopes.Single().Source == source && scopes[0].Selection.SequenceEqual(["Albums", "z.txt"]), "Scoped input uses original paths");
        await WriteFile(source, "unselected.txt", "ignore this");
        var runner = new ArchiveRunner(cliPath);
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var exit = await runner.RunAsync(JobRequest.Archive(JobKind.Backup, source, history, "full", "tar", true, [media], selection: scopes[0].Selection), log.Enqueue, CancellationToken.None);
        Check(exit.Code == 0, "Real directory backup: " + string.Join(Environment.NewLine, log));
        var receipt = Directory.GetFiles(history, "*.ltexp-record").Single();
        var browser = new ManifestBrowser(receipt);
        Check(browser.Manifest.Entries.All(entry => entry.Path != "unselected.txt"), "Scoped backup excludes siblings");
        var beforeVerify = CatalogEvidence.Read(browser, history);
        Check(beforeVerify.BackedUp && beforeVerify.FileCount == 2 && beforeVerify.VerifiedPaths.Count == 0, "Completed backup has independent readback state");
        log.Clear();
        Check((await runner.RunAsync(JobRequest.Verify(JobKind.Verify, receipt, history, "", [media], ["z.txt"]), log.Enqueue, CancellationToken.None)).Code == 0,
            "Real scoped verify: " + string.Join(Environment.NewLine, log));
        Check(CatalogEvidence.Read(browser, history).VerifiedPaths.SetEquals(["z.txt"]), "Readback evidence covers only the verified file version: " + string.Join(" | ", Directory.GetFiles(history, "*.ltexp-verification").Select(File.ReadAllText)));
        var entries = browser.SelectForExplorer(["Albums", "z.txt"]);
        var cachePath = Path.Combine(root, "real cache");
        await using var cache = new ExplorerCache(cachePath, 4, async (entry, destination, token) =>
        {
            log.Clear();
            var restored = await runner.RunAsync(JobRequest.Restore(receipt, destination, [media], [entry.ManifestPath]), log.Enqueue, token);
            Check(restored.Code == 0, "Real selected directory restore: " + string.Join(Environment.NewLine, log));
        });
        var output = new byte[4];
        Check(await cache.ReadAsync(entries[3], 0, output, 4) == 4 && Encoding.UTF8.GetString(output) == "WXYZ", "Real CLI selected restore, requested last first");
        Check(await cache.ReadAsync(entries[2], 0, output, 4) == 4 && Encoding.UTF8.GetString(output) == "ABCD", "Real CLI selected restore after eviction");
        Console.WriteLine("Real directory-media CLI round trip passed.");
    }

    private static Task WriteFile(string root, string path, string value)
    {
        var absolute = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        return File.WriteAllTextAsync(absolute, value);
    }

    private static (int Status, string Text) ReadNative(nint stream, int count)
    {
        var buffer = Marshal.AllocCoTaskMem(count + 4);
        try
        {
            var status = GetSlot<ReadCallback>(stream, 3)(stream, buffer, count, buffer + count);
            return (status, Marshal.PtrToStringUTF8(buffer, Marshal.ReadInt32(buffer + count))!);
        }
        finally { Marshal.FreeCoTaskMem(buffer); }
    }

    private static int SeekNative(nint stream, long offset) => GetSlot<SeekCallback>(stream, 5)(stream, offset, 0, 0);

    private static int CopyNative(nint stream, string path)
    {
        Marshal.ThrowExceptionForHR(SHCreateStreamOnFileEx(path, 0x1011, 0, true, 0, out var target));
        try { return GetSlot<CopyCallback>(stream, 7)(stream, target, 4, 0, 0); }
        finally { Marshal.Release(target); }
    }

    private static T GetSlot<T>(nint pointer, int index) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(pointer), index * IntPtr.Size));

    private delegate int StartCallback(nint self, nint context);
    private delegate int EndCallback(nint self, int status, nint context, uint effects);
    private delegate int ReadCallback(nint self, nint buffer, int count, nint bytesRead);
    private delegate int SeekCallback(nint self, long offset, int origin, nint newPosition);
    private delegate int CopyCallback(nint self, nint target, long length, nint read, nint written);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateStreamOnFileEx(string path, uint mode, uint attributes, bool create, nint template, out nint stream);

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }
}
