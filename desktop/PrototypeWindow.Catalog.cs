using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LTEXP.Desktop;

public sealed partial class PrototypeWindow
{
    private sealed record TapeIndex(string Serial, string Batch, PreviewFile Root, int CapacityBlocks = DefaultTapeCapacity)
    {
        public int UsedBlocks { get; set; }
    }
    private sealed record TapeMatch(TapeIndex Index, IReadOnlyList<PreviewFile> Path);

    private readonly List<TapeIndex> _tapeIndexes = [];
    private TapeIndex _currentIndex = null!;
    private TapeIndex _visibleIndex { get => _activeFileTab.Index; set => _activeFileTab.Index = value; }

    private void BuildTapeIndexes()
    {
        _tapeIndexes.Clear();
        var source = _sourceBackupRoot;
        AssignSourceKeys(_sourceDriveRoot, _sourceDriveRoot.Name);
        var projects = source.Children!.Single(entry => entry.Name == L("Projects"));
        var photos = source.Children!.Single(entry => entry.Name == L("Photos"));
        var documents = source.Children!.Single(entry => entry.Name == L("Documents"));

        var archivedProjects = CopyTree(projects, "data/backup-0002.tar", true);
        archivedProjects.Children!.RemoveAll(file => file.Name == "review-notes.txt");
        var archivedRoadmap = archivedProjects.Children.Find(file => file.Name == "roadmap.docx")!;
        archivedRoadmap.Revision = 1;
        archivedRoadmap.Size = "112 KB";
        archivedRoadmap.DependencyTapeSerial = "B52A3F7108";
        ResetDesignRevisions(archivedProjects);

        var archivedDocuments = CopyTree(documents, "data/backup-0003.tar", false);
        archivedDocuments.Children![0].Revision = 1;

        var priorProjects = CopyTree(projects, "data/backup-0001.tar", false);
        priorProjects.Children!.RemoveAll(file => file.Name == "review-notes.txt");
        var priorRoadmap = priorProjects.Children.Find(file => file.Name == "roadmap.docx")!;
        priorRoadmap.Revision = 1;
        priorRoadmap.Size = "112 KB";
        ResetDesignRevisions(priorProjects);

        var batchProjects = CopyTree(priorProjects, "data/backup-0001.tar", false);
        var batchDocuments = CopyTree(archivedDocuments, "data/backup-0002.tar", false);

        _tapeIndexes.Add(NewIndex("B52A3F7108", L("System backup"), [priorProjects]));
        _tapeIndexes.Add(NewIndex("B52A3F7124", L("Previous backup batch"), [batchProjects, batchDocuments]));

        // Included only on tape so parallel browsing demonstrates entries deleted from the source disk.
        var archivedOnly = new PreviewFile("old-report-2025.pdf", "640 MB")
        {
            Package = "data/backup-0001.tar",
            TapeSpans = [new(1950, 1, "old-report-2025.pdf")]
        };

        List<PreviewFile> entries =
        [
            archivedProjects,
            CopyTree(photos, "data/backup-0001.tar", false),
            archivedDocuments,
            archivedOnly
        ];

        _currentIndex = NewIndex(PrimarySerial, L("System backup"), entries, InitialUsedBlocks);
        _tapeIndexes.Insert(0, _currentIndex);
        ShowTapeIndex(_currentIndex);
    }

    private void ResetDesignRevisions(PreviewFile projectsFolder)
    {
        if (projectsFolder.Children?.Find(entry => entry.Name == L("Design files")) is not { } design) return;
        foreach (var child in design.Children ?? [])
        {
            if (child.Name == "architecture.vsdx") child.Revision = 1;
            if (child.Name == L("Drafts"))
                foreach (var draft in child.Children ?? [])
                    if (draft.Name == "notes.md") draft.Revision = 1;
        }
    }

    private static TapeIndex NewIndex(string serial, string batch, List<PreviewFile> entries, int used = InitialUsedBlocks, int capacity = DefaultTapeCapacity)
    {
        SeedTapeLayout(entries);
        return new(serial, batch, new(batch, Children: [new(serial, Children: entries)]), capacity) { UsedBlocks = used };
    }

    private void ShowTapeIndex(TapeIndex index, IReadOnlyList<PreviewFile>? path = null)
    {
        _visibleIndex = index;
        _tapePath.Clear();
        if (path is not null) _tapePath.AddRange(path.Take(path.Count - 1));
        else _tapePath.AddRange([index.Root, index.Root.Children![0]]);
    }

    private static void AssignSourceKeys(PreviewFile file, string path)
    {
        file.SourceKey ??= path;
        if (file.Children is not null)
            foreach (var child in file.Children) AssignSourceKeys(child, path + "\\" + child.Name);
    }

    private IEnumerable<TapeMatch> FindTapeMatches(PreviewFile entry)
    {
        if (entry.SourceKey is null) yield break;
        if (_live)
        {
            if (_liveMatches.TryGetValue(entry.SourceKey, out var matches))
                foreach (var match in matches) yield return match;
            yield break;
        }
        foreach (var index in _tapeIndexes)
            foreach (var path in FindPaths(index.Root, entry.SourceKey, [])) yield return new(index, path);
    }

    private static IEnumerable<IReadOnlyList<PreviewFile>> FindPaths(PreviewFile entry, string key, IReadOnlyList<PreviewFile> ancestors)
    {
        PreviewFile[] path = [.. ancestors, entry];
        if (entry.SourceKey == key) yield return path;
        if (entry.Children is not null)
            foreach (var child in entry.Children)
                foreach (var match in FindPaths(child, key, path)) yield return match;
    }

    private void JumpToTape(TapeMatch match)
    {
        ShowTapeIndex(match.Index, match.Path);
        if (IsParallelView) SyncSourceToTapePath();
        RefreshFileLists();
        var entry = match.Path[^1];
        var target = TapeFiles.Items.OfType<PreviewFileRow>().FirstOrDefault(row =>
            !row.IsPlaceholder && (ReferenceEquals(row.File, entry) || ReferenceEquals(row.File.PendingOriginal, entry)));
        if (target is null) return;
        TapeFiles.SelectedItem = target;
        TapeFiles.ScrollIntoView(target);
        _detailsList = TapeFiles;
        RefreshItemDetails();
    }

    private void JumpToTapeSerial(string serial, PreviewFile? targetFile = null)
    {
        var match = targetFile is not null
            ? FindTapeMatches(targetFile).FirstOrDefault(m => m.Index.Serial == serial)
            : null;
        if (match is not null)
        {
            JumpToTape(match);
            return;
        }
        var index = _tapeIndexes.FirstOrDefault(idx => idx.Serial == serial);
        if (index is null) return;
        ShowTapeIndex(index);
        if (IsParallelView) SyncSourceToTapePath();
        RefreshFileLists();
    }

    private void ReturnToCurrentTape(object sender, RoutedEventArgs args)
    {
        ShowTapeIndex(_currentIndex);
        if (IsParallelView && _sourcePath.Count >= 2) SyncTapeToSourcePath();
        RefreshFileLists();
    }
}
