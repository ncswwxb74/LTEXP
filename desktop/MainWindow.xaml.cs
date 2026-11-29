using LTEXP.Desktop.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace LTEXP.Desktop;

public sealed partial class MainWindow : Window
{
    private readonly IndexLibrary _library = IndexLibrary.ForCurrentUser();
    private readonly Dictionary<string, ComboBoxItem> _knownIndexes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ArchiveRunner _runner = new(AppContext.BaseDirectory);
    private readonly List<Job> _jobs = [];
    private readonly DispatcherTimer _logTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private readonly TextBox _volumeUuid = Field("Tape volume UUID");
    private readonly TextBox _batch = Field("Batch GUID (optional)");
    private readonly TextBox _ranges = Field("Tape range document");
    private readonly TextBox _restoreHistory = Field("History directory (optional)");
    private readonly TextBox _source = Field("Source directory");
    private readonly TextBox _history = Field("History directory");
    private readonly TextBox _volumes = Field("Volume directories (one per line)", true);
    private readonly TextBox _manifest = Field("Manifest file");
    private readonly TextBox _destination = Field("Destination directory");
    private readonly TextBox _selection = Field("Restore-relative paths (one per line)", true);
    private readonly TextBox _device = Field("Tape device");
    private readonly TextBox _tapePath = Field("LTFS file path");
    private readonly TextBox _output = Field("Output file");
    private readonly ComboBox _mode = Options("Backup mode", "full", "incremental", "differential");
    private readonly ComboBox _layout = Options("Tape layout", "tar", "loose");
    private readonly CheckBox _strict = new() { Content = "Strict source comparison" };
    private readonly List<IndexEntry> _folderTrail = [];
    private TapeIndex? _index;
    private Job? _active;
    private bool _closing;
    private bool _loaded;
    private bool _importing;

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1120, 760));
        AppWindow.Closing += (_, e) =>
        {
            if (_active is null && !_explorerActive) return;
            e.Cancel = true;
            _closing = true;
            if (_active is { } active) RequestCancellation(active);
            CancelExplorerCopy(null, null);
        };
        Shell.Loaded += LoadLibrary;
        _destination.TextChanged += (_, _) => TargetLabel.Text = string.IsNullOrWhiteSpace(_destination.Text)
            ? "Restore target · Drop an empty folder here" : $"Restore target · {_destination.Text}";
        Closed += (_, _) => { _logTimer.Stop(); _searchTimer.Stop(); };
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); RenderFolder(); };
        _logTimer.Tick += (_, _) => { if (_active is { } job && job.Drain()) UpdateOutput(job); };
        JobType.ItemsSource = new[] { "Preview backup plan", "Back up to directories", "Restore from directories", "Read tape info", "Read file from tape", "Restore ranges from tape", "Back up to tape", "Recover a tape manifest", "Verify directory media", "Verify physical tape", "Import completed batches from tape" };
        _device.Text = "TAPE0";
        JobType.SelectedIndex = 0;
    }

    private async void LoadLibrary(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            var saved = await Task.Run(() => _library.Files().ToArray());
            int failures = 0;
            foreach (var path in saved)
            {
                try { AddIndex(path, await Task.Run(() => IndexLibrary.ReadFile(path))); }
                catch (Exception error) when (IsIndexError(error)) { failures++; }
            }
            if (Indexes.SelectedItem is null && Indexes.Items.Count > 0) Indexes.SelectedIndex = Indexes.Items.Count - 1;
            if (failures > 0) Notice(IndexNotice, $"Could not read {failures} saved index snapshot(s).", InfoBarSeverity.Warning);
        }
        catch (Exception error) when (IsIndexError(error)) { Notice(IndexNotice, error.Message); }
    }

    private async void ImportIndexes(object sender, RoutedEventArgs e)
    {
        if (_importing) return;
        _importing = true;
        if (sender is Button button) button.IsEnabled = false;
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".xml");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var files = await picker.PickMultipleFilesAsync();
            if (files.Count == 0) return;
            IndexNotice.IsOpen = false;
            var errors = new List<string>();
            foreach (var file in files)
            {
                try
                {
                    var imported = await Task.Run(() => _library.Import(file.Path));
                    Indexes.SelectedItem = AddIndex(imported.Path, imported.Index);
                }
                catch (Exception error) when (IsIndexError(error)) { errors.Add($"{file.Name}: {error.Message}"); }
            }
            if (errors.Count > 0) Notice(IndexNotice, string.Join(Environment.NewLine, errors));
        }
        catch (Exception error) { Notice(IndexNotice, error.Message); }
        finally
        {
            _importing = false;
            if (sender is Button enabledButton) enabledButton.IsEnabled = true;
        }
    }

    private static bool IsIndexError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException;

    private ComboBoxItem AddIndex(string path, TapeIndex index)
    {
        if (_knownIndexes.TryGetValue(path, out var existing)) return existing;
        var item = new ComboBoxItem { Content = $"{index.Label} · {index.Volume}", Tag = index };
        _knownIndexes.Add(path, item);
        Indexes.Items.Add(item);
        return item;
    }

    private void IndexChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = (Indexes.SelectedItem as ComboBoxItem)?.Tag;
        _catalogEvidence = null;
        _manifestBrowser = selected as ManifestBrowser;
        _index = _manifestBrowser?.Index ?? selected as TapeIndex;
        _folderTrail.Clear();
        if (_index is { } index) _folderTrail.Add(index.Root);
        Search.Text = "";
        IndexMeta.Text = _index is { } current ? $"{current.Name}  ·  Generation {current.Generation}  ·  {current.Entries.Count:N0} indexed items  ·  Volume {current.Volume}"
            : "Import a saved LTFS XML snapshot to browse it offline.";
        RenderFolder();
        if (_manifestBrowser is { } browser) UpdateCatalogSummary(browser);
        _ = RefreshCatalogEvidence();
    }

    private void SearchChanged(object sender, TextChangedEventArgs e) { _searchTimer.Stop(); _searchTimer.Start(); }

    private void RenderFolder()
    {
        _searchTimer.Stop();
        if (_index is null) return;
        var query = Search.Text.Trim();
        var folder = _folderTrail[^1];
        UpButton.IsEnabled = _folderTrail.Count > 1 || query.Length != 0;
        CurrentPath.Text = query.Length == 0 ? folder.TapePath : "Search results";
        Entries.ItemsSource = query.Length == 0 ? folder.Children : _index.Entries.Where(
            entry => entry.TapePath.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        RefreshSelection();
    }

    private void GoUp(object sender, RoutedEventArgs e)
    {
        if (Search.Text.Length > 0) Search.Text = "";
        else if (_folderTrail.Count > 1) _folderTrail.RemoveAt(_folderTrail.Count - 1);
        RenderFolder();
    }

    private void OpenFolder(object sender, DoubleTappedRoutedEventArgs e) => OpenEntry(e.OriginalSource as DependencyObject);

    private void EntryKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && OpenEntry(e.OriginalSource as DependencyObject)) e.Handled = true;
    }

    private bool OpenEntry(DependencyObject? source)
    {
        while (source is not null and not ListViewItem)
            source = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(source);
        if (source is not ListViewItem { Content: IndexEntry { IsFolder: true } entry }) return false;
        _folderTrail.Clear();
        var current = _index!.Root;
        _folderTrail.Add(current);
        foreach (var name in entry.TapePath[1..].Split('/'))
        {
            current = current.Children.First(child => child.Name == name);
            _folderTrail.Add(current);
        }
        Search.Text = "";
        RenderFolder();
        return true;
    }

    private void EntrySelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshSelection();

    private void RefreshSelection()
    {
        var count = Entries.SelectedItems.Count;
        RestoreSelection.IsEnabled = count > 0;
        UpdateDragAvailability(count);
        TapeReadSelection.IsEnabled = _manifestBrowser is null && count == 1 && Entries.SelectedItems[0] is IndexEntry { IsFolder: false };
        IndexSummary.Text = count > 0 ? $"{count:N0} selected" : Entries.Items.Count == 0 ? "No entries to show" : $"{Entries.Items.Count:N0} items";
        if (count == 1 && Entries.SelectedItems[0] is IndexEntry { Modified.Length: > 0 } entry)
            IndexSummary.Text += $"  ·  Modified {entry.Modified}";
        if (_catalogEvidence is { BackedUp: true } evidence && count == 1 && Entries.SelectedItems[0] is IndexEntry { IsFolder: false, Size: not null } file)
            IndexSummary.Text += evidence.VerifiedPaths.Contains(file.TapePath[1..]) ? "  ·  已回读校验 (Readback verified)" : "  ·  已备份 (Backed up)";
    }

    private void UseRestore(object sender, RoutedEventArgs e)
    {
        if (_manifestBrowser is { } manifest && !string.Equals(_manifest.Text, manifest.Path, StringComparison.OrdinalIgnoreCase))
        {
            _manifest.Text = manifest.Path;
            _selection.Text = "";
        }
        _selection.Text = string.Join(Environment.NewLine, SelectionLines(_selection).Concat(
            Entries.SelectedItems.OfType<IndexEntry>().Select(entry => entry.TapePath[1..])).Distinct(StringComparer.Ordinal));
        JobType.SelectedIndex = (int)(_useTapeForManifest ? JobKind.TapeRecover : JobKind.Restore);
        Tabs.SelectedItem = JobsTab;
    }

    private void UseTapeRead(object sender, RoutedEventArgs e)
    {
        if (Entries.SelectedItems.FirstOrDefault() is not IndexEntry { IsFolder: false } file) return;
        _tapePath.Text = file.TapePath;
        JobType.SelectedIndex = (int)JobKind.TapeRead;
        Tabs.SelectedItem = JobsTab;
    }
}
