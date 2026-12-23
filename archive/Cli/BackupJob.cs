using System.Collections.Immutable;
using System.Text.Json;
using LTEXP.Archive.Planning;
using LTEXP.Archive.Writing;
using S = LTEXP.Archive.Sources;
using SourceEntry = LTEXP.Archive.Planning.SourceEntry;

namespace LTEXP.Cli;

internal sealed record BackupSettings(Guid BatchId, string Source, string Catalog, BackupMode Mode, ArchiveLayout Layout,
    ComparisonMode Comparison, string MediaKind, ImmutableArray<string> Selection)
{
    public BackupScope Scope => BackupScope.Create(Source.ToUpperInvariant(), Selection);

    public static BackupSettings Parse(Arguments args, string mediaKind)
    {
        string source = SafePaths.Full(args.Required("--source"));
        string catalog = SafePaths.Full(args.Required("--history"));
        SafePaths.NoLinks(catalog);
        var mode = args.Required("--mode") switch
        {
            "full" => BackupMode.Full,
            "incremental" => BackupMode.Incremental,
            "differential" => BackupMode.Differential,
            _ => throw new ArgumentException("Unknown backup mode.")
        };
        var layout = args.Required("--layout") switch
        {
            "tar" => ArchiveLayout.PaxTar,
            "loose" => ArchiveLayout.LooseFiles,
            _ => throw new ArgumentException("Unknown backup layout.")
        };
        var batch = args.Optional("--batch") is string id ? Guid.Parse(id) : Guid.NewGuid();
        if (batch == Guid.Empty) throw new ArgumentException("The batch UUID cannot be empty.");
        var comparison = args.Optional("--strict") is null ? ComparisonMode.Quick : ComparisonMode.Strict;
        var selections = args.Many("--select");
        var scope = BackupScope.Create(source.ToUpperInvariant(), selections.Length == 0 ? [""] : selections);
        if (BackupSelectionPaths.FindOverlap(source, scope.Selection, catalog) is { } conflict)
            throw new IOException($"Backup history '{catalog}' overlaps selected source '{conflict}'. Choose a history folder outside the selection.");
        return new(batch, source, catalog, mode, layout, comparison, mediaKind, scope.Selection);
    }
}

internal sealed record RetiredTape(Guid VolumeId, ArchiveVolumeCheckpoint? Checkpoint);

internal sealed record BackupJobState(int Version, Guid BatchId, string Source, BackupMode Mode, ArchiveLayout Layout,
    ComparisonMode Comparison, string MediaKind, S.SourceEntry[] OriginalSource, VolumeBudget[] OriginalBudgets,
    PlannerOptions Options, string PlanFingerprint, Guid[] VolumeIds, RetiredTape[] RetiredTapes, string[]? Selection)
{
    public void Validate(BackupSettings settings)
    {
        if (Version != 1 || BatchId != settings.BatchId || !string.Equals(Source, settings.Source, StringComparison.OrdinalIgnoreCase) ||
            Mode != settings.Mode || Layout != settings.Layout || Comparison != settings.Comparison || MediaKind != settings.MediaKind ||
            !settings.Selection.SequenceEqual(Selection ?? [""], StringComparer.Ordinal))
            throw new InvalidDataException("The batch was started with different source, selection, mode, layout, comparison, or media settings.");
        if (OriginalSource is null || OriginalBudgets is null || Options is null || PlanFingerprint is not { Length: 64 } ||
            VolumeIds is null || RetiredTapes is null || VolumeIds.Length == 0 || VolumeIds.Contains(Guid.Empty) ||
            VolumeIds.Distinct().Count() != VolumeIds.Length ||
            !OriginalBudgets.Select(v => v.VolumeId).SequenceEqual(VolumeIds.Take(OriginalBudgets.Length)) ||
            OriginalBudgets.Length == 0 || RetiredTapes.Length > VolumeIds.Length ||
            !RetiredTapes.Select(v => v.VolumeId).SequenceEqual(VolumeIds.Take(RetiredTapes.Length)) ||
            (MediaKind == "tape" ? VolumeIds.Length - RetiredTapes.Length > 1 : RetiredTapes.Length != 0))
            throw new InvalidDataException("The saved backup plan or media order is invalid.");
    }

    public static BackupJobState? Load(BackupSettings settings)
    {
        var path = StatePath(settings);
        if (!File.Exists(path)) return null;
        var state = JsonSerializer.Deserialize<BackupJobState>(File.ReadAllBytes(path))
            ?? throw new InvalidDataException("Missing backup job state.");
        state.Validate(settings);
        return state;
    }

    public void Save(BackupSettings settings)
    {
        Validate(settings);
        var path = StatePath(settings);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, this);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static string StatePath(BackupSettings settings) =>
        SafePaths.Child(settings.Catalog, settings.BatchId.ToString("N") + ".ltexp-job");
}

internal static class BackupJob
{
    public static async Task Run(bool write, Arguments args, CancellationToken token)
    {
        var settings = BackupSettings.Parse(args, "directory");
        var roots = args.Many("--volume-dir").Select(SafePaths.Full).ToArray();
        for (int i = 0; i < roots.Length; i++)
        {
            SafePaths.Separate(settings.Source, roots[i]);
            SafePaths.Separate(settings.Catalog, roots[i]);
            for (int j = 0; j < i; j++) SafePaths.Separate(roots[i], roots[j]);
        }
        using var historyLock = write ? Media.Lock(settings.Catalog, ".ltexp-history-lock") : null;
        var state = BackupJobState.Load(settings);
        if (ShowCompleted(settings)) return;
        if (write && roots.Length == 0) throw new ArgumentException("Select at least one volume directory.");
        if (write && state is not null && roots.Length < state.VolumeIds.Length)
            throw new InvalidDataException("Supply all saved volume directories in their original order before adding any new ones.");
        var history = CatalogRecord.History(settings.Catalog);
        var volumes = new List<IArchiveVolume>();
        var locks = new List<FileStream>();
        try
        {
            for (int i = 0; i < roots.Length; i++)
            {
                var root = roots[i];
                bool original = state is not null && i < state.VolumeIds.Length;
                if (!write && !File.Exists(SafePaths.Child(root, ".ltexp-volume-id"))) continue;
                var volume = Media.Open(root, initialize: write && !original);
                if (original && state!.VolumeIds[i] != volume.VolumeId)
                    throw new InvalidDataException($"Expected saved volume {state.VolumeIds[i]:D} at position {i + 1}.");
                if (volumes.Any(v => v.VolumeId == volume.VolumeId))
                    throw new InvalidDataException($"Volume {volume.VolumeId:D} was supplied twice.");
                if (write) locks.Add(Media.Lock(root, ".ltexp-writer-lock"));
                volumes.Add(volume);
            }
            var source = new JobSource(settings, state?.OriginalSource);
            var budgets = await ReadBudgets(volumes, token);
            var plan = MakePlan(settings, history, state, source, budgets, token);
            PrintPlan(plan, budgets);
            if (!write) return;
            CheckRequiredFull(plan);
            var volumeIds = volumes.Select(v => v.VolumeId).ToArray();
            if (state is null)
            {
                state = NewState(settings, plan, source, budgets, volumeIds, token);
                state.Save(settings);
            }
            else if (volumeIds.Length != state.VolumeIds.Length)
            {
                state = state with { VolumeIds = volumeIds };
                state.Save(settings);
            }
            var result = await Execute(settings, history, plan, source, volumes, token);
            string completionRoot = roots[volumes.FindIndex(v => v.VolumeId == result.Manifest.CompletionVolumeId)];
            Console.WriteLine("Completed manifest: " + SafePaths.Child(completionRoot, ManifestCodec.BackupPath(settings.BatchId)[1..]));
        }
        finally { foreach (var handle in locks) handle.Dispose(); }
    }

    internal static bool ShowCompleted(BackupSettings settings)
    {
        var path = CatalogPath(settings);
        if (!File.Exists(path)) return false;
        var record = JsonSerializer.Deserialize<CatalogRecord>(File.ReadAllBytes(path))
            ?? throw new InvalidDataException("Missing completion record.");
        var manifest = record.Open().Manifest;
        if (manifest.BatchId != settings.BatchId || manifest.Scope.Id != settings.Scope.Id || manifest.Mode != settings.Mode ||
            manifest.Layout != settings.Layout || manifest.Comparison != settings.Comparison)
            throw new InvalidDataException("The completed batch has different source or plan settings.");
        Console.WriteLine($"Batch {settings.BatchId:D} is already complete.");
        Console.WriteLine("Completed manifest: " + path);
        return true;
    }

    internal static string CatalogPath(BackupSettings settings) =>
        SafePaths.Child(settings.Catalog, settings.BatchId.ToString("N") + ".ltexp-record");

    internal static async Task<VolumeBudget[]> ReadBudgets(IReadOnlyList<IArchiveVolume> volumes, CancellationToken token)
    {
        var budgets = new VolumeBudget[volumes.Count];
        for (int i = 0; i < budgets.Length; i++)
            budgets[i] = new(volumes[i].VolumeId, await volumes[i].GetAvailableBytesAsync(token), 0);
        return budgets;
    }

    internal static BackupPlan MakePlan(BackupSettings settings, BackupHistory history, BackupJobState? state,
        JobSource source, VolumeBudget[] budgets, CancellationToken token)
    {
        var original = state?.OriginalSource ?? source.Scan(token).Entries.ToArray();
        var plan = BackupPlanner.Plan(settings.BatchId, settings.Scope, settings.Mode, settings.Layout, settings.Comparison,
            original.Select(Convert), history, state?.OriginalBudgets ?? budgets, state?.Options);
        if (state is not null && plan.FingerprintSha256 != state.PlanFingerprint)
            throw new InvalidDataException("The saved plan cannot be recreated with the current backup history and planner.");
        return plan;
    }

    internal static void PrintPlan(BackupPlan plan, VolumeBudget[] budgets)
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            batch = plan.BatchId, mode = plan.Mode.ToString(), layout = plan.Layout.ToString(), selection = plan.Scope.Selection,
            plan.BaselineBatchId,
            plan.RequiredFull, plan.HistoricalVolumes, units = plan.Units.Length, plannedBytes = plan.Units.Sum(u => u.EstimatedBytes),
            changes = plan.Changes.GroupBy(c => c.Change).ToDictionary(g => g.Key.ToString(), g => g.Count()),
            Placement = plan.EstimatePlacement(budgets)
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    internal static void CheckRequiredFull(BackupPlan plan)
    {
        if (plan.RequiredFull) throw new IOException("A completed full backup for this source is required.");
    }

    internal static BackupJobState NewState(BackupSettings settings, BackupPlan plan, JobSource source,
        VolumeBudget[] budgets, Guid[] ids, CancellationToken token) =>
        new(1, settings.BatchId, settings.Source, settings.Mode, settings.Layout, settings.Comparison, settings.MediaKind,
            source.Scan(token).Entries.ToArray(), budgets, plan.Options, plan.FingerprintSha256, ids, [], settings.Selection.ToArray());

    internal static async Task<ArchiveWriteResult> Execute(BackupSettings settings, BackupHistory history, BackupPlan plan,
        JobSource source, IReadOnlyList<IArchiveVolume> volumes, CancellationToken token, ArchiveWriteOptions? options = null)
    {
        var result = await ArchiveWriter.WriteAsync(plan, history, volumes, source.Open, source.Observe, token, options);
        var evidence = result.Evidence;
        new CatalogRecord(evidence.Manifest, evidence.Marker, evidence.VolumeManifest, evidence.Index).Save(settings.Catalog);
        return result;
    }

    internal sealed class JobSource(BackupSettings settings, S.SourceEntry[]? original)
    {
        private readonly S.WindowsSourceScanner scanner = new();
        private S.SourceScanResult? scan;
        private Dictionary<string, S.SourceEntry>? byPath;
        private readonly HashSet<string> scaffolding = SelectionParents(settings.Selection);

        public S.SourceScanResult Scan(CancellationToken token)
        {
            if (scan is not null) return scan;
            var current = scanner.Scan(settings.Source,
                settings.Comparison == ComparisonMode.Strict ? S.SourceScanMode.Strict : S.SourceScanMode.Quick,
                token, settings.Selection);
            foreach (var issue in current.Issues) Console.Error.WriteLine($"{issue.RelativePath}: {issue.Message}");
            if (current.Issues.Any(issue => issue.Kind != S.SourceIssueKind.HardLinkSkipped))
                throw new IOException("Incomplete source enumeration. Resolve the reported entries before archiving.");
            byPath = current.Entries.ToDictionary(e => e.RelativePath, StringComparer.Ordinal);
            if (original is not null)
            {
                var saved = original.ToDictionary(e => e.RelativePath, StringComparer.Ordinal);
                var changed = saved.Keys.Union(byPath.Keys, StringComparer.Ordinal).Where(path =>
                    !saved.TryGetValue(path, out var before) || !byPath.TryGetValue(path, out var after) ||
                    !SameSource(before, after, scaffolding.Contains(path))).Order(StringComparer.Ordinal).ToImmutableArray();
                if (!changed.IsEmpty) throw new SourceChangedException(changed);
            }
            scan = current;
            return current;
        }

        public ValueTask<Stream> Open(SourceEntry entry, PlannedStream stream, CancellationToken token)
        {
            var snapshot = Scan(token);
            var actual = byPath![entry.Path];
            return scanner.OpenStream(snapshot, actual, actual.Streams.Single(s => s.Name == stream.Name), token);
        }

        public ValueTask<IEnumerable<SourceEntry>> Observe(CancellationToken token)
        {
            var snapshot = Scan(token);
            scanner.ValidateSnapshot(snapshot, token);
            return ValueTask.FromResult((original ?? snapshot.Entries).Select(Convert));
        }

        private static bool SameSource(S.SourceEntry before, S.SourceEntry after, bool scaffold) =>
            before.Kind == after.Kind && before.Identity == after.Identity && before.Attributes == after.Attributes &&
            before.LinkCount == after.LinkCount && before.ReparsePoint == after.ReparsePoint &&
            before.Times.CreationFileTime == after.Times.CreationFileTime &&
            (scaffold || before.Times.LastWriteFileTime == after.Times.LastWriteFileTime &&
                // Explicit access-time updates can also advance NTFS change time.
                (before.Times.ChangeFileTime == after.Times.ChangeFileTime || before.Times.LastAccessFileTime != after.Times.LastAccessFileTime)) &&
            before.Streams.SequenceEqual(after.Streams);

        private static HashSet<string> SelectionParents(ImmutableArray<string> selection)
        {
            var parents = new HashSet<string>(StringComparer.Ordinal);
            foreach (string selected in selection)
            {
                for (string path = selected; path.Length != 0;)
                {
                    int slash = path.LastIndexOf('/');
                    path = slash < 0 ? "" : path[..slash];
                    parents.Add(path);
                }
            }
            return parents;
        }
    }

    private static SourceEntry Convert(S.SourceEntry entry)
    {
        string path = entry.RelativePath;
        var times = new FileTimes(entry.Times.CreationFileTime,entry.Times.LastWriteFileTime,entry.Times.LastAccessFileTime);
        if (entry.IsSkipped) return new(path,EntryKind.Skipped,times,SkipReason:"Hard link skipped",HardLinkCount:entry.LinkCount);
        if (entry.Kind == S.SourceEntryKind.ReparsePoint) {
            var reparse = entry.ReparsePoint!;
            var kind = reparse.Tag switch { 0xA000000C => EntryKind.SymbolicLink, 0xA0000003 => EntryKind.Junction, _ => EntryKind.Skipped };
            if (kind == EntryKind.Skipped) return new(path,kind,times,SkipReason:$"Unsupported reparse tag {reparse.Tag:x8}");
            return new(path,kind,times,LinkTarget:DirectoryRestore.EncodeLinkTarget(entry));
        }
        if (entry.Kind == S.SourceEntryKind.Directory) {
            if (entry.Streams.Any(s=>s.Name != "")) throw new InvalidDataException($"Directory contains named streams that this format cannot yet represent: {path}");
            return new(path,EntryKind.Directory,times);
        }
        return new(path, EntryKind.File,times,entry.Streams.Select(s=>new SourceStream(s.Name,s.Length,s.Sha256?.ToLowerInvariant())).ToImmutableArray());
    }
}
