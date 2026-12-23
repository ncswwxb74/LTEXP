using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Xml;
using LTEXP.Desktop.Core;
using LTEXP.Archive.Planning;

if (args.Length is < 1 or > 2) throw new ArgumentException("Pass the absolute directory of the built archive fixture.");
var temporary = Directory.CreateTempSubdirectory("ltexp-desktop-");
try
{
    var xml = Path.Combine(temporary.FullName, "legacy index.xml");
    File.WriteAllText(xml, """
        <?xml version="1.0"?>
        <ltfsindex xmlns="urn:test" version="2.4.0">
          <volumeuuid>demo-volume</volumeuuid><generationnumber>17</generationnumber>
          <directory><name>Test tape</name><contents>
            <file><name percentencoded="true">caf%C3%A9%20%26%20tape.txt</name><length>4294967297</length></file>
            <directory><name>Photos</name><contents>
              <directory><name>Empty</name></directory>
              <file><name> Space .txt </name><length>0</length></file>
            </contents></directory>
          </contents></directory>
        </ltfsindex>
        """);
    var library = new IndexLibrary(Path.Combine(temporary.FullName, "library"));
    var imported = library.Import(xml);
    Check(library.Import(xml).Path == imported.Path && library.Files().Single() == imported.Path, "Deduplicate imports");
    File.Delete(xml);
    var index = IndexLibrary.ReadFile(imported.Path);
    Check(index.Generation == "17" && index.Volume == "demo-volume" && index.Root.TapePath == "/", "Index metadata");
    Check(index.Entries.Single(e => e.TapePath == "/café & tape.txt").Size == 4294967297, "64-bit size and name decoding");
    Check(index.Entries.Any(e => e.TapePath == "/Photos/ Space .txt ") &&
        index.Entries.Any(e => e.TapePath == "/Photos/Empty" && e.IsFolder && e.Children.Count == 0), "Exact paths and empty folders");
    Expect<XmlException>(() => TapeIndex.Read(new MemoryStream(Encoding.UTF8.GetBytes("<!DOCTYPE ltfsindex><ltfsindex/>"))));
    Expect<InvalidDataException>(() => TapeIndex.Read(new MemoryStream(Encoding.UTF8.GetBytes("<other/>"))));

    var source = Directory.CreateDirectory(Path.Combine(temporary.FullName, "source space")).FullName;
    var history = Path.Combine(temporary.FullName, "history");
    var common = temporary.FullName;
    Check(BackupSelectionPaths.FindOverlap(common, ["source space"], history) is null, "History under a shared ancestor is not in the selection");
    Check(BackupSelectionPaths.FindOverlap(common, ["source space"], Path.Combine(source, "history")) == source, "History inside picked directory is blocked");
    Check(BackupSelectionPaths.FindOverlap(common, ["history/data.txt"], history) == Path.Combine(history, "data.txt"), "A path inside history cannot be selected");
    Check(BackupSelectionPaths.FindOverlap(common, [], history) == common && BackupSelectionPaths.FindOverlap(common, [""], history) == common, "Whole root includes nested history");
    var first = Path.Combine(temporary.FullName, "volume one");
    var second = Path.Combine(temporary.FullName, "volume two");
    var destination = Path.Combine(temporary.FullName, "restore");
    var plan = JobRequest.Archive(JobKind.Plan, source, history, "full", "tar", true, [first]);
    Check(plan.Arguments.SequenceEqual(["plan", "--source", source, "--history", history, "--mode", "full", "--layout", "tar", "--strict"]), "Plan arguments");
    var backup = JobRequest.Archive(JobKind.Backup, source, history, "incremental", "loose", false, [first, second]);
    Check(backup.Arguments.SequenceEqual(["backup", "--source", source, "--history", history, "--mode", "incremental", "--layout", "loose", "--volume-dir", first, "--volume-dir", second]), "Backup arguments");
    var restore = JobRequest.Restore(imported.Path, destination, [first, second], ["Photos/Empty", "café & tape.txt"]);
    Check(restore.Arguments.SequenceEqual(["restore", "--manifest", imported.Path, "--destination", destination, "--volume-dir", first, "--volume-dir", second, "--select", "Photos/Empty", "--select", "café & tape.txt"]), "Restore arguments");
    Check(!JobRequest.Restore(imported.Path, destination, [first], []).Arguments.Contains("--select"), "Whole manifest restore");
    Expect<ArgumentException>(() => JobRequest.Restore(imported.Path, destination, [first], ["../outside"]));
    Check(JobRequest.TapeInfo("TAPE0").Arguments.SequenceEqual(["tape-info", "--device", "TAPE0"]), "Tape info arguments");
    var tape = JobRequest.TapeRead("TAPE0", "/café & tape.txt", Path.Combine(destination, "out space.txt"));
    Check(tape.Arguments.SequenceEqual(["tape-read", "--device", "TAPE0", "--path", "/café & tape.txt", "--output", Path.Combine(destination, "out space.txt")]), "Tape read arguments");

    var runner = new ArchiveRunner(args[0], TimeSpan.FromSeconds(2));
    var log = new ConcurrentQueue<string>();
    var completed = await runner.RunAsync(restore, log.Enqueue, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
    Check(completed.Code == 0 && log.Contains("[stderr] fixture stderr"), "Exit and stderr");
    Check(JsonSerializer.Deserialize<string[]>(log.Single(line => line.StartsWith('[') && !line.StartsWith("[stderr]")))!.SequenceEqual(restore.Arguments), "Argument quoting and stdout");
    Check((await runner.RunAsync(JobRequest.TapeInfo("fail"), _ => { }, CancellationToken.None)).Code == 7, "Failed exit status");
    foreach (var forced in new[] { false, true })
    {
        log.Clear();
        using var cancel = new CancellationTokenSource();
        var exit = await runner.RunAsync(JobRequest.TapeInfo(forced ? "ignore-cancel" : "receive-cancel"), line =>
        {
            log.Enqueue(line);
            if (line.StartsWith("[stderr]")) cancel.Cancel();
        }, cancel.Token).WaitAsync(TimeSpan.FromSeconds(10));
        Check(exit.CancellationRequested && exit.Forced == forced, "Cancellation outcome");
        if (!forced) Check(exit.Code == 130 && log.Contains("stdin=cancel; eof=True"), "Cancellation command and EOF");
    }
    await ExplorerTests.Run(temporary.FullName, source, history, imported.Path, args.Length == 2 ? args[1] : null);
    Console.WriteLine("Desktop core tests passed.");
}
finally { temporary.Delete(recursive: true); }

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void Expect<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}
