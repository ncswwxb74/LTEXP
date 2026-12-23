using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using LTEXP.Archive.Planning;
using LTEXP.Desktop.Core;
using LTOG.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace LTEXP.Desktop;

public sealed partial class PrototypeWindow
{
    private readonly ArchiveRunner _liveRunner = new(AppContext.BaseDirectory);
    private readonly Dictionary<TapeIndex, ManifestBrowser> _liveCatalog = new();
    private readonly Dictionary<string, List<TapeMatch>> _liveMatches = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<PreviewFile, string> _liveManifestPaths = new(ReferenceEqualityComparer.Instance);
    private readonly CancellationTokenSource _liveLifetime = new();
    private CancellationTokenSource? _liveRun;
    private ComboBox _liveDevices = null!;
    private TextBlock _liveMedia = null!;
    private TextBox _liveHistory = null!;
    private ComboBox _liveMode = null!;
    private ComboBox _liveLayout = null!;
    private CheckBox _liveStrict = null!;
    private CheckBox _liveVerify = null!;
    private Guid? _liveVolume;
    private bool _liveMaintenance;
    private string? _liveHistoryPath;
    private string _liveRunStatus = "Ready";
    private bool _liveWindowClosed;
    private bool _liveClosing;

    private sealed record LiveJob(JobRequest Request, string History, string? VerifyBatch = null)
    {
        public PreviewFile[] ReadEntries { get; init; } = [];
        public bool AwaitingVolume { get; set; }
        public bool BackupCommitted { get; set; }
        public string? LastBackupVolume { get; set; }
        public HashSet<string>? UnverifiedVolumes { get; set; }
    }

    private string? LiveDevice => (_liveDevices.SelectedItem as TapeDrive)?.Device;

    private void InitializeLive()
    {
        PreviewBadge.Visibility = Visibility.Collapsed;
        CapacityTitle.Text = L("Indexed LTFS blocks");
        ParallelToggle.IsChecked = false;
        ParallelToggle.IsEnabled = false;
        SyncScrollToggle.IsChecked = false;
        SyncScrollToggle.IsEnabled = false;
        PauseButton.IsEnabled = false;
        SourceAddress.IsReadOnly = false;
        SourceAddress.KeyDown += LiveSourceAddressKeyDown;
        ToolTipService.SetToolTip(SourceAddress, L("Enter a local directory and press Enter."));
        AppWindow.Closing += (_, args) =>
        {
            if (_liveRun is null && !_liveMaintenance) return;
            args.Cancel = true;
            if (_liveFormatting) return; // A tape format cannot be safely interrupted by closing the window.
            _liveClosing = true;
            _liveLifetime.Cancel();
        };
        Closed += (_, _) => { _liveWindowClosed = true; _liveLifetime.Cancel(); };

        string initial = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Directory.Exists(initial)) initial = AppContext.BaseDirectory;
        SetLiveSource(initial);
        _currentIndex = new TapeIndex("", L("Backup catalog"), new PreviewFile(L("Backup catalog"), Children: [new(L("New backup"), Children: [])]));
        _tapeIndexes.Add(_currentIndex);
        ShowTapeIndex(_currentIndex);
        CreateFileTab(_activeFileTab);

        _liveHistory = SettingBox("Backup history folder", ReadLiveHistoryPreference());
        var settings = SettingsGroup("Archive settings");
        settings.Children.Add(_liveHistory);
        settings.Children.Add(LiveButton("Choose history folder…", async () =>
        {
            if (await PickLiveFolderAsync() is not { } path) return;
            SetLiveHistoryPreference(path);
            await RefreshLiveCatalogAsync();
        }));
        settings.Children.Add(_liveMode = SettingChoice("Backup mode", "Full backup", "Incremental backup", "Differential backup"));
        settings.Children.Add(_liveLayout = SettingChoice("Archive layout", "TAR packages", "Loose files"));
        settings.Children.Add(_liveStrict = Check("Compare source hashes"));
        settings.Children.Add(_liveVerify = Check("Verify after backup"));
        settings.Children.Add(Muted(L("Backups use the archive layout selected here. Drag files into the tape pane to queue a new batch.")));

        DrivesPage.Children.Clear();
        var driveContent = new StackPanel { Spacing = 10, Padding = new Thickness(24), MaxWidth = 900, HorizontalAlignment = HorizontalAlignment.Left };
        driveContent.Children.Add(Heading(L("Tape drives")));
        _liveDevices = new ComboBox { Header = L("Tape device"), MinWidth = 200 };
        _liveDevices.DisplayMemberPath = nameof(TapeDrive.Display);
        _liveDevices.SelectionChanged += (_, _) => { _liveVolume = null; SetLivePositionMap(null); UpdateLiveDriveStatus(); RefreshFileLists(); RefreshPlan(); };
        driveContent.Children.Add(_liveDevices);
        driveContent.Children.Add(_liveMedia = Muted(""));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(LiveButton("Scan drives", ScanLiveDrivesAsync));
        actions.Children.Add(LiveButton("Load and read LTFS index", ProbeLiveTapeAsync));
        actions.Children.Add(LiveButton("Import completed batches from tape", ImportLiveTapeAsync));
        actions.Children.Add(_liveFormatButton = LiveButton("Format…", FormatLiveTapeAsync));
        actions.Children.Add(_liveEjectButton = LiveButton("Eject", EjectLiveTapeAsync));
        driveContent.Children.Add(actions);
        if (!HasLiveFormatter)
            driveContent.Children.Add(Muted(L("Formatting requires the LTEXP formatter runtime in this installation.")));
        var driveScroll = new ScrollViewer { Content = driveContent };
        Grid.SetRowSpan(driveScroll, 3);
        DrivesPage.Children.Add(driveScroll);

        ConfigureLiveFileActions();
        ShowAllBackupsToggle.Visibility = Visibility.Collapsed;
        ParallelToggle.Visibility = SyncScrollToggle.Visibility = Visibility.Collapsed;
        UpdateLiveDriveStatus();
        RefreshFileLists();
        RefreshPlan();
        Root.Loaded += async (_, _) =>
        {
            try { await ScanLiveDrivesAsync(); }
            catch (OperationCanceledException) when (_liveClosing || _liveWindowClosed) { return; }
            catch (Exception error) { if (!_liveWindowClosed) await ShowLiveErrorAsync(error.Message); }
            if (_liveWindowClosed) return;
            try { await RefreshLiveCatalogAsync(); }
            catch (Exception error) { AddLog("Could not refresh the backup catalog", "catalog", error.Message, "Failed"); }
        };
    }

    private Button LiveButton(string label, Func<Task> action)
    {
        var button = new Button { Content = L(label) };
        button.Click += async (_, _) =>
        {
            try { await action(); }
            catch (OperationCanceledException) when (_liveClosing || _liveWindowClosed) { }
            catch (Exception error) { await ShowLiveErrorAsync(error.Message); }
        };
        return button;
    }

    private async Task ShowLiveErrorAsync(string message)
    {
        if (_liveWindowClosed) return;
        AddLog("Operation failed", "LTEXP", message, "Failed");
        await new ContentDialog { XamlRoot = Root.XamlRoot, Title = L("Operation failed"),
            Content = Muted(message), CloseButtonText = L("Close") }.ShowAsync();
    }

    private async Task<string?> PickLiveFolderAsync()
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    private void SetLiveSource(string directory)
    {
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException(directory);
        var root = new PreviewFile(directory, Children: []) { SourceKey = directory };
        ReadLiveDirectory(root, force: true);
        _sourcePath.Clear();
        _sourcePath.Add(root);
    }

    private void ChangeLiveSource(string directory)
    {
        SetLiveSource(directory);
        SourceFiles.SelectedItems.Clear();
        RefreshFileLists();
    }

    private async void LiveSourceAddressKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != Windows.System.VirtualKey.Enter) return;
        args.Handled = true;
        try { ChangeLiveSource(SourceAddress.Text.Trim()); }
        catch (Exception error) { await ShowLiveErrorAsync(error.Message); }
    }

    private void ReadLiveDirectory(PreviewFile folder, bool force = false)
    {
        if (folder.SourceKey is not { } path || folder.Children is not { } children || (!force && folder.LiveDirectoryRead)) return;
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        var entries = new DirectoryInfo(path).EnumerateFileSystemInfos("*", options).Select(item => item switch
        {
            DirectoryInfo => new PreviewFile(item.Name, Children: []) { SourceKey = item.FullName, IsLiveEntry = true, LiveFolderMayHaveChildren = true },
            FileInfo file => new PreviewFile(file.Name, LiveBytes(file.Length)) { SourceKey = file.FullName, IsLiveEntry = true, LiveLength = file.Length, LiveModified = file.LastWriteTimeUtc.ToFileTimeUtc() },
            _ => throw new InvalidDataException(item.FullName)
        }).ToArray();
        children.Clear();
        children.AddRange(entries);
        folder.LiveDirectoryRead = true;
    }

    private IReadOnlyList<PreviewFile> LiveDiskChildren(PreviewFile folder)
    {
        try { ReadLiveDirectory(folder); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!folder.LiveDirectoryRead) AddLog("Could not read source folder", "directory", $"{folder.SourceKey}\n{error.Message}", "Failed");
            folder.LiveDirectoryRead = true;
        }
        return folder.Children ?? [];
    }

    private static string LiveBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024L * 1024 => $"{bytes / 1024d:0.##} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024d * 1024):0.##} MB",
        _ => $"{bytes / (1024d * 1024 * 1024):0.##} GB"
    };

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string? deviceName, [Out] char[] targetPath, int maxChars);

    private Task ScanLiveDrivesAsync() => WithLiveDriveOperationAsync(async () =>
    {
        var previous = LiveDevice;
        var drives = await Task.Run(EnumerateLiveDrives);
        _liveLifetime.Token.ThrowIfCancellationRequested();
        _liveDevices.ItemsSource = drives;
        _liveDevices.SelectedItem = drives.FirstOrDefault(drive =>
            StringComparer.OrdinalIgnoreCase.Equals(drive.Device, previous)) ?? drives.FirstOrDefault();
        UpdateLiveDriveStatus();
        AddLog("Tape drive scan", "QueryDosDevice + IOCTL_STORAGE_QUERY_PROPERTY",
            drives.Length == 0 ? L("No Windows tape drive detected.") : string.Join("\n", drives.Select(drive => drive.Display)), "Complete");
    });

    private static TapeDrive[] EnumerateLiveDrives()
    {
        var buffer = new char[65536];
        uint length = QueryDosDevice(null, buffer, buffer.Length);
        if (length == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "QueryDosDevice failed.");
        var names = new string(buffer, 0, (int)length).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(name => name.StartsWith("TAPE", StringComparison.OrdinalIgnoreCase) &&
                uint.TryParse(name.AsSpan(4), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var details = NativeTape.Enumerate(names).ToDictionary(drive => drive.Device, StringComparer.OrdinalIgnoreCase);
        return names.Select(name => details.GetValueOrDefault(name) ?? new TapeDrive(name, "", "", "", "", "")).ToArray();
    }

    private void UpdateLiveDriveStatus(string? details = null)
    {
        if (_liveMedia is null) return;
        RefreshLiveDriveButtons();
        _liveMedia.Text = details ?? (LiveDevice is null ? L("No Windows tape drive detected.") : L("Insert a cartridge, then load and read its LTFS index."));
    }

    private Task ProbeLiveTapeAsync() => WithLiveDriveOperationAsync(ReadLiveTapeIndexAsync);

    private async Task ReadLiveTapeIndexAsync()
    {
        var device = LiveDevice ?? throw new InvalidOperationException(L("No Windows tape drive detected."));
        _liveVolume = null;
        SetLivePositionMap(null);
        UpdateLiveDriveStatus(L("Checking tape drive…"));
        string mapPath = Path.Combine(Path.GetTempPath(), $"ltexp-map-{Guid.NewGuid():N}.json");
        try
        {
            uint status = await Task.Run(() => NativeTape.ProbeStatus(device));
            _liveLifetime.Token.ThrowIfCancellationRequested();
            // Media change is a one-time notification. Give WinLtfs the opportunity to load
            // and wait for a drive that is still becoming ready after insertion.
            string? blocked = status switch
            {
                5 => F("Access denied for {0}. Check administrator rights and the tape driver.", device),
                32 or 33 or 170 => F("{0} is busy. Close the other tape application or end its mount.", device),
                1112 => F("No cartridge detected in {0}. Insert a cartridge and try again.", device),
                2 or 3 or 6 or 1167 => F("{0} is no longer available. Scan drives again.", device),
                _ => null
            };
            AddLog("Checking tape drive…", $@"GetTapeStatus(\\.\{device})", $"Win32 {status}: {blocked ?? new Win32Exception((int)status).Message}", blocked is null ? "Complete" : "Failed");
            if (blocked is not null) throw new IOException(blocked);

            UpdateLiveDriveStatus(L("Reading tape index…"));
            var report = await RunLiveMaintenanceCommandAsync(new JobRequest(JobKind.TapeInfo, L("Load and read LTFS index"), ["tape-info", "--device", device, "--map-out", mapPath]));
            using var json = JsonDocument.Parse(report.Last(line => line.StartsWith('{')));
            var info = json.RootElement;
            var volume = info.GetProperty("volumeUuid").GetGuid();
            var map = await ReadLiveTapeMapAsync(mapPath, _liveLifetime.Token);
            _liveLifetime.Token.ThrowIfCancellationRequested();
            if (map.VolumeUuid != volume || map.Generation != info.GetProperty("generation").GetUInt64())
                throw new InvalidDataException("The map and LTFS volume identity differ.");
            SetLivePositionMap(map);
            _liveVolume = volume;
            UpdateLiveDriveStatus(F("Volume {0} · index {1} · {2} bytes per block · {3} files",
                _liveVolume, info.GetProperty("generation").GetUInt64(), info.GetProperty("blockSize").GetInt64(), info.GetProperty("fileCount").GetInt32()));
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            UpdateLiveDriveStatus(F("Could not read the inserted tape. {0}", error.Message));
            throw;
        }
        finally
        {
            try { File.Delete(mapPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (!_liveWindowClosed) RefreshFileLists();
        }
    }

    private string LiveHistory() => Path.IsPathFullyQualified(_liveHistory.Text.Trim())
        ? Path.GetFullPath(_liveHistory.Text.Trim()) : throw new ArgumentException(L("Choose an absolute backup history folder."));

    private Task ImportLiveTapeAsync() => WithLiveDriveOperationAsync(async () =>
    {
        await RunLiveMaintenanceCommandAsync(new JobRequest(JobKind.TapeImport, L("Import completed batches from tape"),
            ["tape-import", "--device", LiveDevice ?? throw new InvalidOperationException(L("No Windows tape drive detected.")), "--history", LiveHistory()]));
        await RefreshLiveCatalogAsync();
    });

    private async Task<string[]> RunLiveMaintenanceCommandAsync(JobRequest request)
    {
        var (exit, lines) = await RunLiveCommandAsync(request, _liveLifetime.Token);
        _liveLifetime.Token.ThrowIfCancellationRequested();
        if (exit.Code != 0)
        {
            string? failure = lines.LastOrDefault(line => line.StartsWith("[stderr] ", StringComparison.Ordinal));
            throw new IOException(failure?[9..] ?? F("Failed ({0})", exit.Code));
        }
        return lines;
    }

    private async Task WithLiveDriveOperationAsync(Func<Task> operation)
    {
        if (_liveWindowClosed || _liveMaintenance || _liveRun is not null) return;
        _liveMaintenance = true;
        _liveDevices.IsEnabled = false;
        RefreshPlan();
        try { await operation(); }
        finally
        {
            _liveMaintenance = false;
            if (_liveClosing) Close();
            else if (!_liveWindowClosed)
            {
                _liveDevices.IsEnabled = true;
                RefreshPlan();
            }
        }
    }

    private async Task RefreshLiveCatalogAsync()
    {
        string history = LiveHistory();
        var receipts = await Task.Run(() =>
        {
            var result = new List<ManifestBrowser>();
            var errors = new List<string>();
            if (Directory.Exists(history))
            {
                foreach (string path in Directory.EnumerateFiles(history, "*.ltexp-record").OrderByDescending(File.GetLastWriteTimeUtc))
                {
                    try { result.Add(new ManifestBrowser(path)); }
                    catch (Exception error) when (error is not OutOfMemoryException) { errors.Add($"{path}: {error.Message}"); }
                }
            }
            return (result, errors);
        });
        if (_liveWindowClosed || !Path.IsPathFullyQualified(_liveHistory.Text.Trim()) ||
            !StringComparer.OrdinalIgnoreCase.Equals(history, LiveHistory())) return;
        foreach (var error in receipts.errors) AddLog("Invalid backup receipt", "catalog", error, "Failed");
        _liveHistoryPath = history;
        var tabs = FileTabs.TabItems.OfType<TabViewItem>().Select(tab => (FileTabState)tab.Tag).Select(tab => new
        {
            State = tab,
            Batch = _liveCatalog.GetValueOrDefault(tab.Index)?.Manifest.BatchId,
            Directories = tab.TapePath.Skip(2).Select(folder => folder.Name).ToArray()
        }).ToArray();
        _tapeIndexes.RemoveAll(index => index != _currentIndex);
        _liveCatalog.Clear();
        _liveMatches.Clear();
        _liveManifestPaths.Clear();
        foreach (var receipt in receipts.result) AddLiveCatalogEntry(receipt);
        var byBatch = _liveCatalog.ToDictionary(pair => pair.Value.Manifest.BatchId, pair => pair.Key);
        foreach (var tab in tabs)
        {
            var index = tab.Batch is Guid batch && byBatch.TryGetValue(batch, out var match) ? match : _currentIndex;
            tab.State.Index = index;
            var folder = index.Root.Children![0];
            tab.State.TapePath.Clear();
            tab.State.TapePath.AddRange([index.Root, folder]);
            foreach (string name in tab.Directories)
            {
                var child = folder.Children?.FirstOrDefault(item => item.IsFolder && item.Name == name);
                if (child is null) break;
                tab.State.TapePath.Add(child);
                folder = child;
            }
        }
        RefreshFileLists();
    }

    private void AddLiveCatalogEntry(ManifestBrowser receipt)
    {
        if (receipt.Completed is null) return;
        var manifest = receipt.Manifest;
        var index = new TapeIndex(manifest.CompletionVolumeId.ToString("D"), manifest.BatchId.ToString("D"),
            new PreviewFile(L("Backup catalog"), Children: []));
        var batch = new PreviewFile(manifest.BatchId.ToString("D"), Children: []);
        index.Root.Children!.Add(batch);
        _tapeIndexes.Add(index);
        _liveCatalog.Add(index, receipt);
        var parents = new Dictionary<string, (PreviewFile Node, PreviewFile[] Path)>(StringComparer.Ordinal)
            { [""] = (batch, [index.Root, batch]) };
        foreach (var entry in manifest.Entries.Where(item => item.Path.Length > 0).OrderBy(item => item.Path.Count(c => c == '/')))
        {
            if (entry.Kind is not (EntryKind.Directory or EntryKind.File) || !parents.TryGetValue(ManifestBrowser.Parent(entry.Path), out var parent)) continue;
            string name = entry.Path[(entry.Path.LastIndexOf('/') + 1)..];
            var stream = entry.Version?.Streams.First(item => item.Name == "");
            var volumes = entry.Version?.Streams.Select(item => item.Location.VolumeId).Distinct().ToArray() ?? [];
            string source = Path.GetFullPath(Path.Combine(manifest.Scope.SourceKey, entry.Path.Replace('/', '\\')));
            var node = new PreviewFile(name, stream is null ? "" : LiveBytes(stream.Length), entry.Kind == EntryKind.Directory ? [] : null)
            {
                SourceKey = source, IsLiveEntry = true, LiveLength = stream?.Length, LiveModified = entry.Times?.Modified, LiveVolumes = volumes,
                LiveMode = manifest.Mode, LiveLocations = entry.Version?.Streams.Select(item => item.Location).ToArray() ?? [],
                HasIncremental = manifest.Mode != BackupMode.Full,
                Package = stream?.Location.Layout == ArchiveLayout.PaxTar ? stream.Location.TapePath : null
            };
            PreviewFile[] path = [.. parent.Path, node];
            parent.Node.Children!.Add(node);
            if (node.IsFolder) parents[entry.Path] = (node, path);
            _liveManifestPaths.Add(node, entry.Path);
            if (!_liveMatches.TryGetValue(source, out var matches)) _liveMatches[source] = matches = [];
            matches.Add(new TapeMatch(index, path));
        }
    }

    private async Task ShowLiveCatalogAsync()
    {
        if (_liveMaintenance || _liveRun is not null) return;
        await RefreshLiveCatalogAsync();
        var choices = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 420 };
        choices.Items.Add(new ListViewItem { Content = L("New backup"), Tag = _currentIndex });
        foreach (var pair in _liveCatalog)
            choices.Items.Add(new ListViewItem { Content = PathLine($"{pair.Value.Manifest.Scope.SourceKey}\n{pair.Value.Manifest.Mode} · {pair.Key.Batch}\n{pair.Key.Serial}"), Tag = pair.Key });
        choices.SelectedItem = choices.Items.OfType<ListViewItem>().First(item => ReferenceEquals(item.Tag, _visibleIndex));
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = L("Backup catalog"), Content = choices,
            PrimaryButtonText = L("Open"), SecondaryButtonText = L("Verify batch"), CloseButtonText = L("Cancel"),
            IsSecondaryButtonEnabled = LiveDevice is not null && _liveCatalog.ContainsKey(_visibleIndex) };
        choices.SelectionChanged += (_, _) => dialog.IsSecondaryButtonEnabled = LiveDevice is not null &&
            choices.SelectedItem is ListViewItem { Tag: TapeIndex selected } && _liveCatalog.ContainsKey(selected);
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.None || choices.SelectedItem is not ListViewItem { Tag: TapeIndex index }) return;
        ShowTapeIndex(index);
        RefreshFileLists();
        if (result == ContentDialogResult.Secondary) await QueueLiveVerificationAsync();
    }

    private IReadOnlyList<StatusPart> LiveBackupStatus(PreviewFile file)
    {
        var matches = FindTapeMatches(file).ToArray();
        if (matches.Length == 0) return [new("No catalog match", StatusTone.Muted)];
        var current = _liveVolume is Guid volume ? matches.Where(match => LiveVolumes(match.Path[^1]).Contains(volume)).ToArray() : [];
        var other = matches.Except(current).ToArray();
        var parts = new List<StatusPart>();
        if (current.Length > 0) parts.Add(new("On this tape", StatusTone.Green, current, Tooltip: FormatMatchPaths(current)));
        if (other.Length > 0) parts.Add(new("In backup catalog", StatusTone.Blue, other, Tooltip: FormatMatchPaths(other)));
        if (!file.IsFolder && matches.All(match => file.LiveLength != match.Path[^1].LiveLength || file.LiveModified != match.Path[^1].LiveModified))
            parts.Add(new("Modified", StatusTone.Amber, IsDiffTag: true));
        return parts;
    }

    private static IEnumerable<Guid> LiveVolumes(PreviewFile file) => file.Children is { } children
        ? children.SelectMany(LiveVolumes).Distinct() : file.LiveVolumes;

    private bool CanStageLive(bool backup) => !_liveMaintenance && _liveRun is null && LiveDevice is not null &&
        (backup ? _liveVolume is not null && _visibleIndex == _currentIndex : _liveCatalog.ContainsKey(_visibleIndex));

    private async void StageLive(bool backup, IReadOnlyList<PreviewFileRow> rows, PreviewFileRow? target)
    {
        try
        {
            if (!CanStageLive(backup)) return;
            if (backup)
            {
                var scope = SourceScope.FromPaths(rows.Select(row => row.File.SourceKey ?? throw new InvalidDataException(row.Name))).Single();
                string history = LiveHistory();
                if (BackupSelectionPaths.FindOverlap(scope.Source, scope.Selection, history) is { } conflict)
                {
                    if (await ChooseNonOverlappingHistoryAsync(scope, history, conflict) is not { } newHistory) return;
                    if (!CanStageLive(backup)) return;
                    history = newHistory;
                }
                string mode = new[] { "full", "incremental", "differential" }[_liveMode.SelectedIndex];
                string layout = _liveLayout.SelectedIndex == 0 ? "tar" : "loose";
                string batch = Guid.NewGuid().ToString("D");
                var request = JobRequest.Archive(JobKind.TapeBackup, scope.Source, history, mode, layout, _liveStrict.IsChecked == true,
                    [], LiveDevice, _liveVolume?.ToString("D"), batch, scope.Selection);
                QueueLive(true, string.Join("\n", rows.Select(row => row.File.SourceKey)), F("New batch {0}\nVolume {1}", batch, _liveVolume),
                    new(request, history, _liveVerify.IsChecked == true ? batch : null));
            }
            else
            {
                var receipt = _liveCatalog[_visibleIndex];
                var selected = rows.Select(row => _liveManifestPaths[row.File]).Distinct(StringComparer.Ordinal).ToArray();
                string destination = Path.GetFullPath(target?.File.SourceKey ?? _sourcePath[^1].SourceKey!);
                if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
                    throw new IOException(L("Tape recovery requires an empty destination folder. Choose or create one in the left pane."));
                string history = _liveHistoryPath ?? LiveHistory();
                var request = JobRequest.TapeRecover(receipt.Path, history, LiveDevice!, destination, selected);
                QueueLive(false, F("Batch {0}\n{1}", receipt.Manifest.BatchId, string.Join("\n", selected)),
                    string.Join("\n", selected.Select(path => Path.Combine(destination, path.Replace('/', '\\')))), new(request, history) { ReadEntries = rows.Select(row => row.File).ToArray() });
            }
        }
        catch (Exception error) { await ShowLiveErrorAsync(error.Message); }
    }

    private Task QueueLiveVerificationAsync()
    {
        if (!_liveCatalog.TryGetValue(_visibleIndex, out var receipt)) throw new InvalidOperationException(L("Open a completed batch from the backup catalog first."));
        if (LiveDevice is not { } device) throw new InvalidOperationException(L("No Windows tape drive detected."));
        string history = _liveHistoryPath ?? LiveHistory();
        QueueLive(false, receipt.Manifest.BatchId.ToString("D"), L("Verification receipts"),
            new(JobRequest.Verify(JobKind.TapeVerify, receipt.Path, history, device, [], []), history)
            { ReadEntries = [_visibleIndex.Root] });
        return Task.CompletedTask;
    }

    private void QueueLive(bool backup, string source, string destination, LiveJob job)
    {
        if (_liveMaintenance || _liveRun is not null) return;
        _undoStack.Push(CapturePlanSnapshot());
        _redoStack.Clear();
        var placeholder = new PreviewFile("");
        _operations.Add(new PreviewOperation(backup, source, destination, placeholder, placeholder, placeholder) { Job = job });
        _liveRunStatus = "Ready";
        RefreshPlan();
    }

    private async Task<(JobExit Exit, string[] Lines)> RunLiveCommandAsync(JobRequest request, CancellationToken cancellation)
    {
        var output = new ConcurrentQueue<string>();
        var exit = await _liveRunner.RunAsync(request, line =>
        {
            output.Enqueue(line);
            while (output.Count > 500) output.TryDequeue(out _);
        }, cancellation);
        string[] lines = output.ToArray();
        if (!_liveWindowClosed) AddLog(request.Title, request.Arguments[0], string.Join("\n", lines),
            exit.CancellationRequested ? "Canceled" : exit.Code == 0 ? "Complete" : "Failed");
        return (exit, lines);
    }

    private async void ExecuteLive()
    {
        if (_liveMaintenance || _liveRun is not null || LiveDevice is not { } device) return;
        using var run = CancellationTokenSource.CreateLinkedTokenSource(_liveLifetime.Token);
        _liveRun = run;
        _liveDevices.IsEnabled = false;
        ClearUndoHistory();
        _liveRunStatus = "Running";
        RefreshPlan();
        try
        {
            foreach (var operation in _operations.Where(item => !item.Done).OrderBy(item => item.Backup).ToArray())
            {
                run.Token.ThrowIfCancellationRequested();
                var job = operation.Job!;
                while (!operation.Done)
                {
                    var request = LiveJobCommand(job, device);
                    if (request.Kind == JobKind.TapeBackup)
                    {
                        job.LastBackupVolume = request.Option("--volume-uuid");
                        job.AwaitingVolume = false;
                        SetLivePositionMap(null);
                        RefreshFileLists();
                    }
                    var (exit, lines) = await RunLiveCommandAsync(request, run.Token);
                    if (run.IsCancellationRequested || exit.CancellationRequested) { _liveRunStatus = "Canceled"; return; }
                    string? pending = lines.Select(line => TapeProgress.TryGetPending(line, out string volumes) ? volumes : null).LastOrDefault(value => value is not null);
                    bool next = lines.Any(line => TapeProgress.NeedsNextBackupVolume(line, request.Option("--batch")));
                    if (request.Kind == JobKind.TapeBackup) job.AwaitingVolume = next;
                    if (request.Kind == JobKind.TapeVerify && exit.Code == 0)
                    {
                        var remaining = lines.Select(line => TapeProgress.TryGetPending(line, out string volume) ? volume : null)
                            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
                        if (job.UnverifiedVolumes is null) job.UnverifiedVolumes = remaining;
                        else job.UnverifiedVolumes.IntersectWith(remaining);
                        pending = job.UnverifiedVolumes.Count == 0 ? null : string.Join(", ", job.UnverifiedVolumes.Order());
                    }
                    if (next || (exit.Code == 0 && pending is not null))
                    {
                        _liveVolume = null;
                        SetLivePositionMap(null);
                        UpdateLiveDriveStatus(next ? L("Insert the next cartridge, then read its index before continuing.") : F("Required volume UUIDs: {0}", pending));
                        _liveRunStatus = "Awaiting volume";
                        return;
                    }
                    if (exit.Code != 0) { _liveRunStatus = "Failed · see Logs"; return; }
                    if (request.Kind == JobKind.TapeBackup && job.VerifyBatch is not null)
                    {
                        job.BackupCommitted = true;
                        continue;
                    }
                    operation.Done = true;
                }
            }
            _liveRunStatus = "Complete";
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { _liveRunStatus = "Canceled"; }
        catch (Exception error)
        {
            _liveRunStatus = "Failed · see Logs";
            if (!_liveWindowClosed) AddLog("Operation failed", "LTEXP", error.Message, "Failed");
        }
        finally
        {
            _liveRun = null;
            if (_liveClosing) Close();
            else if (!_liveWindowClosed)
            {
                _liveDevices.IsEnabled = true;
                foreach (var node in _sourcePath) node.LiveDirectoryRead = false;
                try { await RefreshLiveCatalogAsync(); }
                catch (Exception error) { AddLog("Could not refresh the backup catalog", "catalog", error.Message, "Failed"); }
                RefreshPlan();
            }
        }
    }

    private JobRequest LiveJobCommand(LiveJob job, string device)
    {
        if (job.BackupCommitted && job.VerifyBatch is { } batch)
            return JobRequest.Verify(JobKind.TapeVerify, Path.Combine(job.History, $"{Guid.Parse(batch):N}.ltexp-record"), job.History, device, [], []);
        var args = job.Request.Arguments.ToArray();
        args[Array.IndexOf(args, "--device") + 1] = device;
        if (job.AwaitingVolume)
        {
            var volume = _liveVolume ?? throw new InvalidOperationException(L("Read the next tape's volume UUID before continuing."));
            int at = Array.IndexOf(args, "--volume-uuid") + 1;
            if (StringComparer.OrdinalIgnoreCase.Equals(job.LastBackupVolume, volume.ToString("D")))
                throw new InvalidOperationException(L("Insert a different tape to continue this backup."));
            args[at] = volume.ToString("D");
        }
        else if (job.LastBackupVolume is { } lastVolume)
            args[Array.IndexOf(args, "--volume-uuid") + 1] = lastVolume;
        return job.Request with { Arguments = args };
    }

    private void RefreshLivePlan(int waiting)
    {
        RefreshLiveDriveButtons();
        RunSummary.Text = L(_liveRunStatus);
        ExecuteText.Text = L(_liveRunStatus == "Awaiting volume" ? "Resume" : "Execute");
        ExecuteButton.IsEnabled = waiting > 0 && !_liveMaintenance && _liveRun is null && LiveDevice is not null &&
            !_operations.Any(item => !item.Done && item.Job is { AwaitingVolume: true } && _liveVolume is null);
        PauseButton.IsEnabled = false;
        StopButton.IsEnabled = _liveRun is not null;
        RenderLiveTapeSchedule();
        ShowLiveCapacityHover(null);
        CapacityTapeLabel.Text = _liveVolume?.ToString("D") ?? "";
        CapacitySummary.Text = L(_livePositionMap is null ? "Read the inserted tape to show indexed LTFS blocks." :
            "Indexed LTFS blocks · capacity unavailable");
    }
}
