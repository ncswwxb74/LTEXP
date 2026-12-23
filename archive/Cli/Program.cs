using LTEXP.Cli;

internal static class Program
{
    private const string Help = """
    LTEXP archive tools
      plan   --source DIR --history DIR --mode full|incremental|differential --layout tar|loose [--strict]
      backup --source DIR --history DIR --mode MODE --layout LAYOUT --volume-dir DIR [--volume-dir DIR ...] [--strict]
      restore --manifest FILE --destination DIR --volume-dir DIR [--volume-dir DIR ...] [--select relative/path ...]
      verify --manifest FILE --volume-dir DIR [--volume-dir DIR ...] [--history DIR] [--select relative/path ...]
      tape-verify --manifest FILE --device TAPE0 [--history DIR] [--select relative/path ...]
      import-ltog --database FILE --history DIR
      import --manifest FILE --volume-dir DIR --history DIR
      tape-backup --source DIR --history DIR --mode MODE --layout LAYOUT --device TAPE0 --volume-uuid UUID [--strict] [--batch GUID]
      tape-import --device TAPE0 --history DIR [--batch GUID]
      tape-recover --manifest FILE --history DIR --device TAPE0 --destination DIR [--select relative/path ...]
      tape-restore --device TAPE0 --ranges FILE --destination DIR
      tape-info --device TAPE0 [--map-out FILE]
      tape-read --device TAPE0 --path /file --output FILE
    Directory-backed volumes use a dedicated folder per volume. Use a fresh restore destination.
    """;
    private static void Import(Arguments args)
    {
        string manifest = SafePaths.Full(args.Required("--manifest"));
        var batch = LTEXP.Archive.Planning.ManifestCodec.DecodeBackup(File.ReadAllBytes(manifest));
        if (args.Many("--volume-dir").Length != 1) throw new ArgumentException("Select the completion volume directory.");
        string root = args.Required("--volume-dir");
        string history = args.Required("--history");
        SafePaths.Separate(root,history);
        var record = CatalogRecord.ReadDirectory(root,batch.BatchId);
        if (!record.Manifest.AsSpan().SequenceEqual(File.ReadAllBytes(manifest))) throw new InvalidDataException("Manifest differs from completion volume.");
        using var guard = Media.Lock(history,".ltexp-history-lock");
        record.Save(history);
        Console.WriteLine($"Imported {batch.BatchId} into {history}");
    }
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "help" or "-h") { Console.WriteLine(Help); return 0; }
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        if (Console.IsInputRedirected) _ = Task.Run(async () => {
            try { while (await Console.In.ReadLineAsync() is string line) if (line == "cancel") { cancellation.Cancel(); break; } }
            catch (ObjectDisposedException) { }
        });
        try
        {
            string[] allowed = args[0] switch {
                "plan" or "backup" => ["--source", "--history", "--mode", "--layout", "--volume-dir", "--strict", "--batch", "--select"],
                "restore" => ["--manifest", "--destination", "--volume-dir", "--select", "--history"],
                "verify" => ["--manifest", "--volume-dir", "--select", "--history"],
                "tape-verify" => ["--manifest", "--device", "--select", "--history"],
                "import-ltog" => ["--database", "--history"],
                "import" => ["--manifest", "--volume-dir", "--history"],
                "tape-import" => ["--device", "--history", "--batch"],
                "tape-recover" => ["--manifest", "--history", "--device", "--destination", "--select"],
                "tape-backup" => ["--source", "--history", "--mode", "--layout", "--device", "--volume-uuid", "--batch", "--strict", "--select"],
                "tape-restore" => ["--device", "--ranges", "--destination"],
                "tape-info" => ["--device", "--map-out"], "tape-read" => ["--device", "--path", "--output"],
                _ => throw new ArgumentException("Unknown command. Use --help.") };
            var options = new Arguments(args.Skip(1), allowed);
            switch (args[0])
            {
                case "plan": case "backup": await BackupJob.Run(args[0] == "backup", options, cancellation.Token); break;
                case "restore": await DirectoryRestore.Run(options, cancellation.Token); break;
                case "verify": case "tape-verify": await VerifyJob.Run(args[0] == "tape-verify",options,cancellation.Token); break;
                case "tape-import": await TapeImport.Run(options,cancellation.Token); break;
                case "tape-recover": await TapeRestoreJob.Run(options,cancellation.Token); break;
                case "tape-backup": await PhysicalBackup.Run(options,cancellation.Token); break;
                case "import-ltog": LegacyCatalog.Run(options); break;
                case "import": Import(options); break;
                default: await TapeJob.Run(args[0], options, cancellation.Token); break;
            }
            return 0;
        }
        catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled."); return 130; }
        catch (Exception e)
        {
            if (e.Data["TapeHelperStderr"] is string diagnostics && diagnostics.Length > 0)
                Console.Error.WriteLine(diagnostics);
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }
}
