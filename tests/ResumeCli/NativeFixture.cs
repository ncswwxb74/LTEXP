using System.Reflection;
using System.Text;
using LTEXP.Archive.TapeWriting;
using LTEXP.Archive.Writing;
using LTEXP.Cli;

internal static class NativeFixture
{
    // The adapter's file-driver entry point is intentionally internal and unavailable to the production CLI.
    internal static async ValueTask<PhysicalBackup.TapeLease> Open(string executable, string directory, Guid volumeId,
        Guid batchId, CancellationToken token, Func<IArchiveVolume, IArchiveVolume> wrap)
    {
        var method = typeof(NativeArchiveVolume).GetMethod("OpenFileFixtureAsync", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("The tape adapter has no file-driver test entry point.");
        var open = (Task<NativeArchiveVolume>)method.Invoke(null, [executable, directory, volumeId, batchId, token])!;
        var volume = await open;
        return new(wrap(volume), volume);
    }

    internal static void Build(string root, Guid uuid)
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
}
