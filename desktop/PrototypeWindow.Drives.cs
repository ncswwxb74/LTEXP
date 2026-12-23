using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LTEXP.Desktop;

public sealed partial class PrototypeWindow
{
    private enum DrivePhase { Empty, Loading, Loaded, Ejecting, Formatting, Unformatting, Checking }

    private sealed class SimulatedCartridge
    {
        public required string Serial { get; set; }
        public required string Barcode { get; init; }
        public required string Generation { get; init; }
        public required int CapacityBlocks { get; init; }
        public required string Manufacturer { get; init; }
        public required string ManufacturedDate { get; init; }
        public string VolumeLabel { get; set; } = "";
        public bool IsLtfs { get; set; } = true;
        public string FormatVersion { get; set; } = "LTFS 2.4.0";
        public int GenerationNumber { get; set; } = 1;
        public int BlockSizeKiB { get; set; } = 512;
        public bool Compression { get; set; } = true;
        public bool WriteProtected { get; set; }
        public string Batch { get; set; } = "";
        public Guid VolumeUuid { get; init; } = Guid.NewGuid();
        public TapeIndex? Index { get; set; }
    }

    private sealed class SimulatedDrive
    {
        public required string Device { get; init; }
        public required string Vendor { get; init; }
        public required string Model { get; init; }
        public required string Generation { get; init; }
        public required string Firmware { get; init; }
        public required string Interface { get; init; }
        public required string Serial { get; init; }
        public DrivePhase Phase { get; set; } = DrivePhase.Empty;
        public SimulatedCartridge? Cartridge { get; set; }
        public string Display => Cartridge is { } tape
            ? $"{Device} — {Model} [{Generation}] · {tape.Serial}"
            : $"{Device} — {Model} [{Generation}]";
    }

    private readonly List<SimulatedCartridge> _cartridges = [];
    private readonly List<SimulatedDrive> _drives = [];
    private readonly DispatcherTimer _discoveryTimer = new() { Interval = TimeSpan.FromSeconds(12) };
    private SimulatedDrive? _activeDrive;
    private DispatcherTimer? _driveOpTimer;
    private bool _refreshingDriveSelector;
    private int _simulatedDeviceCounter = 2;

    private SimulatedCartridge? ActiveCartridge => _activeDrive?.Cartridge;
    private bool DriveBusy => _activeDrive is { Phase: DrivePhase.Loading or DrivePhase.Ejecting or DrivePhase.Formatting or DrivePhase.Unformatting or DrivePhase.Checking };
    private int CurrentTapeCapacity => ActiveCartridge?.CapacityBlocks ?? _visibleIndex?.CapacityBlocks ?? DefaultTapeCapacity;

    private void InitializeDrivesAndCartridges()
    {
        _cartridges.Clear();
        _drives.Clear();
        _simulatedDeviceCounter = 2;

        _cartridges.AddRange([
            new SimulatedCartridge
            {
                Serial = PrimarySerial,
                Barcode = "SYS001L7",
                Generation = "LTO-7",
                CapacityBlocks = 6000,
                Manufacturer = "FUJIFILM",
                ManufacturedDate = "2020-09-16",
                VolumeLabel = L("System backup"),
                IsLtfs = true,
                FormatVersion = "LTFS 2.4.0",
                GenerationNumber = 7,
                Batch = L("System backup"),
                Index = _currentIndex
            },
            new SimulatedCartridge
            {
                Serial = "B52A3F7108",
                Barcode = "SYS002L7",
                Generation = "LTO-7",
                CapacityBlocks = 6000,
                Manufacturer = "FUJIFILM",
                ManufacturedDate = "2020-09-16",
                VolumeLabel = L("System backup"),
                IsLtfs = true,
                FormatVersion = "LTFS 2.4.0",
                GenerationNumber = 3,
                Batch = L("System backup"),
                Index = _tapeIndexes.FirstOrDefault(index => index.Serial == "B52A3F7108")
            },
            new SimulatedCartridge
            {
                Serial = "B52A3F7124",
                Barcode = "PRV001L7",
                Generation = "LTO-7",
                CapacityBlocks = 6000,
                Manufacturer = "IBM",
                ManufacturedDate = "2021-04-02",
                VolumeLabel = L("Previous backup batch"),
                IsLtfs = true,
                FormatVersion = "LTFS 2.4.0",
                GenerationNumber = 5,
                Batch = L("Previous backup batch"),
                Index = _tapeIndexes.FirstOrDefault(index => index.Serial == "B52A3F7124")
            },
            new SimulatedCartridge
            {
                Serial = "NEW001",
                Barcode = "NEW001L7",
                Generation = "LTO-7",
                CapacityBlocks = 6000,
                Manufacturer = "SONY",
                ManufacturedDate = "2024-01-12",
                VolumeLabel = "",
                IsLtfs = false,
                FormatVersion = L("Unformatted"),
                GenerationNumber = 0
            },
            new SimulatedCartridge
            {
                Serial = "L8B001",
                Barcode = "L8B001L8",
                Generation = "LTO-8",
                CapacityBlocks = 12000,
                Manufacturer = "FUJIFILM",
                ManufacturedDate = "2025-02-18",
                VolumeLabel = "",
                IsLtfs = false,
                FormatVersion = L("Unformatted"),
                GenerationNumber = 0
            }
        ]);

        RestoreDefaultDrivesInternal(logDiscovery: false);
        _discoveryTimer.Tick += (_, _) =>
        {
            if (AutoDiscoverToggle.IsChecked == true && !DriveBusy)
                RefreshDriveSelector();
        };
        _discoveryTimer.Start();
    }

    private void RestoreDefaultDrivesInternal(bool logDiscovery)
    {
        foreach (var drive in _drives) drive.Cartridge = null;
        _drives.Clear();
        _drives.Add(new SimulatedDrive
        {
            Device = "TAPE0",
            Vendor = "HP",
            Model = "HP Ultrium 7-SCSI",
            Generation = "LTO-7",
            Firmware = "HB82",
            Interface = "SAS",
            Serial = "HU10739Q4D",
            Phase = DrivePhase.Loaded,
            Cartridge = _cartridges[0]
        });
        _drives.Add(new SimulatedDrive
        {
            Device = "TAPE1",
            Vendor = "IBM",
            Model = "IBM ULT3580-TD8",
            Generation = "LTO-8",
            Firmware = "N9A1",
            Interface = "SAS",
            Serial = "10WT094821",
            Phase = DrivePhase.Empty
        });
        _activeDrive = _drives[0];
        SyncActiveCartridgeToFiles();
        RefreshDriveSelector();
        if (logDiscovery)
        {
            AddLog("Tape drive detected", @"IOCTL_STORAGE_QUERY_PROPERTY \\.\TAPE0 .. \\.\TAPE9",
                string.Join("\r\n", _drives.Select(d => d.Display)), "Ready");
        }
    }

    private void RefreshDriveSelector()
    {
        _refreshingDriveSelector = true;
        try
        {
            DriveSelector.ItemsSource = _drives.Select(drive => drive.Display).ToArray();
            int index = _activeDrive is null ? -1 : _drives.IndexOf(_activeDrive);
            DriveSelector.SelectedIndex = index;
            DriveSelector.IsEnabled = _drives.Count > 0 && !DriveBusy;
            DisconnectDriveMenu.IsEnabled = _drives.Count > 0 && !DriveBusy;
            DriveCountText.Text = _drives.Count == 0
                ? L("No drives found")
                : F("{0} drive(s) detected", _drives.Count);
        }
        finally { _refreshingDriveSelector = false; }
    }

    private void SelectDrive(object sender, SelectionChangedEventArgs args)
    {
        if (_refreshingDriveSelector || DriveSelector.SelectedIndex < 0 || DriveSelector.SelectedIndex >= _drives.Count) return;
        _activeDrive = _drives[DriveSelector.SelectedIndex];
        SyncActiveCartridgeToFiles();
        RefreshDrive();
        RefreshFileLists();
        RefreshPlan();
    }

    private void ToggleAutoDiscover(object sender, RoutedEventArgs args)
    {
        bool enabled = AutoDiscoverToggle.IsChecked == true;
        if (enabled) _discoveryTimer.Start();
        else _discoveryTimer.Stop();
        AddLog(enabled ? "Auto-discovery enabled" : "Auto-discovery paused",
            enabled ? "monitor start" : "monitor stop", "", "Ready");
    }

    private void ScanDrives(object sender, RoutedEventArgs args)
    {
        string output = _drives.Count == 0
            ? L("No tape drives detected.")
            : string.Join("\r\n", _drives.Select(drive => drive.Display));
        AddLog("Tape drive scan", @"IOCTL_STORAGE_QUERY_PROPERTY \\.\TAPE0 .. \\.\TAPE9", output,
            _drives.Count == 0 ? "No media" : "Ready");
        RefreshDriveSelector();
        RefreshDrive();
        ShowDriveNotice(_drives.Count == 0
            ? L("Scan completed: no tape drives detected.")
            : F("Scan completed: {0} tape drive(s) ready.", _drives.Count),
            _drives.Count == 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Informational);
    }

    private void AddSimulatedDrive(object sender, RoutedEventArgs args)
    {
        string device = $"TAPE{_simulatedDeviceCounter++}";
        var added = new SimulatedDrive
        {
            Device = device,
            Vendor = "Quantum",
            Model = "Quantum ULTRIUM-HH9",
            Generation = "LTO-9",
            Firmware = "Q410",
            Interface = "SAS",
            Serial = $"QT{1000 + _simulatedDeviceCounter}L9",
            Phase = DrivePhase.Empty
        };
        _drives.Add(added);
        _activeDrive = added;
        SyncActiveCartridgeToFiles();
        RefreshDriveSelector();
        RefreshDrive();
        RefreshFileLists();
        RefreshPlan();
        AddLog("Tape drive detected", $"device arrive {device}", added.Display, "Ready");
        ShowDriveNotice(F("Discovered {0}.", added.Display), InfoBarSeverity.Success);
    }

    private void DisconnectCurrentDrive(object sender, RoutedEventArgs args)
    {
        if (_activeDrive is not { } removed || DriveBusy) return;
        string name = removed.Display;
        removed.Cartridge = null;
        _drives.Remove(removed);
        _activeDrive = _drives.FirstOrDefault();
        SyncActiveCartridgeToFiles();
        RefreshDriveSelector();
        RefreshDrive();
        RefreshFileLists();
        RefreshPlan();
        AddLog("Tape drive disconnected", $"device remove {removed.Device}", name, "Complete");
    }

    private void RestoreDefaultDrives(object sender, RoutedEventArgs args)
    {
        if (DriveBusy) return;
        RestoreDefaultDrivesInternal(logDiscovery: true);
        RefreshDrive();
        RefreshFileLists();
        RefreshPlan();
        ShowDriveNotice(L("Restored simulated drives TAPE0 and TAPE1."), InfoBarSeverity.Informational);
    }

    private void SyncActiveCartridgeToFiles()
    {
        if (_activeDrive is { Phase: DrivePhase.Loaded, Cartridge: { IsLtfs: true, Index: { } index } })
        {
            _currentIndex = index;
            if (_visibleIndex == null! || !_tapeIndexes.Contains(_visibleIndex) || _visibleIndex != _currentIndex)
                ShowTapeIndex(_currentIndex);
        }
        else if (_activeDrive?.Cartridge?.IsLtfs != true)
        {
            if (_currentIndex is null && _tapeIndexes.Count > 0)
                _currentIndex = _tapeIndexes[0];
            if (_visibleIndex is null && _currentIndex is not null)
                ShowTapeIndex(_currentIndex);
        }
    }

    private void RunDriveOperation(SimulatedDrive drive, DrivePhase phase, string title, string command, Action complete)
    {
        _driveOpTimer?.Stop();
        drive.Phase = phase;
        RefreshDriveSelector();
        RefreshDrive();
        RefreshFileLists();
        RefreshPlan();
        _driveOpTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        _driveOpTimer.Tick += (_, _) =>
        {
            _driveOpTimer?.Stop();
            _driveOpTimer = null;
            complete();
            RefreshDriveSelector();
            RefreshDrive();
            RefreshFileLists();
            RefreshPlan();
        };
        _driveOpTimer.Start();
        AddLog(title, command, drive.Display, "Running");
    }

    private void RefreshDrive()
    {
        bool hasDrives = _activeDrive is not null;
        DriveHeaderBar.Visibility = hasDrives ? Visibility.Visible : Visibility.Collapsed;
        DriveBodyScroll.Visibility = hasDrives ? Visibility.Visible : Visibility.Collapsed;
        NoDrivesPanel.Visibility = hasDrives ? Visibility.Collapsed : Visibility.Visible;
        if (_activeDrive is not { } drive) return;

        var cartridge = drive.Cartridge;
        bool busy = DriveBusy;
        bool loaded = drive.Phase == DrivePhase.Loaded && cartridge is not null;
        bool ltfs = loaded && cartridge!.IsLtfs;
        bool jobRunning = _state is RunState.Running or RunState.Paused;

        DriveModelText.Text = drive.Model;
        DriveGenerationText.Text = drive.Generation;
        DriveBusyRing.IsActive = busy;
        DriveBusyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

        DriveStatus.Text = drive.Phase switch
        {
            DrivePhase.Loading => L("Loading cartridge and reading LTFS index…"),
            DrivePhase.Ejecting => L("Rewinding and ejecting cartridge…"),
            DrivePhase.Formatting => L("Formatting cartridge as LTFS…"),
            DrivePhase.Unformatting => L("Removing LTFS partitions…"),
            DrivePhase.Checking => L("Checking LTFS volume consistency…"),
            DrivePhase.Loaded when cartridge is { IsLtfs: true } => F("Ready · {0} loaded", cartridge.Serial),
            DrivePhase.Loaded when cartridge is not null => F("Ready · unformatted media ({0})", cartridge.Serial),
            _ => L("Ready · no cartridge loaded")
        };

        ReadOnly.IsChecked = cartridge?.WriteProtected ?? false;
        ReadOnly.IsEnabled = !busy && loaded && !jobRunning;
        LoadButton.IsEnabled = !busy && drive.Phase == DrivePhase.Empty && !jobRunning;
        EjectButton.IsEnabled = !busy && loaded && !jobRunning;
        bool canWriteMedia = loaded && !(cartridge?.WriteProtected ?? false) && !jobRunning;
        FormatButton.IsEnabled = !busy && canWriteMedia;
        BottomFormatButton.IsEnabled = FormatButton.IsEnabled;
        UnformatButton.IsEnabled = !busy && ltfs && !(cartridge?.WriteProtected ?? false) && !jobRunning;
        CheckButton.IsEnabled = !busy && ltfs && !jobRunning;

        NoCartridge.Visibility = loaded ? Visibility.Collapsed : Visibility.Visible;
        UnformattedBanner.Visibility = loaded && !ltfs ? Visibility.Visible : Visibility.Collapsed;
        CartridgeStats.Visibility = loaded ? Visibility.Visible : Visibility.Collapsed;

        if (loaded && cartridge is not null)
        {
            VolumeLabel.Text = string.IsNullOrWhiteSpace(cartridge.VolumeLabel) ? L("Unlabeled volume") : cartridge.VolumeLabel;
            UsageCard.Visibility = ltfs ? Visibility.Visible : Visibility.Collapsed;
            if (ltfs)
            {
                int capacity = cartridge.CapacityBlocks;
                int used = cartridge.Index?.UsedBlocks ?? 0;
                TotalCapacityText.Text = TapeSpace(capacity);
                FreeSpace.Text = TapeSpace(Math.Max(0, capacity - used));
                UsedSpace.Text = TapeSpace(used);
                Usage.Value = capacity == 0 ? 0 : 100.0 * used / capacity;
                UsageLabel.Text = $"{Usage.Value:0.0}%";
            }

            FillFacts(CartridgeFacts, 4,
                ("Type", cartridge.Generation),
                ("Tape format", cartridge.FormatVersion),
                ("Write protect", L(cartridge.WriteProtected ? "Read-only" : "Writable")),
                ("Serial", cartridge.Serial),
                ("Manufacturer", cartridge.Manufacturer),
                ("Manufactured", cartridge.ManufacturedDate),
                ("Index generation", ltfs ? cartridge.GenerationNumber.ToString() : "—"),
                ("Barcode", cartridge.Barcode));

            PopulateMamAttributes(cartridge);
            MamExpander.Visibility = Visibility.Visible;
        }
        else
        {
            MamExpander.Visibility = Visibility.Collapsed;
        }

        FillFacts(DriveFacts, 4,
            ("Device", drive.Device),
            ("Firmware", drive.Firmware),
            ("Interface", drive.Interface),
            ("Drive serial", drive.Serial));
    }

    private void PopulateMamAttributes(SimulatedCartridge cartridge)
    {
        MamTable.Children.Clear();
        (string Id, string Name, string Partition, string Value)[] rows =
        [
            ("0x0001", "Remaining / Max Capacity (MiB)", "0 / 1", $"{cartridge.CapacityBlocks * 1000L:N0}"),
            ("0x0405", "Medium Density Code", "—", cartridge.Generation),
            ("0x0803", "User Medium Text Label", "0", string.IsNullOrWhiteSpace(cartridge.VolumeLabel) ? "(empty)" : cartridge.VolumeLabel),
            ("0x080B", "Application Format Version", "0", cartridge.IsLtfs ? "2.4.0" : "(none)"),
            ("0x080C", "Volume UUID", "0", cartridge.IsLtfs ? cartridge.VolumeUuid.ToString("D") : "(none)"),
            ("0x0800", "Application Vendor", "0", "LTEXP"),
            ("0x0401", "Medium Serial Number", "—", cartridge.Serial),
            ("0x0402", "Tape Barcode", "—", cartridge.Barcode)
        ];
        foreach (var (id, name, part, value) in rows)
        {
            var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(8, 4, 8, 4) };
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(68) });
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(220) });
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(64) });
            grid.ColumnDefinitions.Add(new());
            grid.Children.Add(new TextBlock { Text = id, FontFamily = new("Consolas"), FontSize = 12 });
            var attr = Muted(name);
            attr.FontSize = 12;
            Grid.SetColumn(attr, 1);
            grid.Children.Add(attr);
            var p = Muted(part);
            p.FontSize = 12;
            Grid.SetColumn(p, 2);
            grid.Children.Add(p);
            var v = PathLine(value);
            v.FontFamily = new("Consolas");
            v.FontSize = 12;
            Grid.SetColumn(v, 3);
            grid.Children.Add(v);
            MamTable.Children.Add(Card(grid));
        }
    }

    private void ShowDriveNotice(string message, InfoBarSeverity severity)
    {
        DriveNotice.Severity = severity;
        DriveNotice.Message = message;
        DriveNotice.IsOpen = true;
    }

    private void ProtectChanged(object sender, RoutedEventArgs args)
    {
        if (CartridgeFacts is null || _activeDrive?.Cartridge is not { } cartridge || DriveBusy) return;
        cartridge.WriteProtected = ReadOnly.IsChecked == true;
        RefreshDrive();
        RefreshPlan();
    }

    private async void LoadTape(object sender, RoutedEventArgs args)
    {
        if (_activeDrive is not { Phase: DrivePhase.Empty } drive) return;
        var inUse = _drives.Where(d => d != drive && d.Cartridge is not null).ToDictionary(d => d.Cartridge!, d => d.Device);
        var choices = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        var selectable = _cartridges.Where(c => !inUse.ContainsKey(c)).ToArray();
        if (selectable.Length == 0)
        {
            ShowDriveNotice(L("All simulated cartridges are currently loaded in drives."), InfoBarSeverity.Warning);
            return;
        }
        choices.ItemsSource = selectable.Select(c =>
            $"{c.Barcode} · {c.Serial} · {c.Generation} · {(c.IsLtfs ? c.VolumeLabel : L("Unformatted"))}").ToArray();
        choices.SelectedIndex = 0;
        var wpCheck = new CheckBox { Content = L("Engage physical write-protect tab"), IsChecked = selectable[0].WriteProtected };
        choices.SelectionChanged += (_, _) =>
        {
            if (choices.SelectedIndex >= 0) wpCheck.IsChecked = selectable[choices.SelectedIndex].WriteProtected;
        };
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = F("Load cartridge into {0}", drive.Device),
            Content = new StackPanel
            {
                Spacing = 12,
                Children = { choices, wpCheck, Muted(L("Choose a simulated cartridge from the shelf to insert into this drive.")) }
            },
            PrimaryButtonText = L("Load"),
            CloseButtonText = L("Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || choices.SelectedIndex < 0) return;

        var selected = selectable[choices.SelectedIndex];
        selected.WriteProtected = wpCheck.IsChecked == true;
        DriveNotice.IsOpen = false;
        RunDriveOperation(drive, DrivePhase.Loading, "Loading cartridge", $"tape load {drive.Device} --barcode {selected.Barcode}", () =>
        {
            drive.Cartridge = selected;
            drive.Phase = DrivePhase.Loaded;
            if (selected.IsLtfs && selected.Index is { } idx)
            {
                _currentIndex = idx;
                ShowTapeIndex(_currentIndex);
            }
            AddLog("Cartridge loaded", $"tape load {drive.Device}",
                selected.IsLtfs ? $"{selected.FormatVersion}\r\nSerial: {selected.Serial}" : L("Unformatted cartridge"),
                "Complete");
        });
    }

    private void EjectTape(object sender, RoutedEventArgs args)
    {
        if (_activeDrive is not { Phase: DrivePhase.Loaded, Cartridge: { } cartridge } drive) return;
        DriveNotice.IsOpen = false;
        string serial = cartridge.Serial;
        RunDriveOperation(drive, DrivePhase.Ejecting, "Ejecting cartridge", $"tape eject {drive.Device}", () =>
        {
            drive.Cartridge = null;
            drive.Phase = DrivePhase.Empty;
            AddLog("Cartridge ejected", $"tape eject {drive.Device}", serial, "Complete");
        });
    }

    private async void FormatTape(object sender, RoutedEventArgs args)
    {
        if (_activeDrive is not { Phase: DrivePhase.Loaded, Cartridge: { } cartridge } drive || cartridge.WriteProtected) return;

        var labelBox = new TextBox
        {
            Header = L("Volume label"),
            Text = string.IsNullOrWhiteSpace(cartridge.VolumeLabel) ? L("Archive tape") : cartridge.VolumeLabel
        };
        var serialBox = new TextBox
        {
            Header = L("Tape serial (6 characters)"),
            MaxLength = 6,
            Text = cartridge.Serial.Length >= 6 ? cartridge.Serial[..6] : cartridge.Serial
        };
        var blockBox = new ComboBox
        {
            Header = L("Block size"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "256 KiB", "512 KiB (default)", "1024 KiB" },
            SelectedIndex = cartridge.BlockSizeKiB switch { 256 => 0, 1024 => 2, _ => 1 }
        };
        var compressionBox = new CheckBox { Content = L("Enable hardware compression"), IsChecked = cartridge.Compression };
        var forceBox = new CheckBox
        {
            Content = L("Force format (overwrite existing LTFS volume)"),
            IsChecked = !cartridge.IsLtfs
        };
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = F("Format cartridge in {0}", drive.Device),
            Content = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    Muted(F("This DESTROYS all data on cartridge {0} ({1}) and creates an empty LTFS volume.", cartridge.Serial, cartridge.Barcode)),
                    labelBox, serialBox, blockBox, compressionBox, forceBox
                }
            },
            PrimaryButtonText = L("Format"),
            CloseButtonText = L("Cancel"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        if (cartridge.IsLtfs && forceBox.IsChecked != true)
        {
            ShowDriveNotice(L("Check \"Force format\" to overwrite an existing LTFS volume."), InfoBarSeverity.Warning);
            return;
        }

        string newLabel = string.IsNullOrWhiteSpace(labelBox.Text) ? L("Archive tape") : labelBox.Text.Trim();
        string newSerial = string.IsNullOrWhiteSpace(serialBox.Text) ? cartridge.Serial : serialBox.Text.Trim().ToUpperInvariant();
        int blockSize = blockBox.SelectedIndex switch { 0 => 256, 2 => 1024, _ => 512 };
        bool compression = compressionBox.IsChecked == true;
        string cmd = $"mkltfs -i ltfs.conf -d {drive.Device} -s {newSerial} -n \"{newLabel}\" -b {blockSize * 1024}" +
            (forceBox.IsChecked == true ? " -f" : "");

        DriveNotice.IsOpen = false;
        RunDriveOperation(drive, DrivePhase.Formatting, "Formatting cartridge", cmd, () =>
        {
            if (cartridge.Index is not null) _tapeIndexes.Remove(cartridge.Index);
            var freshIndex = NewIndex(newSerial, newLabel, [], used: 0, capacity: cartridge.CapacityBlocks);
            _tapeIndexes.Insert(0, freshIndex);
            cartridge.Serial = newSerial;
            cartridge.VolumeLabel = newLabel;
            cartridge.Batch = newLabel;
            cartridge.IsLtfs = true;
            cartridge.FormatVersion = "LTFS 2.4.0";
            cartridge.GenerationNumber = 1;
            cartridge.BlockSizeKiB = blockSize;
            cartridge.Compression = compression;
            cartridge.Index = freshIndex;
            drive.Phase = DrivePhase.Loaded;
            _operations.Clear();
            ClearUndoHistory();
            _state = RunState.Ready;
            _currentIndex = freshIndex;
            ShowTapeIndex(_currentIndex);
            AddLog("Cartridge formatted", cmd, L("Empty LTFS volume simulated."), "Complete");
            ShowDriveNotice(F("Formatted {0} as LTFS ({1}).", newSerial, newLabel), InfoBarSeverity.Success);
        });
    }

    private async void UnformatTape(object sender, RoutedEventArgs args)
    {
        if (_activeDrive is not { Phase: DrivePhase.Loaded, Cartridge: { IsLtfs: true } cartridge } drive || cartridge.WriteProtected) return;
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = F("Unformat cartridge in {0}", drive.Device),
            Content = F("Remove the LTFS format and all data from {0}, returning it to an unformatted state?", cartridge.Serial),
            PrimaryButtonText = L("Unformat"),
            CloseButtonText = L("Cancel"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        string cmd = $"unltfs -i ltfs.conf -d {drive.Device} -y";
        DriveNotice.IsOpen = false;
        RunDriveOperation(drive, DrivePhase.Unformatting, "Unformatting cartridge", cmd, () =>
        {
            if (cartridge.Index is not null) _tapeIndexes.Remove(cartridge.Index);
            cartridge.Index = null;
            cartridge.IsLtfs = false;
            cartridge.FormatVersion = L("Unformatted");
            cartridge.VolumeLabel = "";
            cartridge.GenerationNumber = 0;
            drive.Phase = DrivePhase.Loaded;
            _operations.Clear();
            ClearUndoHistory();
            _state = RunState.Ready;
            AddLog("Cartridge unformatted", cmd, cartridge.Serial, "Complete");
            ShowDriveNotice(F("Removed LTFS format from {0}.", cartridge.Serial), InfoBarSeverity.Informational);
        });
    }

    private void CheckTape(object sender, RoutedEventArgs args)
    {
        if (_activeDrive is not { Phase: DrivePhase.Loaded, Cartridge: { IsLtfs: true } cartridge } drive) return;
        string cmd = $"ltfsck -i ltfs.conf {drive.Device}";
        DriveNotice.IsOpen = false;
        RunDriveOperation(drive, DrivePhase.Checking, "Checking LTFS volume", cmd, () =>
        {
            drive.Phase = DrivePhase.Loaded;
            AddLog("Volume check passed", cmd, $"Generation {cartridge.GenerationNumber} · 0 errors", "Complete");
            ShowDriveNotice(F("Volume check passed for {0} (generation {1}, 0 errors).", cartridge.Serial, cartridge.GenerationNumber), InfoBarSeverity.Success);
        });
    }

    private void OpenDrivesFromFiles(object sender, RoutedEventArgs args)
    {
        Navigation.SelectedItem = DrivesNav;
        SetPage(DrivesPage);
    }
}
