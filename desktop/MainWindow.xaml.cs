using Microsoft.UI.Windowing;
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
    private readonly CheckBox _strict = new() { Content = L("Strict source comparison") };
    private TapeIndex? _index;
    private Job? _active;
    private bool _closing;
    private bool _loaded;
    private bool _importing;

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        Pages.SelectedItem = FilesNav;
        RenderFolder();
        AppWindow.Closing += (_, e) =>
        {
            if (_active is null && !_explorerActive) return;
            e.Cancel = true;
            _closing = true;
            if (_active is { } active) RequestCancellation(active);
            CancelExplorerCopy(null, null);
        };
        Shell.Loaded += InitializeWindowBounds;
        Shell.Loaded += LoadLibrary;
        _destination.TextChanged += (_, _) => TargetLabel.Content = string.IsNullOrWhiteSpace(_destination.Text)
            ? L("ChooseTarget") : System.IO.Path.TrimEndingDirectorySeparator(_destination.Text);
        ToolTipService.SetToolTip(TargetLabel, L("Drop an empty folder here"));
        Closed += (_, _) => { _logTimer.Stop(); _searchTimer.Stop(); };
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); RenderFolder(); };
        _logTimer.Tick += (_, _) => { if (_active is { } job && job.Drain()) UpdateOutput(job); };
        JobType.ItemsSource = new[] { "Preview backup plan", "Back up to directories", "Restore from directories", "Read tape info", "Read file from tape", "Restore ranges from tape", "Back up to tape", "Recover a tape manifest", "Verify directory media", "Verify physical tape", "Import completed batches from tape" }.Select(L).ToArray();
        _device.Text = "TAPE0";
        JobType.SelectedIndex = 0;
    }

    private void InitializeWindowBounds(object sender, RoutedEventArgs args)
    {
        Shell.Loaded -= InitializeWindowBounds;
        if (AppWindow.Presenter is not OverlappedPresenter presenter || presenter.State != OverlappedPresenterState.Restored) return;
        double scale = Shell.XamlRoot.RasterizationScale;
        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
        var work = display.WorkArea;
        int width = Math.Min(work.Width, (int)Math.Round(1120 * scale));
        int height = Math.Min(work.Height, (int)Math.Round(760 * scale));
        presenter.PreferredMinimumWidth = Math.Min(width, (int)Math.Round(840 * scale));
        presenter.PreferredMinimumHeight = Math.Min(height, (int)Math.Round(480 * scale));
        var bounds = new Windows.Graphics.RectInt32(work.X + (work.Width - width) / 2,
            work.Y + (work.Height - height) / 2, width, height);
        AppWindow.MoveAndResize(bounds, display);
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
            if (failures > 0) Notice(IndexNotice, F("Could not read {0} saved index snapshot(s).", failures), InfoBarSeverity.Warning);
        }
        catch (Exception error) when (IsIndexError(error)) { Notice(IndexNotice, error.Message); }
    }

    private async void ImportIndexes(object sender, RoutedEventArgs e)
    {
        if (_importing) return;
        _importing = true;
        if (sender is Control button) button.IsEnabled = false;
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
            if (sender is Control enabledButton) enabledButton.IsEnabled = true;
        }
    }

    private static bool IsIndexError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException;

    private ComboBoxItem AddIndex(string path, TapeIndex index)
    {
        if (_knownIndexes.TryGetValue(path, out var existing)) return existing;
        var item = new ComboBoxItem { Content = F("{0} · Gen {1}", index.Name, index.Generation), Tag = index };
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
        ResetFolderNavigation();
        IndexMeta.Text = _index is { } current ? F("{0} · Generation {1} · {2:N0} items · Volume {3}", current.Name, current.Generation, current.Entries.Count, current.Volume)
            : "";
        if (_manifestBrowser is { } browser) UpdateCatalogSummary(browser);
        _ = RefreshCatalogEvidence();
    }

    private void EntrySelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshSelection();

    private void RefreshSelection()
    {
        var count = Entries.SelectedItems.Count;
        RestoreSelection.IsEnabled = count > 0;
        UpdateDragAvailability(count);
        TapeReadSelection.IsEnabled = _manifestBrowser is null && count == 1 && Entries.SelectedItems[0] is IndexEntry { IsFolder: false };
        IndexSummary.Text = count > 0 ? F("{0:N0} selected", count) : F("{0:N0} items", Entries.Items.Count);
        if (count == 1 && Entries.SelectedItems[0] is IndexEntry entry)
            IndexSummary.Text += "  ·  " + entry.TapePath;
        if (_catalogEvidence is { BackedUp: true } evidence && count == 1 && Entries.SelectedItems[0] is IndexEntry { IsFolder: false, Size: not null } file)
            IndexSummary.Text += "  ·  " + L(evidence.VerifiedPaths.Contains(file.TapePath[1..]) ? "Readback verified" : "Backed up");
    }

    private void UseRestore(object sender, RoutedEventArgs e)
    {
        var manifestPath = _manifestBrowser?.Path ?? "";
        if (!string.Equals(_manifest.Text, manifestPath, StringComparison.OrdinalIgnoreCase))
        {
            _manifest.Text = manifestPath;
            _selection.Text = "";
        }
        _selection.Text = string.Join(Environment.NewLine, SelectionLines(_selection).Concat(
            Entries.SelectedItems.OfType<IndexEntry>().Select(entry => entry.TapePath[1..])).Distinct(StringComparer.Ordinal));
        JobType.SelectedIndex = (int)(_useTapeForManifest ? JobKind.TapeRecover : JobKind.Restore);
        Pages.SelectedItem = JobsNav;
    }

    private void UseTapeRead(object sender, RoutedEventArgs e)
    {
        if (Entries.SelectedItems.FirstOrDefault() is not IndexEntry { IsFolder: false } file) return;
        _tapePath.Text = file.TapePath;
        JobType.SelectedIndex = (int)JobKind.TapeRead;
        Pages.SelectedItem = JobsNav;
    }
}
