using System.Collections.ObjectModel;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace LTEXP.Desktop;

internal sealed record PreviewFile(string Name, string Size = "", List<PreviewFile>? Children = null)
{
    public string Size { get; set; } = Size;
    public bool IsFolder => Children is not null;
    public bool LiveDirectoryRead { get; set; }
    public bool LiveFolderMayHaveChildren { get; init; }
    public long? LiveLength { get; init; }
    public long? LiveModified { get; init; }
    public Guid[] LiveVolumes { get; init; } = [];
    public bool IsLiveEntry { get; init; }
    public LTEXP.Archive.Planning.BackupMode? LiveMode { get; init; }
    public LTEXP.Archive.Planning.DataLocation[] LiveLocations { get; init; } = [];
    public bool IsVirtualMissing { get; init; }
    public string? SourceKey { get; set; }
    public int Revision { get; set; } = 1;
    public PreviewFile? PendingOriginal { get; init; }
    public PreviewChange PendingChange { get; set; }
    public string? Package { get; set; }
    public bool HasIncremental { get; set; }
    public string? DependencyTapeSerial { get; set; }
    public IReadOnlyList<PreviewTapeSpan> TapeSpans { get; set; } = [];
}

internal enum PreviewChange { None, Added, Updated }
internal enum NameTone { Default, Diff, CurrentBatchFull }

public sealed class PreviewFileRow
{
    internal PreviewFileRow(PreviewFile file, string status, UIElement statusElement, PreviewChange change,
        UIElement? tapeStrip, Brush iconBrush, Brush nameForeground, UIElement? treeGuides = null, bool isTape = false,
        bool isPlaceholder = false, bool isMergedGroup = false, string[]? hiddenNames = null, string? sizeOverride = null,
        int indentLevel = 0, bool hasChildren = false, bool isExpanded = false,
        string expandKey = "", string[]? relativeParents = null, bool showAllTags = false)
    {
        File = file;
        Status = status;
        StatusElement = statusElement;
        Change = change;
        TapeStrip = tapeStrip;
        IconBrush = iconBrush;
        NameForeground = nameForeground;
        TreeGuides = treeGuides;
        IsTape = isTape;
        IsPlaceholder = isPlaceholder;
        IsMergedGroup = isMergedGroup;
        HiddenNames = hiddenNames ?? [];
        Size = sizeOverride ?? file.Size;
        IndentLevel = indentLevel;
        HasChildren = hasChildren;
        IsExpanded = isExpanded;
        ExpandKey = expandKey;
        RelativeParents = relativeParents ?? [];
        ShowAllTags = showAllTags;
    }

    internal PreviewFile File { get; }
    internal PreviewChange Change { get; }
    public bool IsTape { get; }
    public bool IsPlaceholder { get; }
    public bool IsMergedGroup { get; }
    public string[] HiddenNames { get; }
    public bool ShowAllTags { get; }
    public int IndentLevel { get; }
    public bool HasChildren { get; }
    public bool IsExpanded { get; }
    public string ExpandKey { get; }
    public string[] RelativeParents { get; }
    public string SelectionKey => RelativeParents.Length == 0 ? File.Name : string.Join('/', RelativeParents) + "/" + File.Name;
    public GridLength StatusColumnWidth => new(IsTape ? (ShowAllTags ? 168 : 124) : (ShowAllTags ? 202 : 138));
    public Thickness IndentMargin => new(IndentLevel * 16, 0, 0, 0);
    public Visibility ExpanderVisibility => !IsPlaceholder && !IsMergedGroup && File.IsFolder && HasChildren
        ? Visibility.Visible : Visibility.Collapsed;
    public string ExpanderGlyph => IsExpanded ? "\uE70D" : "\uE76C";
    public string Name => File.Name;
    public Brush NameForeground { get; }
    public string Size { get; }
    public string Status { get; }
    public UIElement StatusElement { get; }
    public UIElement? TapeStrip { get; }
    public UIElement? TreeGuides { get; }
    public int TreeGuideRowSpan => IsTape && TapeStrip is not null ? 1 : 2;
    public Visibility ContentVisibility => IsPlaceholder ? Visibility.Collapsed : Visibility.Visible;
    public Visibility TapeStripVisibility => TapeStrip is null ? Visibility.Collapsed : Visibility.Visible;
    public string Glyph => IsMergedGroup ? "\uE712" : File.IsFolder ? "\uE8B7" : "\uE8A5";
    public Brush IconBrush { get; }
    public Visibility AddedVisibility => !IsPlaceholder && Change == PreviewChange.Added ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UpdatedVisibility => !IsPlaceholder && Change == PreviewChange.Updated ? Visibility.Visible : Visibility.Collapsed;
    public override string ToString() => Name;
}

public sealed partial class PrototypeWindow : Window
{
    private const string PrimarySerial = "B52A3F7091";
    private List<PreviewFile> _sourcePath => _activeFileTab.SourcePath;
    private List<PreviewFile> _tapePath => _activeFileTab.TapePath;
    private readonly List<PreviewOperation> _operations = [];
    private readonly Stack<PlanSnapshot> _undoStack = [];
    private readonly Stack<PlanSnapshot> _redoStack = [];
    private bool _duplicateDismissed;
    private readonly List<string> _logText = [];
    private readonly Dictionary<string, bool> _expandOverrides = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedMergeGroups = new(StringComparer.Ordinal);
    private readonly ObservableCollection<PreviewFileRow> _sourceItems = [];
    private readonly ObservableCollection<PreviewFileRow> _tapeItems = [];
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(6) };
    private PreviewFile _sourceDriveRoot = null!;
    private PreviewFile _sourceBackupRoot = null!;
    private int _nextPackage = 4;
    private bool _refreshingRows;
    private bool _syncScrollPreferred = true;
    private bool _updatingSyncToggle;
    private bool _suppressScrollSync;
    private string? _lastFileViewScope;
    private ScrollViewer? _syncLeader;
    private bool _scrollHooksAttached;
    private ScrollViewer? _sourceScroll;
    private ScrollViewer? _tapeScroll;
    private RunState _state;
    private readonly bool _live;

    private enum RunState { Ready, Running, Paused, Stopped, Complete }
    private sealed record PlanSnapshot(List<PreviewOperation> Operations, int NextPackage, RunState State);
    private sealed record PreviewOperation(bool Backup, string Source, string Destination,
        PreviewFile Entry, PreviewFile Parent, PreviewFile Result, string? DuplicateWarning = null)
    {
        public bool Done { get; set; }
        public LiveJob? Job { get; init; }
    }

    private bool IsParallelView => !_live && ParallelToggle?.IsChecked == true;
    private bool IsSyncScroll => IsParallelView && SyncScrollToggle?.IsChecked == true;
    private bool IsShowAllTags => ShowAllBackupsToggle?.IsChecked == true;
    private static string L(string text) => Ui.Text(text);
    private static string F(string text, params object?[] args) => Ui.Format(text, args);

    public PrototypeWindow() : this(false) { }

    internal PrototypeWindow(bool live)
    {
        _live = live;
        InitializeComponent();
        SourceFiles.ItemsSource = _sourceItems;
        TapeFiles.ItemsSource = _tapeItems;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(PreviewTitleBar);
        InitializeFileGestures();
        InitializeCapacityHover();
        Root.Loaded += SizeWindow;
        Root.PreviewKeyDown += HandlePlanShortcuts;
        Root.Loaded += (_, _) => EnsureScrollSyncHooks();
        SourceFiles.Loaded += (_, _) => EnsureScrollSyncHooks();
        TapeFiles.Loaded += (_, _) => EnsureScrollSyncHooks();
        SourceFiles.SizeChanged += (_, _) => EnsureScrollSyncHooks();
        TapeFiles.SizeChanged += (_, _) => EnsureScrollSyncHooks();
        SourceFiles.ContainerContentChanging += (_, _) => EnsureScrollSyncHooks();
        TapeFiles.ContainerContentChanging += (_, _) => EnsureScrollSyncHooks();
#if LTEXP_UI_PREVIEW
        Root.Loaded += (_, _) => MaybeCapturePreviewSnapshots();
#endif
        Closed += (_, _) =>
        {
            _clock.Stop();
            _discoveryTimer.Stop();
            _driveOpTimer?.Stop();
            ClearCapacityHover();
        };
        _clock.Tick += (_, _) => Advance();
        SetPage(DrivesPage);
        Navigation.SelectedItem = DrivesNav;
        if (_live)
        {
            InitializeLive();
            return;
        }
        InitSettings();

        var designDrafts = new PreviewFile(L("Drafts"), "14 MB", [new("notes.md", "14 MB") { Revision = 2 }]);
        var designFiles = new PreviewFile(L("Design files"), "4.2 MB",
            [new("architecture.vsdx", "4.2 MB") { Revision = 2 }, designDrafts]);

        List<PreviewFile> fullBackupChildren =
        [
            new(L("Driver archive"), "1.4 GB", [new("lto-driver.inf", "120 KB"), new("hba-fw.bin", "1.4 GB")]),
            ..Enumerable.Range(1, 8).Select(n => new PreviewFile($"snapshot-{n:D2}.vhdx", "12 GB")),
            new("recovery.json", "84 KB"),
            new("system-image.vhdx", "178 GB")
        ];
        List<PreviewFile> photoChildren =
        [
            ..Enumerable.Range(1, 7).Select(n => new PreviewFile(F("Album-{0:D2}", n), "120 MB", [new("cover.jpg", "120 MB")])),
            ..Enumerable.Range(1, 10).Select(n => new PreviewFile($"IMG_{n:D3}.jpg", "6 MB")),
            new("trip.mp4", "28.6 GB")
        ];

        _sourceBackupRoot = new PreviewFile(L("Backups"), Children:
        [
            new(L("Full system backup"), "182 GB", fullBackupChildren),
            new(L("Projects"), "41.2 GB",
                [designFiles, new("roadmap.docx", "120 KB") { Revision = 2 }, new("demo.mp4", "41.2 GB"), new("review-notes.txt", "8 KB")]),
            new(L("Photos"), "28.6 GB", photoChildren),
            new(L("Documents"), "1.8 GB", [new("records.pdf", "1.8 GB") { Revision = 2 }]),
            new("backup-notes.txt", "24 KB")
        ]);
        _sourceDriveRoot = new PreviewFile("E:", Children: [_sourceBackupRoot]);
        _sourcePath.AddRange([_sourceDriveRoot, _sourceBackupRoot]);

        BuildTapeIndexes();
        InitializeDrivesAndCartridges();
        CreateFileTab(_activeFileTab);
        RefreshFileLists();
        RefreshPlan();
        RefreshDrive();
        AddLog("Tape drive detected", @"IOCTL_STORAGE_QUERY_PROPERTY \\.\TAPE0 .. \\.\TAPE9",
            string.Join("\r\n", _drives.Select(d => d.Display)), "Ready");
        AddLog("Cartridge loaded", "tape load TAPE0", $"LTFS 2.4.0\r\nSerial: {PrimarySerial}", "Complete");
        AddLog("Index preview read", "tape index TAPE0", "Generation: 7\r\nPartition: data", "Complete");
    }

    private void SizeWindow(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= SizeWindow;
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
        var work = display.WorkArea;
        double scale = Root.XamlRoot.RasterizationScale;
        int width = Math.Min(work.Width, (int)(1320 * scale));
        int height = Math.Min(work.Height, (int)(810 * scale));
        presenter.PreferredMinimumWidth = Math.Min(width, (int)(900 * scale));
        presenter.PreferredMinimumHeight = Math.Min(height, (int)(510 * scale));
        AppWindow.MoveAndResize(new RectInt32(work.X + (work.Width - width) / 2,
            work.Y + (work.Height - height) / 2, width, height), display);
    }

    private void EnsureScrollSyncHooks()
    {
        if (_scrollHooksAttached) return;
        if (FilesPage.Visibility != Visibility.Visible) return;
        SourceFiles.ApplyTemplate();
        TapeFiles.ApplyTemplate();
        _sourceScroll ??= Descendant<ScrollViewer>(SourceFiles);
        _tapeScroll ??= Descendant<ScrollViewer>(TapeFiles);
        if (_sourceScroll is null || _tapeScroll is null) return;
        _scrollHooksAttached = true;
        _sourceScroll.BringIntoViewOnFocusChange = false;
        _tapeScroll.BringIntoViewOnFocusChange = false;
        _sourceScroll.ViewChanged += (_, _) => SyncScroll(_sourceScroll, _tapeScroll);
        _tapeScroll.ViewChanged += (_, _) => SyncScroll(_tapeScroll, _sourceScroll);
        if (IsSyncScroll) AlignScrollOffsets();
    }

    private void SyncScroll(ScrollViewer origin, ScrollViewer target)
    {
        if (!IsSyncScroll || _suppressScrollSync) return;
        if (_syncLeader is not null && !ReferenceEquals(_syncLeader, origin)) return;
        if (Math.Abs(origin.VerticalOffset - target.VerticalOffset) < 0.5) return;
        _syncLeader = origin;
        target.ChangeView(null, origin.VerticalOffset, null, true);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (ReferenceEquals(_syncLeader, origin)) _syncLeader = null;
        });
    }

    private void AlignScrollOffsets()
    {
        EnsureScrollSyncHooks();
        if (!IsSyncScroll || _sourceScroll is null || _tapeScroll is null) return;
        SyncScroll(_sourceScroll, _tapeScroll);
    }

#if LTEXP_UI_PREVIEW
    private async void MaybeCapturePreviewSnapshots()
    {
        if (Environment.GetEnvironmentVariable("LTEXP_PREVIEW_SNAPSHOT_DIR") is not { Length: > 0 } dir) return;
        try
        {
            Directory.CreateDirectory(dir);
            await Task.Delay(700);
            Navigation.SelectedItem = FilesNav;
            SetPage(FilesPage);
            await Task.Delay(700);
            await RenderRootPngAsync(Path.Combine(dir, "snapshot-files-default.png"));
            foreach (var name in new[] { L("Full system backup"), L("Photos") })
            {
                if (SourceFiles.Items.OfType<PreviewFileRow>().FirstOrDefault(r => !r.IsPlaceholder && r.Name == name) is { ExpandKey.Length: > 0 } row)
                    ToggleExpandByKey(row.ExpandKey);
            }
            await Task.Delay(400);
            await RenderRootPngAsync(Path.Combine(dir, "snapshot-files-merged.png"));
            foreach (var name in new[] { L("Full system backup"), L("Photos") })
            {
                if (SourceFiles.Items.OfType<PreviewFileRow>().FirstOrDefault(r => !r.IsPlaceholder && r.Name == name) is { ExpandKey.Length: > 0 } row)
                    ToggleExpandByKey(row.ExpandKey);
            }
            foreach (var name in new[] { L("Projects"), L("Design files"), L("Drafts") })
            {
                if (SourceFiles.Items.OfType<PreviewFileRow>().FirstOrDefault(r => !r.IsPlaceholder && r.Name == name) is { ExpandKey.Length: > 0 } row)
                    ToggleExpandByKey(row.ExpandKey);
            }
            await Task.Delay(400);
            await RenderRootPngAsync(Path.Combine(dir, "snapshot-files-expanded.png"));
            ShowAllBackupsToggle.IsChecked = true;
            await Task.Delay(400);
            await RenderRootPngAsync(Path.Combine(dir, "snapshot-files-all-tags.png"));
            ShowAllBackupsToggle.IsChecked = false;
            ParallelToggle.IsChecked = false;
            await Task.Delay(400);
            await RenderRootPngAsync(Path.Combine(dir, "snapshot-files-parallel-off.png"));
            ParallelToggle.IsChecked = true;
            await Task.Delay(400);
            var stageRows = SourceFiles.Items.OfType<PreviewFileRow>()
                .Where(r => !r.IsPlaceholder && r.Name is "review-notes.txt" or "roadmap.docx")
                .ToArray();
            if (stageRows.Length > 0)
            {
                Stage(true, stageRows, null);
                await Task.Delay(400);
                await RenderRootPngAsync(Path.Combine(dir, "snapshot-files-staged.png"));
            }
            var srcProjects = SourceFiles.Items.OfType<PreviewFileRow>()
                .FirstOrDefault(r => !r.IsPlaceholder && r.Name == L("Projects"));
            var tapeProjects = TapeFiles.Items.OfType<PreviewFileRow>()
                .FirstOrDefault(r => !r.IsPlaceholder && r.Name == L("Projects"));
            if (srcProjects is not null && tapeProjects is not null)
            {
                string? liveHint = PreviewDuplicateHint(true, [srcProjects], tapeProjects);
                Stage(true, [srcProjects], tapeProjects);
                await Task.Delay(400);
                await RenderRootPngAsync(Path.Combine(dir, "snapshot-files-duplicate-warning.png"));

                bool afterDupNotice = DuplicateNotice.Visibility == Visibility.Visible;
                int countDup = _operations.Count;
                bool canUndoAfterDup = UndoButton.IsEnabled;
                bool canRedoAfterDup = RedoButton.IsEnabled;
                bool handledZ = TryHandlePlanShortcut(VirtualKey.Z, ctrlDown: true, shiftDown: false);
                int countAfterZ = _operations.Count;
                bool noticeAfterZ = DuplicateNotice.Visibility == Visibility.Visible;
                bool canRedoAfterZ = RedoButton.IsEnabled;
                bool handledY = TryHandlePlanShortcut(VirtualKey.Y, ctrlDown: true, shiftDown: false);
                int countAfterY = _operations.Count;
                bool noticeAfterY = DuplicateNotice.Visibility == Visibility.Visible;
                UndoClick(this, new RoutedEventArgs());
                int countAfterBtnUndo = _operations.Count;
                RedoClick(this, new RoutedEventArgs());
                int countAfterBtnRedo = _operations.Count;

                var docRow = SourceFiles.Items.OfType<PreviewFileRow>().FirstOrDefault(r => !r.IsPlaceholder && r.Name == L("Documents"));
                int beforeIncTag = _operations.Count;
                if (docRow is not null) StageIncrementalFromTag(docRow.File, docRow.RelativeParents);
                int afterIncTag = _operations.Count;
                bool incExpanded = docRow?.IsExpanded ?? false;

                await File.WriteAllTextAsync(Path.Combine(dir, "snapshot-verify.txt"), string.Join(Environment.NewLine,
                    $"LiveHint={liveHint}",
                    $"DupVisible={afterDupNotice} Count={countDup} Undo={canUndoAfterDup} Redo={canRedoAfterDup}",
                    $"Ctrl+Z: handled={handledZ} Count={countAfterZ} DupVisible={noticeAfterZ} Redo={canRedoAfterZ}",
                    $"Ctrl+Y: handled={handledY} Count={countAfterY} DupVisible={noticeAfterY}",
                    $"BtnUndoRedo: CountAfterUndo={countAfterBtnUndo} CountAfterRedo={countAfterBtnRedo}",
                    $"IncTagClick: before={beforeIncTag} after={afterIncTag} docExpanded={incExpanded}"));

                ClearUndoHistory();
                _operations.Clear();
                RefreshFileLists();
                RefreshPlan();
                if (SourceFiles.Items.OfType<PreviewFileRow>().FirstOrDefault(r => !r.IsPlaceholder && r.Name == L("Documents")) is { ExpandKey.Length: > 0 } docsExpand)
                    ToggleExpandByKey(docsExpand.ExpandKey);
                await Task.Delay(250);
                var restoreRows = TapeFiles.Items.OfType<PreviewFileRow>()
                    .Where(r => !r.IsPlaceholder && r.Name is "records.pdf" or "roadmap.docx" or "old-report-2025.pdf")
                    .ToArray();
                if (restoreRows.Length > 0)
                {
                    Stage(false, restoreRows, null);
                    await Task.Delay(400);
                    await RenderRootPngAsync(Path.Combine(dir, "snapshot-files-restore-schedule.png"));
                }
            }
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "snapshot-error.txt"), ex.ToString());
        }
        finally
        {
            Close();
        }
    }

    private async Task RenderRootPngAsync(string path)
    {
        var rtb = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
        await rtb.RenderAsync(Root);
        var pixels = await rtb.GetPixelsAsync();
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
            Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(
            Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
            Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
            (uint)rtb.PixelWidth, (uint)rtb.PixelHeight, 96, 96,
            System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(pixels));
        await encoder.FlushAsync();
        stream.Seek(0);
        using var fs = File.Create(path);
        await stream.AsStreamForRead().CopyToAsync(fs);
    }
#endif

    private static T? Descendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (Descendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private void SelectPage(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (DrivesPage is null || sender.SelectedItem is null) return;
        SetPage(sender.SelectedItem == FilesNav ? FilesPage : sender.SelectedItem == LogsNav ? LogsPage : DrivesPage);
    }

    private void ShowSettings(object sender, RoutedEventArgs args)
    {
        Navigation.SelectedItem = null;
        SetPage(SettingsPage);
    }

    private void SetPage(FrameworkElement selected)
    {
        if (selected != FilesPage)
        {
            ClearFileGesture();
            ClearCapacityHover();
        }
        foreach (var page in new FrameworkElement[] { DrivesPage, FilesPage, LogsPage, SettingsPage })
            page.Visibility = page == selected ? Visibility.Visible : Visibility.Collapsed;
        if (selected == FilesPage)
        {
            DispatcherQueue.TryEnqueue(EnsureScrollSyncHooks);
            RefreshFileLists();
        }
        if (selected == LogsPage) ScrollToLatestLog();
    }

    private void FillFacts(Grid target, int columns, params (string Label, string Value)[] facts)
    {
        target.Children.Clear();
        target.ColumnDefinitions.Clear();
        target.RowDefinitions.Clear();
        for (int column = 0; column < columns; column++) target.ColumnDefinitions.Add(new());
        for (int row = 0; row < (facts.Length + columns - 1) / columns; row++) target.RowDefinitions.Add(new());
        for (int i = 0; i < facts.Length; i++)
        {
            var text = new StackPanel { Spacing = 4 };
            text.Children.Add(Muted(L(facts[i].Label)));
            text.Children.Add(Heading(facts[i].Value));
            var card = Card(text);
            Grid.SetColumn(card, i % columns);
            Grid.SetRow(card, i / columns);
            target.Children.Add(card);
        }
    }

    private static string Location(List<PreviewFile> path, char separator) => string.Join(separator, path.Select(entry => entry.Name));

    private static PreviewFile CopyTree(PreviewFile file, string? package, bool incremental) =>
        new(file.Name, file.Size, file.Children?.Select(child => CopyTree(child, package, incremental)).ToList())
        {
            SourceKey = file.SourceKey,
            Revision = file.Revision,
            Package = package,
            HasIncremental = incremental
        };

    private static PreviewFile? PreviewCopy(PreviewFile file, PreviewFile? previous, string? package)
    {
        List<PreviewFile>? changes = null;
        if (file.Children is { } children)
        {
            changes = [];
            foreach (var child in children)
            {
                var existing = previous?.Children?.Find(entry => entry.Name == child.Name);
                if (existing is not null && existing.IsFolder != child.IsFolder) continue;
                if (PreviewCopy(child, existing, package) is { } change) changes.Add(change);
            }
        }
        if (previous is not null && (changes is not null ? changes.Count == 0 :
            previous.SourceKey == file.SourceKey && previous.Revision == file.Revision && previous.Size == file.Size))
            return null;

        return new(file.Name, file.Size, changes)
        {
            SourceKey = file.SourceKey,
            Revision = file.Revision,
            Package = package,
            HasIncremental = package is not null && previous is not null,
            PendingOriginal = previous,
            PendingChange = previous is null ? PreviewChange.Added : PreviewChange.Updated
        };
    }

    private bool HasActiveLtfsCartridge => _activeDrive is { Phase: DrivePhase.Loaded, Cartridge.IsLtfs: true };
    private bool CanBrowseTape => _live || HasActiveLtfsCartridge || _visibleIndex != _currentIndex;

    private IEnumerable<PreviewFile> VisibleChildren(PreviewFile parent, bool tape)
    {
        if (parent.IsVirtualMissing) return [];
        if (_live && !tape) return LiveDiskChildren(parent);
        var children = new Dictionary<string, PreviewFile>(StringComparer.Ordinal);
        if (parent.PendingChange == PreviewChange.Updated && parent.PendingOriginal?.Children is { } original)
            foreach (var child in original) children[child.Name] = child;
        if (parent.Children is not null)
            foreach (var child in parent.Children) children[child.Name] = child;
        foreach (var operation in _operations.Where(item => !item.Done && item.Backup == tape &&
            (ReferenceEquals(item.Parent, parent) || ReferenceEquals(item.Parent, parent.PendingOriginal))))
            children[operation.Result.Name] = operation.Result;
        return children.Values;
    }

    private void RepairPath(List<PreviewFile> path, bool tape)
    {
        for (int index = 1; index < path.Count; index++)
        {
            string name = path[index].Name;
            var folder = VisibleChildren(path[index - 1], tape).FirstOrDefault(entry => entry.IsFolder && entry.Name == name);
            if (folder is not null) path[index] = folder;
            else if (IsParallelView && index >= 2 && path[index].IsVirtualMissing) continue;
            else
            {
                path.RemoveRange(index, path.Count - index);
                break;
            }
        }
    }

    private void SyncTapeToSourcePath()
    {
        if (!CanBrowseTape || _sourcePath.Count < 2 || _visibleIndex.Root.Children is not { Count: > 0 }) return;
        var tapeRoot = _visibleIndex.Root.Children[0];
        _tapePath.Clear();
        _tapePath.AddRange([_visibleIndex.Root, tapeRoot]);
        foreach (var segment in _sourcePath.Skip(2))
        {
            var current = _tapePath[^1];
            var match = VisibleChildren(current, tape: true).FirstOrDefault(entry => entry.IsFolder && entry.Name == segment.Name);
            _tapePath.Add(match ?? new PreviewFile(segment.Name, Children: []) { IsVirtualMissing = true });
        }
    }

    private void SyncSourceToTapePath()
    {
        if (_tapePath.Count < 2) return;
        _sourcePath.Clear();
        _sourcePath.AddRange([_sourceDriveRoot, _sourceBackupRoot]);
        foreach (var segment in _tapePath.Skip(2))
        {
            var current = _sourcePath[^1];
            var match = VisibleChildren(current, tape: false).FirstOrDefault(entry => entry.IsFolder && entry.Name == segment.Name);
            _sourcePath.Add(match ?? new PreviewFile(segment.Name, Children: []) { IsVirtualMissing = true });
        }
    }

    private bool ArePathsParallel() =>
        _sourcePath.Count >= 2 &&
        _tapePath.Count >= 2 &&
        ReferenceEquals(_sourcePath[1], _sourceBackupRoot) &&
        _sourcePath.Skip(2).Select(entry => entry.Name).SequenceEqual(_tapePath.Skip(2).Select(entry => entry.Name), StringComparer.Ordinal);

    private void ParallelViewChanged(object sender, RoutedEventArgs args)
    {
        if (_live || FilesPage is null || SourceFiles is null || SyncScrollToggle is null) return;
        _updatingSyncToggle = true;
        try
        {
            if (IsParallelView)
            {
                SyncScrollToggle.IsEnabled = true;
                SyncScrollToggle.IsChecked = _syncScrollPreferred;
                if (_sourcePath.Count < 2) _sourcePath.Add(_sourceBackupRoot);
                SyncTapeToSourcePath();
            }
            else
            {
                _syncScrollPreferred = SyncScrollToggle.IsChecked == true;
                SyncScrollToggle.IsChecked = false;
                SyncScrollToggle.IsEnabled = false;
                _sourcePath.RemoveAll(entry => entry.IsVirtualMissing);
                _tapePath.RemoveAll(entry => entry.IsVirtualMissing);
            }
        }
        finally { _updatingSyncToggle = false; }
        RefreshFileLists();
        if (IsSyncScroll) DispatcherQueue.TryEnqueue(AlignScrollOffsets);
    }

    private void SyncScrollChanged(object sender, RoutedEventArgs args)
    {
        if (_updatingSyncToggle || FilesPage is null || SourceFiles is null || SyncScrollToggle is null) return;
        if (!IsParallelView)
        {
            _updatingSyncToggle = true;
            try
            {
                SyncScrollToggle.IsChecked = false;
                SyncScrollToggle.IsEnabled = false;
            }
            finally { _updatingSyncToggle = false; }
            return;
        }
        _syncScrollPreferred = SyncScrollToggle.IsChecked == true;
        if (IsSyncScroll) AlignScrollOffsets();
    }

    private void ShowAllTagsChanged(object sender, RoutedEventArgs args)
    {
        if (FilesPage is not null && SourceFiles is not null) RefreshFileLists();
    }

    private void ToggleExpandByKey(string key)
    {
        if (string.IsNullOrEmpty(key)) return;
        bool currentlyExpanded = SourceFiles.Items.OfType<PreviewFileRow>()
            .Concat(TapeFiles.Items.OfType<PreviewFileRow>())
            .FirstOrDefault(row => row.ExpandKey == key)?.IsExpanded ?? false;
        _expandOverrides[key] = !currentlyExpanded;
        RefreshFileLists();
    }

    private void ToggleFolderExpand(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string key }) ToggleExpandByKey(key);
    }

    private void ExpandMergedGroup(string groupKey)
    {
        if (string.IsNullOrEmpty(groupKey)) return;
        _expandedMergeGroups.Add(groupKey);
        RefreshFileLists();
    }

    private void StageIncrementalFromTag(PreviewFile file, string[] relativeParents)
    {
        if (!HasActiveLtfsCartridge || DriveBusy || ActiveCartridge?.WriteProtected == true ||
            _state is RunState.Running or RunState.Paused)
            return;
        if (_visibleIndex != _currentIndex)
        {
            ShowTapeIndex(_currentIndex);
            if (IsParallelView && _sourcePath.Count >= 2) SyncTapeToSourcePath();
            RefreshFileLists();
        }
        var row = SourceFiles.Items.OfType<PreviewFileRow>().FirstOrDefault(r =>
            !r.IsPlaceholder && !r.IsMergedGroup && ReferenceEquals(r.File, file) && r.RelativeParents.SequenceEqual(relativeParents))
            ?? new PreviewFileRow(file, "", new Border(), PreviewChange.None, null,
                new SolidColorBrush(FolderDisplayColor(file, relativeParents.Length, file.IsFolder, false)),
                NameForegroundBrush(NameTone.Default), relativeParents: relativeParents);
        Stage(true, [row], null);
    }

    private bool ShouldExpand(string expandKey, bool hasChildren) =>
        hasChildren && _expandOverrides.TryGetValue(expandKey, out bool manual) && manual;

    private string MakeExpandKey(bool parallel, bool tape, string[] relPath) =>
        (parallel ? "p:" : tape ? "t:" : "s:") + Location(tape ? _tapePath : _sourcePath, '/') + "/" + string.Join('/', relPath);

    private void RefreshFileLists(FileTabState? tabToRestore = null)
    {
        ClearCapacityHover();
        if (!_live) ReplanTapeWrites();
        EnsureScrollSyncHooks();
        double savedSrcY = 0;
        double savedTapeY = 0;
        bool shouldRestoreScroll = false;
        _suppressScrollSync = true;
        _refreshingRows = true;
        try
        {
            RepairPath(_sourcePath, tape: false);
            RepairPath(_tapePath, tape: true);
            if (IsParallelView && CanBrowseTape && _sourcePath.Count >= 2 && !ArePathsParallel())
                SyncTapeToSourcePath();

            string scope = $"{IsParallelView}|{_visibleIndex.Serial}|{Location(_sourcePath, '\\')}|{Location(_tapePath, '/')}";
            shouldRestoreScroll = _lastFileViewScope == scope;
            _lastFileViewScope = scope;
            if (shouldRestoreScroll)
            {
                savedSrcY = _sourceScroll?.VerticalOffset ?? 0;
                savedTapeY = _tapeScroll?.VerticalOffset ?? 0;
            }

            SourceAddress.Text = _live ? _sourcePath[^1].SourceKey! : Location(_sourcePath, '\\') + (_sourcePath.Count == 1 ? "\\" : "");
            TapeAddress.Text = CanBrowseTape ? Location(_tapePath, '/') : "";
            SourceUp.IsEnabled = _sourcePath.Count > 1 || (_live && Path.GetDirectoryName(_sourcePath[0].SourceKey) is not null);
            TapeUp.IsEnabled = CanBrowseTape && _tapePath.Count > (_live ? 2 : 1);

            SourceHeaderStatusCol.Width = new GridLength(IsShowAllTags ? 202 : 138);
            TapeHeaderStatusCol.Width = new GridLength(IsShowAllTags ? 168 : 124);

            if (IsParallelView && CanBrowseTape && ArePathsParallel() &&
                !_sourcePath[^1].IsVirtualMissing && !_tapePath[^1].IsVirtualMissing)
            {
                PopulateParallelTree(_sourcePath[^1], _tapePath[^1], tabToRestore?.SourceSelection, tabToRestore?.TapeSelection);
            }
            else
            {
                ResetTreeRows(SourceFiles, _sourceItems, _sourcePath[^1], tape: false, tabToRestore?.SourceSelection);
                ResetTreeRows(TapeFiles, _tapeItems, CanBrowseTape ? _tapePath[^1] : null, tape: true, tabToRestore?.TapeSelection);
            }

            if (_sourcePath[^1].IsVirtualMissing)
            {
                SourceEmpty.Visibility = Visibility.Visible;
                SourceEmpty.Text = L("This folder is not on the source disk.");
            }
            else if (SourceFiles.Items.Count == 0)
            {
                SourceEmpty.Visibility = Visibility.Visible;
                SourceEmpty.Text = L("This folder is empty.");
            }
            else
            {
                SourceEmpty.Visibility = Visibility.Collapsed;
            }

            if (!CanBrowseTape)
            {
                TapeEmptyPanel.Visibility = Visibility.Visible;
                GoToDrivesButton.Visibility = Visibility.Visible;
                TapeEmpty.Text = L(_activeDrive is { Phase: DrivePhase.Loaded, Cartridge.IsLtfs: false }
                    ? "Current cartridge is unformatted. Format as LTFS in Drives."
                    : "No LTFS cartridge loaded.");
            }
            else if (_tapePath[^1].IsVirtualMissing)
            {
                TapeEmptyPanel.Visibility = Visibility.Visible;
                GoToDrivesButton.Visibility = Visibility.Collapsed;
                TapeEmpty.Text = L("This folder is not on this tape.");
            }
            else if (TapeFiles.Items.Count == 0)
            {
                TapeEmptyPanel.Visibility = Visibility.Visible;
                GoToDrivesButton.Visibility = Visibility.Collapsed;
                TapeEmpty.Text = L(_live && _visibleIndex == _currentIndex ? "Drop files here to queue a new batch, or open the backup catalog." : "This folder is empty.");
            }
            else
            {
                TapeEmptyPanel.Visibility = Visibility.Collapsed;
                GoToDrivesButton.Visibility = Visibility.Collapsed;
            }

            ReturnToTape.Visibility = _visibleIndex == _currentIndex ? Visibility.Collapsed : Visibility.Visible;
            TapeSummary.Text = _live ? _liveVolume?.ToString("D") ?? L("No confirmed cartridge") :
                _visibleIndex != _currentIndex ? F("Index preview · {0}", _visibleIndex.Serial) :
                HasActiveLtfsCartridge ? $"{ActiveCartridge!.Serial} · {ActiveCartridge.FormatVersion}" :
                _activeDrive is { Phase: DrivePhase.Loaded, Cartridge: { } raw } ? F("{0} · Unformatted", raw.Serial) :
                L("No cartridge loaded");
            int realSourceCount = SourceFiles.Items.OfType<PreviewFileRow>().Count(row => !row.IsPlaceholder && !row.IsMergedGroup && row.IndentLevel == 0);
            int realTapeCount = TapeFiles.Items.OfType<PreviewFileRow>().Count(row => !row.IsPlaceholder && !row.IsMergedGroup && row.IndentLevel == 0);
            FileSummary.Text = F("Source: {0} items · Tape: {1} items", realSourceCount, realTapeCount);
        }
        finally { _refreshingRows = false; }
        RestoreFileScrollOffsets(shouldRestoreScroll ? savedSrcY : 0, shouldRestoreScroll ? savedTapeY : 0);
        RefreshTabHeader();
        RefreshItemDetails();
        RefreshCapacity();
    }

    private void RestoreFileScrollOffsets(double sourceY, double tapeY)
    {
        if (FilesPage.Visibility != Visibility.Visible || (_sourceScroll is null && _tapeScroll is null))
        {
            _suppressScrollSync = false;
            return;
        }
        void Apply()
        {
            if (_sourceScroll is not null)
                _sourceScroll.ChangeView(null, Math.Clamp(sourceY, 0, _sourceScroll.ScrollableHeight), null, true);
            if (_tapeScroll is not null)
                _tapeScroll.ChangeView(null, Math.Clamp(tapeY, 0, _tapeScroll.ScrollableHeight), null, true);
        }
        SourceFiles.UpdateLayout();
        TapeFiles.UpdateLayout();
        Apply();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            SourceFiles.UpdateLayout();
            TapeFiles.UpdateLayout();
            Apply();
            _suppressScrollSync = false;
        });
    }

    private static bool RowsMatchStructure(PreviewFileRow a, PreviewFileRow b) =>
        (!(a.File.IsLiveEntry || b.File.IsLiveEntry) || (ReferenceEquals(a.File, b.File) && !a.IsTape))
        && (a.TapeStrip is null) == (b.TapeStrip is null)
        && a.IsPlaceholder == b.IsPlaceholder
        && a.IsMergedGroup == b.IsMergedGroup
        && a.IsTape == b.IsTape
        && a.IndentLevel == b.IndentLevel
        && a.IsExpanded == b.IsExpanded
        && a.HasChildren == b.HasChildren
        && a.Change == b.Change
        && a.ShowAllTags == b.ShowAllTags
        && a.SelectionKey == b.SelectionKey
        && a.ExpandKey == b.ExpandKey
        && a.Status == b.Status
        && a.Size == b.Size
        && a.HiddenNames.Length == b.HiddenNames.Length
        && (a.TreeGuides is Panel pa ? pa.Children.Count : 0) == (b.TreeGuides is Panel pb ? pb.Children.Count : 0)
        && EqualsBrush(a.IconBrush, b.IconBrush)
        && EqualsBrush(a.NameForeground, b.NameForeground);

    private static bool EqualsBrush(Brush a, Brush b) =>
        a is SolidColorBrush sa && b is SolidColorBrush sb ? sa.Color == sb.Color : ReferenceEquals(a, b);

    private static void ApplyRowDiff(ListView list, ObservableCollection<PreviewFileRow> current,
        IReadOnlyList<PreviewFileRow> next, HashSet<string> selection)
    {
        int prefix = 0;
        while (prefix < current.Count && prefix < next.Count && RowsMatchStructure(current[prefix], next[prefix]))
            prefix++;

        int suffix = 0;
        while (current.Count - suffix > prefix && next.Count - suffix > prefix &&
               RowsMatchStructure(current[current.Count - 1 - suffix], next[next.Count - 1 - suffix]))
            suffix++;

        int oldMidEnd = current.Count - suffix;
        int newMidEnd = next.Count - suffix;
        int oldMidLen = oldMidEnd - prefix;
        int newMidLen = newMidEnd - prefix;
        int replaceLen = Math.Min(oldMidLen, newMidLen);

        for (int i = 0; i < replaceLen; i++)
            current[prefix + i] = next[prefix + i];
        for (int i = oldMidLen - 1; i >= replaceLen; i--)
            current.RemoveAt(prefix + i);
        for (int i = replaceLen; i < newMidLen; i++)
            current.Insert(prefix + i, next[prefix + i]);

        var live = new HashSet<PreviewFileRow>(current);
        var toDeselect = list.SelectedItems.OfType<PreviewFileRow>()
            .Where(row => row.IsPlaceholder || row.IsMergedGroup || !selection.Contains(row.SelectionKey) || !live.Contains(row))
            .ToArray();
        foreach (var row in toDeselect) list.SelectedItems.Remove(row);
        var selected = list.SelectedItems.OfType<PreviewFileRow>().ToHashSet();
        foreach (var row in current.Where(row => !row.IsPlaceholder && !row.IsMergedGroup && selection.Contains(row.SelectionKey) && !selected.Contains(row)))
            list.SelectedItems.Add(row);
    }

    private sealed record ParallelKeyItem((bool IsFolder, string Name) Key, PreviewFile? SrcFile, PreviewFile? TapeFile,
        IReadOnlyList<StatusPart> SrcStatus, bool Expanded, bool HasExpander, bool HasKids,
        bool HasSrcKids, bool HasTapeKids, string ExpandKey, bool CanMerge, string Bucket);

    private void PopulateParallelTree(PreviewFile sourceParent, PreviewFile tapeParent, string[]? selectedSource, string[]? selectedTape)
    {
        var sourceSel = (selectedSource ?? SelectedKeys(SourceFiles)).ToHashSet(StringComparer.Ordinal);
        var tapeSel = (selectedTape ?? SelectedKeys(TapeFiles)).ToHashSet(StringComparer.Ordinal);
        string[] pendingBackupTargets = _operations.Where(op => !op.Done && op.Backup).Select(op => op.Destination).ToArray();
        string[] pendingRestoreTargets = _operations.Where(op => !op.Done && !op.Backup).Select(op => op.Destination).ToArray();

        var sourceRows = new List<PreviewFileRow>();
        var tapeRows = new List<PreviewFileRow>();

        void Walk(PreviewFile? srcParent, PreviewFile? tParent, int level, string[] relParents,
            bool[] srcAncestorMore, bool[] tapeAncestorMore, Color[] srcAncestorColors, Color[] tapeAncestorColors)
        {
            string sourcePrefix = Location(_sourcePath, '\\') + (relParents.Length == 0 ? "\\" : "\\" + string.Join('\\', relParents) + "\\");
            string tapePrefix = Location(_tapePath, '/') + (relParents.Length == 0 ? "/" : "/" + string.Join('/', relParents) + "/");

            var srcChildren = srcParent is null
                ? new Dictionary<(bool IsFolder, string Name), PreviewFile>()
                : VisibleChildren(srcParent, tape: false).ToDictionary(entry => (entry.IsFolder, entry.Name));
            var tChildren = tParent is null
                ? new Dictionary<(bool IsFolder, string Name), PreviewFile>()
                : VisibleChildren(tParent, tape: true).ToDictionary(entry => (entry.IsFolder, entry.Name));

            var unionKeys = srcChildren.Keys.Union(tChildren.Keys)
                .OrderBy(key => !key.IsFolder)
                .ThenBy(key => key.Name, Comparer<string>.Create(NaturalCompare))
                .ToArray();

            var prepared = new List<ParallelKeyItem>(unionKeys.Length);
            foreach (var key in unionKeys)
            {
                srcChildren.TryGetValue(key, out var srcFile);
                tChildren.TryGetValue(key, out var tapeFile);
                bool hasSrcKids = srcFile is not null && VisibleChildren(srcFile, tape: false).Any();
                bool hasTapeKids = tapeFile is not null && VisibleChildren(tapeFile, tape: true).Any();
                bool hasKids = hasSrcKids || hasTapeKids;
                string[] childRel = [.. relParents, key.Name];
                string expandKey = MakeExpandKey(parallel: true, tape: false, childRel);
                IReadOnlyList<StatusPart> srcStatus = srcFile is not null ? BackupStatus(srcFile) : [];
                bool expanded = key.IsFolder && ShouldExpand(expandKey, hasKids);
                bool hasExpander = key.IsFolder && hasKids;

                bool hasDiff = (srcStatus.Any(s => s.IsDiffTag))
                    || (tapeFile is not null && FindSourceByKey(tapeFile.SourceKey) is { } sm && DetectSourceChanges(sm, tapeFile).Any());
                bool pending = (srcFile?.PendingChange ?? PreviewChange.None) != PreviewChange.None
                    || (tapeFile?.PendingChange ?? PreviewChange.None) != PreviewChange.None;
                bool canMerge = !expanded && !hasDiff && !pending;
                string bucket = srcFile is not null && tapeFile is not null ? "backed"
                    : srcFile is not null ? (FindTapeMatches(srcFile).Any() ? "backed-other" : "unbacked")
                    : "tapeonly";
                prepared.Add(new(key, srcFile, tapeFile, srcStatus, expanded, hasExpander, hasKids,
                    hasSrcKids, hasTapeKids, expandKey, canMerge, bucket));
            }

            string groupPrefix = MakeExpandKey(parallel: true, tape: false, relParents);
            var slots = CollapseSimilarRuns(prepared, item => (item.Key.IsFolder, item.Key.Name, item.CanMerge, item.Bucket), groupPrefix);
            var defaultText = NameForegroundBrush(NameTone.Default);
            var mutedBrush = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];

            for (int i = 0; i < slots.Count; i++)
            {
                var slot = slots[i];
                bool hasMoreSrc = false;
                bool hasMoreTape = false;
                for (int j = i + 1; j < slots.Count; j++)
                {
                    if (!hasMoreSrc && slots[j].Bucket != "tapeonly") hasMoreSrc = true;
                    if (!hasMoreTape && slots[j].Bucket != "unbacked" && slots[j].Bucket != "backed-other") hasMoreTape = true;
                    if (hasMoreSrc && hasMoreTape) break;
                }

                if (slot.IsEllipsis)
                {
                    string tip = string.Join("\n", slot.HiddenNames.Take(10));
                    if (slot.HiddenNames.Length > 10) tip += "\n" + F("… {0} more", slot.HiddenNames.Length - 10);
                    var srcEllipsisFile = new PreviewFile("……") { SourceKey = tip };
                    var srcGuides = BuildTreeGuides(level, srcAncestorMore, hasMoreSrc, false, false, srcAncestorColors, default, isContinuationOnly: true);
                    var srcEllipsisRow = new PreviewFileRow(srcEllipsisFile, tip,
                        EllipsisStatusElement(slot.GroupKey, slot.HiddenCount, slot.HiddenNames), PreviewChange.None, null,
                        mutedBrush, mutedBrush, srcGuides, isMergedGroup: true, hiddenNames: slot.HiddenNames, sizeOverride: "",
                        indentLevel: level, expandKey: slot.GroupKey, relativeParents: relParents, showAllTags: IsShowAllTags);

                    PreviewFileRow tapeEllipsisRow;
                    if (slot.Bucket is "backed" or "tapeonly")
                    {
                        var tapeGuides = BuildTreeGuides(level, tapeAncestorMore, hasMoreTape, false, false, tapeAncestorColors, default, isContinuationOnly: true);
                        tapeEllipsisRow = new PreviewFileRow(srcEllipsisFile, tip,
                            EllipsisStatusElement(slot.GroupKey, slot.HiddenCount, slot.HiddenNames), PreviewChange.None, null,
                            mutedBrush, mutedBrush, tapeGuides, isTape: true, isMergedGroup: true, hiddenNames: slot.HiddenNames,
                            sizeOverride: "", indentLevel: level, expandKey: slot.GroupKey, relativeParents: relParents, showAllTags: IsShowAllTags);
                    }
                    else
                    {
                        var tapeGuides = BuildTreeGuides(level, tapeAncestorMore, hasMoreTape, false, false, tapeAncestorColors, default, isPlaceholder: true);
                        tapeEllipsisRow = new PreviewFileRow(new PreviewFile(""), "", new Border(), PreviewChange.None, null,
                            mutedBrush, defaultText, tapeGuides, isTape: true, isPlaceholder: true, sizeOverride: "",
                            indentLevel: level, relativeParents: relParents, showAllTags: IsShowAllTags);
                    }

                    sourceRows.Add(srcEllipsisRow);
                    tapeRows.Add(tapeEllipsisRow);
                    continue;
                }

                var entry = slot.Item!;
                var key = entry.Key;
                var srcFile = entry.SrcFile;
                var tapeFile = entry.TapeFile;
                string[] childRel = [.. relParents, key.Name];
                Color srcFolderColor = FolderDisplayColor(srcFile, level, key.IsFolder, tape: false);
                Color tapeFolderColor = FolderDisplayColor(tapeFile, level, key.IsFolder, tape: true);

                PreviewFileRow tapeRow;
                if (tapeFile is not null)
                {
                    var change = DetectChange(tapeFile, tapePrefix, pendingBackupTargets);
                    string[] deps = DependencySerials(tapeFile);
                    var status = TapeVersion(tapeFile, deps);
                    var guides = BuildTreeGuides(level, tapeAncestorMore, hasMoreTape, entry.Expanded && entry.HasTapeKids,
                        entry.HasExpander, tapeAncestorColors, tapeFolderColor);
                    tapeRow = new PreviewFileRow(tapeFile, StatusDescription(status, deps),
                        StatusElement(status, tapeFile, relParents, entry.ExpandKey, tape: true), change, CreateTapeStrip(tapeFile),
                        new SolidColorBrush(tapeFolderColor), NameForegroundBrush(TapeNameTone(tapeFile)), guides, isTape: true,
                        indentLevel: level, hasChildren: entry.HasKids, isExpanded: entry.Expanded, expandKey: entry.ExpandKey,
                        relativeParents: relParents, showAllTags: IsShowAllTags);
                }
                else
                {
                    var guides = BuildTreeGuides(level, tapeAncestorMore, hasMoreTape, false, false, tapeAncestorColors, tapeFolderColor, isPlaceholder: true);
                    tapeRow = new PreviewFileRow(new PreviewFile("", "", key.IsFolder ? [] : null), "",
                        new Border(), PreviewChange.None, null, new SolidColorBrush(FolderDisplayColor(null, 0, false, true)),
                        defaultText, guides, isTape: true, isPlaceholder: true, sizeOverride: "", indentLevel: level,
                        relativeParents: relParents, showAllTags: IsShowAllTags);
                }

                PreviewFileRow srcRow;
                UIElement? spacer = null;
                if (srcFile is not null)
                {
                    var change = DetectChange(srcFile, sourcePrefix, pendingRestoreTargets);
                    var guides = BuildTreeGuides(level, srcAncestorMore, hasMoreSrc, entry.Expanded && entry.HasSrcKids,
                        entry.HasExpander, srcAncestorColors, srcFolderColor);
                    srcRow = new PreviewFileRow(srcFile, StatusDescription(entry.SrcStatus, []),
                        StatusElement(entry.SrcStatus, srcFile, relParents, entry.ExpandKey, tape: false), change, spacer,
                        new SolidColorBrush(srcFolderColor), NameForegroundBrush(SourceNameTone(srcFile)), guides,
                        indentLevel: level, hasChildren: entry.HasKids, isExpanded: entry.Expanded, expandKey: entry.ExpandKey,
                        relativeParents: relParents, showAllTags: IsShowAllTags);
                }
                else
                {
                    var guides = BuildTreeGuides(level, srcAncestorMore, hasMoreSrc, false, false, srcAncestorColors, srcFolderColor, isPlaceholder: true);
                    srcRow = new PreviewFileRow(new PreviewFile("", "", key.IsFolder ? [] : null), "",
                        new Border(), PreviewChange.None, spacer, new SolidColorBrush(FolderDisplayColor(null, 0, false, false)),
                        defaultText, guides, isPlaceholder: true, sizeOverride: "", indentLevel: level,
                        relativeParents: relParents, showAllTags: IsShowAllTags);
                }

                sourceRows.Add(srcRow);
                tapeRows.Add(tapeRow);

                if (entry.Expanded)
                    Walk(srcFile, tapeFile, level + 1, childRel, [.. srcAncestorMore, hasMoreSrc], [.. tapeAncestorMore, hasMoreTape],
                        [.. srcAncestorColors, srcFolderColor], [.. tapeAncestorColors, tapeFolderColor]);
            }
        }

        Walk(sourceParent, tapeParent, 0, [], [], [], [], []);

        ApplyRowDiff(SourceFiles, _sourceItems, sourceRows, sourceSel);
        ApplyRowDiff(TapeFiles, _tapeItems, tapeRows, tapeSel);
    }

    private static PreviewChange DetectChange(PreviewFile file, string pathPrefix, string[] pendingTargets)
    {
        var change = file.PendingChange;
        if (change == PreviewChange.None && file.IsFolder && pendingTargets.Any(target =>
            target.StartsWith(pathPrefix + file.Name + (pathPrefix.Contains('/') ? '/' : '\\'), StringComparison.Ordinal)))
            change = PreviewChange.Updated;
        return change;
    }

    private sealed record SingleTreeItem(PreviewFile File, PreviewChange Change, string[] Dependencies,
        IReadOnlyList<StatusPart> Status, bool HasKids, string ExpandKey, bool Expanded, bool HasExpander,
        bool CanMerge, string Bucket);

    private void ResetTreeRows(ListView list, ObservableCollection<PreviewFileRow> collection, PreviewFile? rootParent, bool tape, string[]? selectedKeys)
    {
        var selection = (selectedKeys ?? SelectedKeys(list)).ToHashSet(StringComparer.Ordinal);
        var rows = new List<PreviewFileRow>();
        if (rootParent is not null)
        {
            char separator = tape ? '/' : '\\';
            string[] pendingTargets = _operations.Where(op => !op.Done && op.Backup == tape).Select(op => op.Destination).ToArray();
            var mutedBrush = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];

            void Walk(PreviewFile parent, int level, string[] relParents, bool[] ancestorMore, Color[] ancestorColors)
            {
                string prefix = Location(tape ? _tapePath : _sourcePath, separator) +
                    (relParents.Length == 0 ? separator.ToString() : separator + string.Join(separator, relParents) + separator);
                var children = VisibleChildren(parent, tape)
                    .OrderBy(entry => !entry.IsFolder)
                    .ThenBy(entry => entry.Name, Comparer<string>.Create(NaturalCompare))
                    .ToArray();

                var prepared = new List<SingleTreeItem>(children.Length);
                foreach (var file in children)
                {
                    var change = DetectChange(file, prefix, pendingTargets);
                    string[] dependencies = tape ? DependencySerials(file) : [];
                    var status = tape ? TapeVersion(file, dependencies) : BackupStatus(file);
                    bool hasKids = file.IsFolder && (_live && !tape && !file.LiveDirectoryRead && file.LiveFolderMayHaveChildren || VisibleChildren(file, tape).Any());
                    string[] childRel = [.. relParents, file.Name];
                    string expandKey = MakeExpandKey(parallel: false, tape, childRel);
                    bool expanded = file.IsFolder && ShouldExpand(expandKey, hasKids);
                    bool hasExpander = file.IsFolder && hasKids;

                    bool hasDiff = tape
                        ? (FindSourceByKey(file.SourceKey) is { } sm && DetectSourceChanges(sm, file).Any())
                        : status.Any(s => s.IsDiffTag);
                    bool canMerge = !expanded && !hasDiff && change == PreviewChange.None;
                    string bucket = tape ? "tape" : (FindTapeMatches(file).Any() ? "backed" : "unbacked");
                    prepared.Add(new(file, change, dependencies, status, hasKids, expandKey, expanded, hasExpander, canMerge, bucket));
                }

                string groupPrefix = MakeExpandKey(parallel: false, tape, relParents);
                var slots = CollapseSimilarRuns(prepared, item => (item.File.IsFolder, item.File.Name, item.CanMerge, item.Bucket), groupPrefix);

                for (int i = 0; i < slots.Count; i++)
                {
                    bool hasMore = i + 1 < slots.Count;
                    var slot = slots[i];
                    if (slot.IsEllipsis)
                    {
                        string tip = string.Join("\n", slot.HiddenNames.Take(10));
                        if (slot.HiddenNames.Length > 10) tip += "\n" + F("… {0} more", slot.HiddenNames.Length - 10);
                        var ellipsisFile = new PreviewFile("……") { SourceKey = tip };
                        var guides = BuildTreeGuides(level, ancestorMore, hasMore, false, false, ancestorColors, default, isContinuationOnly: true);
                        rows.Add(new PreviewFileRow(ellipsisFile, tip,
                            EllipsisStatusElement(slot.GroupKey, slot.HiddenCount, slot.HiddenNames), PreviewChange.None, null,
                            mutedBrush, mutedBrush, guides, isTape: tape, isMergedGroup: true, hiddenNames: slot.HiddenNames,
                            sizeOverride: "", indentLevel: level, expandKey: slot.GroupKey, relativeParents: relParents, showAllTags: IsShowAllTags));
                        continue;
                    }

                    var item = slot.Item!;
                    var file = item.File;
                    string[] childRel = [.. relParents, file.Name];
                    Color folderColor = FolderDisplayColor(file, level, file.IsFolder, tape);
                    var rowGuides = BuildTreeGuides(level, ancestorMore, hasMore, item.Expanded && item.HasKids, item.HasExpander,
                        ancestorColors, folderColor);

                    rows.Add(new PreviewFileRow(file, StatusDescription(item.Status, item.Dependencies),
                        StatusElement(item.Status, file, relParents, item.ExpandKey, tape), item.Change, tape ? _live ? CreateLiveTapeStrip(file) : CreateTapeStrip(file) : null,
                        new SolidColorBrush(folderColor),
                        NameForegroundBrush(tape ? TapeNameTone(file) : SourceNameTone(file)),
                        rowGuides, isTape: tape, indentLevel: level, hasChildren: item.HasKids, isExpanded: item.Expanded,
                        expandKey: item.ExpandKey, relativeParents: relParents, showAllTags: IsShowAllTags));

                    if (item.Expanded)
                        Walk(file, level + 1, childRel, [.. ancestorMore, hasMore], [.. ancestorColors, folderColor]);
                }
            }

            Walk(rootParent, 0, [], [], []);
        }

        ApplyRowDiff(list, collection, rows, selection);
    }

    private void ConfigureFileRowContainer(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue)
        {
            args.ItemContainer.Opacity = 1;
            args.ItemContainer.IsEnabled = true;
            args.ItemContainer.IsHitTestVisible = true;
            return;
        }
        bool spacer = args.Item is PreviewFileRow { IsPlaceholder: true };
        bool hideContainer = args.Item is PreviewFileRow { IsPlaceholder: true, TreeGuides: null };
        args.ItemContainer.Opacity = hideContainer ? 0 : 1;
        args.ItemContainer.IsEnabled = !spacer;
        args.ItemContainer.IsHitTestVisible = !spacer;
    }

    private ListView? _detailsList;
    private void FileSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_refreshingRows || ItemDetails is null) return;
        _detailsList = (ListView)sender;
        RefreshItemDetails();
    }

    private void RefreshItemDetails()
    {
        ItemDetails.Visibility = Visibility.Collapsed;
        ItemDetails.Content = null;
        var rows = _detailsList?.SelectedItems.OfType<PreviewFileRow>().ToArray() ?? [];
        if (rows.Length == 0) return;
        var fields = new StackPanel { Spacing = 5 };
        if (rows.Length == 1)
        {
            var row = rows[0];
            if (row.IsMergedGroup)
            {
                fields.Children.Add(Heading(F("{0} similar items collapsed", row.HiddenNames.Length), 15));
                foreach (var hiddenName in row.HiddenNames.Take(12))
                    fields.Children.Add(PathLine("• " + hiddenName));
                if (row.HiddenNames.Length > 12)
                    fields.Children.Add(Muted(F("… {0} more", row.HiddenNames.Length - 12)));
            }
            else
            {
                fields.Children.Add(Heading(row.Name, 15));
                fields.Children.Add(Muted(row.Status));
                if (!row.IsPlaceholder && _detailsList == SourceFiles)
                {
                    var changes = _live ? [] : GetSourceChangesForDetails(row.File);
                    if (changes.Length > 0)
                    {
                        fields.Children.Add(Muted(L("Detected source changes")));
                        foreach (var change in changes)
                            fields.Children.Add(PathLine("• " + change));
                    }
                }
                if (!row.IsPlaceholder && row.Change != PreviewChange.None)
                    fields.Children.Add(Muted(L(row.Change == PreviewChange.Added ? "Planned addition" : "Planned update")));
                if (!row.IsPlaceholder && _detailsList == TapeFiles && row.File.Package is { } package)
                {
                    fields.Children.Add(Muted(L("TAR package")));
                    fields.Children.Add(PathLine(package));
                }
            }
        }
        else fields.Children.Add(Heading(F("{0} items selected", rows.Length), 15));

        var card = Card(fields);
        card.Padding = new Thickness(10);
        ItemDetails.Content = card;
        ItemDetails.Visibility = Visibility.Visible;
    }

    private async void GoSourceUp(object sender, RoutedEventArgs args)
    {
        if (_live && _sourcePath.Count == 1 && Path.GetDirectoryName(_sourcePath[0].SourceKey) is { } parent)
        {
            try { ChangeLiveSource(parent); }
            catch (Exception error) { await ShowLiveErrorAsync(error.Message); }
            return;
        }
        GoUp(_sourcePath, fromTape: false);
    }
    private void GoTapeUp(object sender, RoutedEventArgs args) => GoUp(_tapePath, fromTape: true);
    private void GoUp(List<PreviewFile> location, bool fromTape)
    {
        if (location.Count <= 1) return;
        location.RemoveAt(location.Count - 1);
        if (IsParallelView)
        {
            if (fromTape) SyncSourceToTapePath();
            else if (_sourcePath.Count >= 2) SyncTapeToSourcePath();
        }
        RefreshFileLists();
    }

    private void SelectSourceEntry(PreviewFile file, string[] relativeParents)
    {
        var match = SourceFiles.Items.OfType<PreviewFileRow>().FirstOrDefault(row =>
            !row.IsPlaceholder && ReferenceEquals(row.File, file) && row.RelativeParents.SequenceEqual(relativeParents));
        if (match is null) return;
        SourceFiles.SelectedItem = match;
        SourceFiles.ScrollIntoView(match);
        _detailsList = SourceFiles;
        RefreshItemDetails();
    }

    private void OpenSourceFolder(object sender, DoubleTappedRoutedEventArgs args) => OpenFolder(args, _sourcePath, fromTape: false);
    private void OpenTapeFolder(object sender, DoubleTappedRoutedEventArgs args) => OpenFolder(args, _tapePath, fromTape: true);
    private void OpenFolder(DoubleTappedRoutedEventArgs args, List<PreviewFile> location, bool fromTape)
    {
        var element = args.OriginalSource as DependencyObject;
        while (element is not null and not ListViewItem) element = VisualTreeHelper.GetParent(element);
        if (element is not ListViewItem { Content: PreviewFileRow { IsPlaceholder: false } row }) return;
        if (row.IsMergedGroup)
        {
            ExpandMergedGroup(row.ExpandKey);
            return;
        }
        if (!row.File.IsFolder) return;
        foreach (var parentName in row.RelativeParents)
        {
            var next = VisibleChildren(location[^1], fromTape).FirstOrDefault(entry => entry.IsFolder && entry.Name == parentName);
            if (next is not null) location.Add(next);
        }
        location.Add(row.File);
        if (IsParallelView)
        {
            if (fromTape) SyncSourceToTapePath();
            else if (_sourcePath.Count >= 2) SyncTapeToSourcePath();
        }
        RefreshFileLists();
    }

    private bool CanStage(bool backup) => _live ? CanStageLive(backup) : HasActiveLtfsCartridge && !DriveBusy && _visibleIndex == _currentIndex &&
        (backup
            ? ActiveCartridge?.WriteProtected != true && _tapePath[^1].PendingChange == PreviewChange.None && !_tapePath[^1].IsVirtualMissing
            : _sourcePath[^1].PendingChange == PreviewChange.None && !_sourcePath[^1].IsVirtualMissing) &&
        _state is not (RunState.Running or RunState.Paused);

    private (PreviewFile? DestParent, string DestParentsPath, PreviewFile[] DestAncestors)? ResolveDropDestination(
        bool backup, PreviewFileRow row, PreviewFileRow? targetRow)
    {
        var to = backup ? _tapePath : _sourcePath;
        char toSeparator = backup ? '/' : '\\';
        PreviewFile destParent;
        string destParentsPath = Location(to, toSeparator);
        List<PreviewFile> ancestors = [.. to];

        if (targetRow is not null)
        {
            var cursor = to[^1];
            foreach (var seg in targetRow.RelativeParents)
            {
                destParentsPath += toSeparator + seg;
                if (VisibleChildren(cursor, backup).FirstOrDefault(entry => entry.IsFolder && entry.Name == seg) is { } next)
                {
                    ancestors.Add(next);
                    cursor = next;
                }
            }
            destParentsPath += toSeparator + targetRow.File.Name;
            destParent = targetRow.File;
            ancestors.Add(destParent);
        }
        else
        {
            destParent = to[^1];
            foreach (var seg in row.RelativeParents)
            {
                var matching = VisibleChildren(destParent, backup).FirstOrDefault(entry => entry.IsFolder && entry.Name == seg);
                if (matching is null || matching.PendingChange != PreviewChange.None)
                {
                    destParent = to[^1];
                    destParentsPath = Location(to, toSeparator);
                    ancestors = [.. to];
                    break;
                }
                destParent = matching;
                destParentsPath += toSeparator + seg;
                ancestors.Add(matching);
            }
        }

        return destParent.Children is null ? null : (destParent, destParentsPath, [.. ancestors]);
    }

    private string? FindExistingCopyPath(PreviewFile parent, bool tape, string sourceKey, string parentPath, char separator)
    {
        foreach (var child in VisibleChildren(parent, tape))
        {
            string childPath = parentPath + separator + child.Name;
            if (child.SourceKey == sourceKey) return childPath;
            if (child.IsFolder && FindExistingCopyPath(child, tape, sourceKey, childPath, separator) is { } nested)
                return nested;
        }
        return null;
    }

    private string? CheckDuplicateWarning(bool backup, PreviewFile file, PreviewFile destParent,
        string destParentsPath, PreviewFile[] destAncestors, PreviewFile? previous, bool liveHint = false)
    {
        char sep = backup ? '/' : '\\';
        string destination = destParentsPath + sep + file.Name;
        int rootCount = backup ? 2 : 1;

        if (file.IsFolder && (
            (file.SourceKey is not null && destAncestors.Any(anc => anc.SourceKey == file.SourceKey)) ||
            destAncestors.Skip(rootCount).Any(anc => string.Equals(anc.Name, file.Name, StringComparison.OrdinalIgnoreCase)) ||
            string.Equals(destParent.Name, file.Name, StringComparison.OrdinalIgnoreCase)))
        {
            return liveHint
                ? F("⚠ Duplicate: placing \"{0}\" inside \"{1}\" nests a duplicate folder", file.Name, destParent.Name)
                : F("Placing \"{0}\" inside \"{1}\" creates a nested duplicate ({2}).",
                    file.Name, destParent.Name, destination);
        }

        if (previous is null && file.SourceKey is not null)
        {
            var to = backup ? _tapePath : _sourcePath;
            PreviewFile? searchRoot = backup ? to.ElementAtOrDefault(1) : _sourceDriveRoot;
            string rootPrefix = backup
                ? (to.Count >= 2 ? $"{to[0].Name}/{to[1].Name}" : to[0].Name)
                : _sourceDriveRoot.Name;
            if (searchRoot is not null && FindExistingCopyPath(searchRoot, backup, file.SourceKey, rootPrefix, sep) is { } existingPath &&
                !string.Equals(existingPath, destination, StringComparison.Ordinal))
            {
                return liveHint
                    ? F("⚠ Duplicate: \"{0}\" already exists at {1}", file.Name, existingPath)
                    : F("\"{0}\" already exists at {1}; copying here adds a duplicate.",
                        file.Name, existingPath);
            }
        }

        return null;
    }

    private string? PreviewDuplicateHint(bool backup, IReadOnlyList<PreviewFileRow> rows, PreviewFileRow? targetRow)
    {
        if (_live) return null;
        foreach (var row in rows)
        {
            if (ResolveDropDestination(backup, row, targetRow) is not { } resolved || resolved.DestParent is null) continue;
            var previous = resolved.DestParent.Children!.Find(child => child.Name == row.File.Name);
            if (previous is not null && previous.IsFolder != row.File.IsFolder) continue;
            if (CheckDuplicateWarning(backup, row.File, resolved.DestParent, resolved.DestParentsPath,
                    resolved.DestAncestors, previous, liveHint: true) is { } warning)
                return warning;
        }
        return null;
    }

    private void Stage(bool backup, IReadOnlyList<PreviewFileRow> rows, PreviewFileRow? targetRow)
    {
        if (!CanStage(backup)) return;
        if (_live) { StageLive(backup, rows, targetRow); return; }
        var from = backup ? _sourcePath : _tapePath;
        char fromSeparator = backup ? '\\' : '/';
        char toSeparator = backup ? '/' : '\\';

        var snapshot = CapturePlanSnapshot();
        bool added = false;
        bool hasNewWarning = false;
        foreach (var row in rows)
        {
            var file = row.File;
            string sourcePath = Location(from, fromSeparator);
            if (row.RelativeParents.Length > 0)
                sourcePath += fromSeparator + string.Join(fromSeparator, row.RelativeParents);
            sourcePath += fromSeparator + file.Name;

            if (ResolveDropDestination(backup, row, targetRow) is not { } resolved || resolved.DestParent is null) continue;
            var (destParent, destParentsPath, destAncestors) = resolved;

            var previous = destParent.Children!.Find(child => child.Name == file.Name);
            if (previous is not null && previous.IsFolder != file.IsFolder) continue;
            var destination = destParentsPath + toSeparator + file.Name;
            if (_operations.Any(item => !item.Done && item.Backup == backup && item.Destination == destination)) continue;
            var duplicateWarning = CheckDuplicateWarning(backup, file, destParent, destParentsPath, destAncestors, previous);
            var package = backup ? $"data/backup-{_nextPackage:D4}.tar" : null;
            if (PreviewCopy(file, previous, package) is not { } result) continue;
            if (backup) _nextPackage++;
            _operations.Add(new(backup, sourcePath, destination, file, destParent, result, duplicateWarning));
            if (duplicateWarning is not null) hasNewWarning = true;
            added = true;
        }
        if (!added) return;
        _undoStack.Push(snapshot);
        _redoStack.Clear();
        if (hasNewWarning) _duplicateDismissed = false;
        _state = RunState.Ready;
        RefreshFileLists();
        RefreshPlan();
    }

    private bool CanEditPlan => (!_live || (_liveRun is null && !_liveMaintenance)) && !DriveBusy && _state is not (RunState.Running or RunState.Paused);
    private bool CanUndo => CanEditPlan && _undoStack.Count > 0;
    private bool CanRedo => CanEditPlan && _redoStack.Count > 0;

    private PlanSnapshot CapturePlanSnapshot() => new([.. _operations], _nextPackage, _state);

    private void RestorePlanSnapshot(PlanSnapshot snapshot)
    {
        _operations.Clear();
        _operations.AddRange(snapshot.Operations);
        _nextPackage = snapshot.NextPackage;
        _state = snapshot.State;
        _duplicateDismissed = false;
        RefreshFileLists();
        RefreshPlan();
    }

    private void ClearUndoHistory()
    {
        _undoStack.Clear();
        _redoStack.Clear();
        _duplicateDismissed = false;
    }

    private void UndoClick(object sender, RoutedEventArgs args) => UndoAction();
    private void RedoClick(object sender, RoutedEventArgs args) => RedoAction();

    private void UndoAction()
    {
        if (!CanUndo) return;
        _redoStack.Push(CapturePlanSnapshot());
        RestorePlanSnapshot(_undoStack.Pop());
    }

    private void RedoAction()
    {
        if (!CanRedo) return;
        _undoStack.Push(CapturePlanSnapshot());
        RestorePlanSnapshot(_redoStack.Pop());
    }

    private bool TryHandlePlanShortcut(VirtualKey key, bool ctrlDown, bool shiftDown)
    {
        if (FilesPage.Visibility != Visibility.Visible || !CanEditPlan || !ctrlDown) return false;
        if (key == VirtualKey.Z && !shiftDown)
        {
            if (!CanUndo) return false;
            UndoAction();
            return true;
        }
        if (key == VirtualKey.Y || (key == VirtualKey.Z && shiftDown))
        {
            if (!CanRedo) return false;
            RedoAction();
            return true;
        }
        return false;
    }

    private void HandlePlanShortcuts(object sender, KeyRoutedEventArgs args)
    {
        bool ctrl = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0;
        bool shift = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) != 0;
        if (TryHandlePlanShortcut(args.Key, ctrl, shift)) args.Handled = true;
    }

    private void DismissDuplicateNotice(InfoBar sender, object args)
    {
        _duplicateDismissed = true;
        DuplicateNotice.Visibility = Visibility.Collapsed;
    }

    private void ToggleDetails(object sender, RoutedEventArgs args)
    {
        bool visible = DetailsToggle.IsChecked == true;
        DetailsPane.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        DetailsColumn.Width = new GridLength(visible ? 342 : 0);
    }

    private void RefreshPlan()
    {
        int waiting = _operations.Count(operation => !operation.Done);
        PlanSummary.Text = F("{0} pending · {1} complete", waiting, _operations.Count - waiting);
        RunSummary.Text = L(_state switch
        {
            RunState.Running => "Simulating operations…",
            RunState.Paused => "Simulation paused",
            RunState.Stopped => "Simulation stopped",
            RunState.Complete => "Simulation complete",
            _ => "Ready to preview"
        });
        ExecuteText.Text = L(_state == RunState.Paused ? "Resume" : "Execute");
        ExecuteButton.IsEnabled = HasActiveLtfsCartridge && !DriveBusy && waiting > 0 && _state != RunState.Running &&
            PlannedTapeEnd <= CurrentTapeCapacity &&
            (ActiveCartridge?.WriteProtected != true || !_operations.Any(operation => !operation.Done && operation.Backup));
        PauseButton.IsEnabled = _state == RunState.Running;
        StopButton.IsEnabled = _state is RunState.Running or RunState.Paused;
        UndoButton.IsEnabled = CanUndo;
        RedoButton.IsEnabled = CanRedo;
        var activeWarnings = _operations.Where(op => !op.Done && op.DuplicateWarning is not null).ToArray();
        if (activeWarnings.Length > 0 && !_duplicateDismissed)
        {
            DuplicateNotice.Message = activeWarnings[^1].DuplicateWarning;
            DuplicateNotice.Visibility = Visibility.Visible;
            DuplicateNotice.IsOpen = true;
        }
        else
        {
            DuplicateNotice.IsOpen = false;
            DuplicateNotice.Visibility = Visibility.Collapsed;
        }
        ClearCompletedButton.IsEnabled = _operations.Any(operation => operation.Done);
        RenderOperations(PlanCards, "Pending operations", _operations.Where(operation => !operation.Done).OrderBy(operation => operation.Backup));
        RenderOperations(CompletedCards, "Completed operations", _operations.Where(operation => operation.Done));
        if (_live) RefreshLivePlan(waiting);
        else
        {
            RefreshTapeSchedule();
            RefreshCapacity();
        }
    }

    private void RenderOperations(StackPanel target, string label, IEnumerable<PreviewOperation> operations)
    {
        target.Children.Clear();
        var entries = operations.ToArray();
        target.Visibility = target == CompletedCards && entries.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (target.Visibility == Visibility.Collapsed) return;
        if (target == CompletedCards) target.Children.Add(DetailsDivider());
        target.Children.Add(Heading(L(label), 13));
        if (entries.Length == 0)
        {
            target.Children.Add(Muted(L(_live ? "Drag items between the lists to queue a backup or restore." : "Drag items between the lists to preview a copy.")));
            return;
        }
        var group = new StackPanel { Spacing = 6 };
        for (int index = 0; index < entries.Length; index++)
        {
            if (index > 0) group.Children.Add(DetailsDivider());
            group.Children.Add(OperationRow(entries[index]));
        }
        var card = Card(group);
        card.Padding = new Thickness(8);
        target.Children.Add(card);
    }

    private StackPanel OperationRow(PreviewOperation operation)
    {
        var content = new StackPanel { Spacing = 3 };
        var title = new Grid { ColumnSpacing = 6 };
        title.ColumnDefinitions.Add(new());
        title.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        title.Children.Add(Heading(L(operation.Job?.Request.Kind == Core.JobKind.TapeVerify ? "Verify batch" :
            operation.Backup ? "Backup to tape" : "Restore to disk"), 12));
        if (!operation.Done)
        {
            var remove = new Button { Content = L("Remove"), FontSize = 11, Padding = new Thickness(5, 1, 5, 1),
                IsEnabled = CanEditPlan };
            remove.Click += (_, _) =>
            {
                _undoStack.Push(CapturePlanSnapshot());
                _redoStack.Clear();
                _operations.Remove(operation);
                RefreshFileLists();
                RefreshPlan();
            };
            Grid.SetColumn(remove, 1);
            title.Children.Add(remove);
        }
        content.Children.Add(title);
        if (!operation.Done && operation.DuplicateWarning is { } duplicateWarning)
        {
            content.Children.Add(new TextBlock
            {
                Text = "⚠ " + duplicateWarning,
                FontSize = 11,
                Foreground = NameForegroundBrush(NameTone.Diff),
                TextWrapping = TextWrapping.Wrap
            });
        }
        var paths = new Grid { ColumnSpacing = 6 };
        paths.ColumnDefinitions.Add(new());
        paths.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        paths.ColumnDefinitions.Add(new());
        paths.Children.Add(OperationPath(operation.Backup ? operation.Source : operation.Destination));
        var arrow = new TextBlock { Text = operation.Backup ? "→" : "←", FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(arrow, 1);
        paths.Children.Add(arrow);
        var tapePath = OperationPath(operation.Backup ? operation.Destination : operation.Source);
        Grid.SetColumn(tapePath, 2);
        paths.Children.Add(tapePath);
        content.Children.Add(paths);
        return content;
    }

    private static TextBlock OperationPath(string path) => new()
    {
        Text = path, FontSize = 11, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
    };

    private void ClearCompleted(object sender, RoutedEventArgs args)
    {
        if (!_operations.Any(operation => operation.Done)) return;
        _undoStack.Push(CapturePlanSnapshot());
        _redoStack.Clear();
        _operations.RemoveAll(operation => operation.Done);
        RefreshPlan();
    }

    private void Execute(object sender, RoutedEventArgs args)
    {
        if (_live) { ExecuteLive(); return; }
        ClearUndoHistory();
        _state = RunState.Running;
        _clock.Start();
        RefreshDrive();
        RefreshPlan();
        AddLog("Simulating operations…", "preview execute", "", "Running");
    }

    private void Pause(object sender, RoutedEventArgs args) => EndRun(RunState.Paused, "pause", "Simulation paused");
    private void Stop(object sender, RoutedEventArgs args)
    {
        if (_live) { _liveRun?.Cancel(); return; }
        EndRun(RunState.Stopped, "stop", "Simulation stopped");
    }
    private void EndRun(RunState state, string command, string status)
    {
        _state = state;
        _clock.Stop();
        RefreshDrive();
        RefreshPlan();
        AddLog(status, "preview " + command, "", status);
    }

    private void Advance()
    {
        if (_operations.Where(operation => !operation.Done).OrderBy(operation => operation.Backup).FirstOrDefault() is { } operation)
        {
            if (operation.Backup)
            {
                CommitTapeAllocation(operation.Result);
                if (ActiveCartridge is { } cartridge) cartridge.GenerationNumber++;
            }
            ApplyCopy(operation.Parent.Children!, operation.Result);
            operation.Done = true;
            RefreshFileLists();
            if (operation.Backup) RefreshDrive();
            AddLog(operation.Backup ? "Backup to tape" : "Restore to disk", "preview map",
                operation.Source + "\r\n→ " + operation.Destination, "Complete");
        }
        if (_operations.All(operation => operation.Done)) EndRun(RunState.Complete, "finish", "Simulation complete");
        else RefreshPlan();
    }

    private static void ApplyCopy(List<PreviewFile> destination, PreviewFile copy)
    {
        copy.PendingChange = PreviewChange.None;
        int index = destination.FindIndex(entry => entry.Name == copy.Name);
        if (index < 0)
        {
            ClearPendingTree(copy);
            destination.Add(copy);
        }
        else if (destination[index].Children is { } children && copy.Children is { } incoming)
        {
            var existing = destination[index];
            if (ReferenceEquals(existing, copy)) return;
            foreach (var child in incoming) ApplyCopy(children, child);
            existing.Size = copy.Size;
            existing.SourceKey = copy.SourceKey;
            existing.Revision = copy.Revision;
            existing.Package = copy.Package;
            existing.HasIncremental = copy.HasIncremental;
            existing.TapeSpans = copy.TapeSpans;
        }
        else destination[index] = copy;
    }

    private static void ClearPendingTree(PreviewFile file)
    {
        file.PendingChange = PreviewChange.None;
        if (file.Children is not null)
            foreach (var child in file.Children) ClearPendingTree(child);
    }

    private TextBlock Muted(string text) => new() { Text = text, Style = (Style)Root.Resources["Muted"] };

    private static TextBlock PathLine(string text) => new()
    {
        Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
    };

    private static TextBlock Heading(string text, double size = 19) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, FontSize = size,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
    };

    private Border Card(UIElement child) => new() { Child = child, Style = (Style)Root.Resources["Card"] };
}
