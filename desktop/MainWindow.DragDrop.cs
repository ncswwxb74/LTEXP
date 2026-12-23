using LTEXP.Desktop.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace LTEXP.Desktop;

public sealed partial class MainWindow
{
    private const string LocalRestoreFormat = "LTEXP.LocalRestoreSelection";
    private const long ExplorerCacheLimit = 8L * 1024 * 1024 * 1024;
    private ManifestBrowser? _manifestBrowser;
    private ExplorerCache? _shellCache;
    private CancellationTokenSource? _explorerCancellation;
    private Point? _explorerOrigin;
    private bool _explorerActive;
    private bool _useTapeForManifest;
    private RestoreDrag? _restoreDrag;

    private async void OpenManifest(object sender, RoutedEventArgs e)
    {
        try
        {
            var file = await PickFile(".json", ".ltexp-record");
            if (file is null) return;
            var manifest = await Task.Run(() => new ManifestBrowser(file.Path));
            Indexes.SelectedItem = AddManifest(manifest);
            IndexNotice.IsOpen = false;
        }
        catch (Exception error) { Notice(IndexNotice, error.Message); }
    }

    private async Task<StorageFile?> PickFile(params string[] types)
    {
        var picker = new FileOpenPicker();
        foreach (var type in types) picker.FileTypeFilter.Add(type);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        return await picker.PickSingleFileAsync();
    }

    private string[] SelectedPaths() => Entries.SelectedItems.OfType<IndexEntry>().Select(entry => entry.TapePath[1..]).ToArray();

    private void UpdateDragAvailability(int count)
    {
        ExplorerGrip.Opacity = count > 0 && !_explorerActive ? 1 : 0.5;
        RestoreGrip.CanDrag = count > 0;
        RestoreGrip.Opacity = count > 0 ? 1 : 0.5;
    }

    private async void EditLibraryVolumes(object sender, RoutedEventArgs e)
    {
        var volumes = Field("Volume directories (one per line)", multiline: true);
        var history = Field("History directory");
        var device = Field("Tape device");
        var media = Options("Backup manifest media", "Directory-backed volumes", "Physical tape");
        volumes.Text = _volumes.Text;
        history.Text = _restoreHistory.Text;
        device.Text = _device.Text;
        media.SelectedIndex = _useTapeForManifest ? 1 : 0;
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(media);
        content.Children.Add(WithPicker(volumes, "Add folder…", () => PickFolder(volumes, append: true)));
        content.Children.Add(WithPicker(history, "Browse…", () => PickFolder(history)));
        content.Children.Add(device);
        var dialog = new ContentDialog
        {
            XamlRoot = Shell.XamlRoot,
            Title = L("Restore media"),
            PrimaryButtonText = L("Save"),
            CloseButtonText = L("Cancel"),
            Content = content
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        _useTapeForManifest = media.SelectedIndex == 1;
        _volumes.Text = volumes.Text;
        _restoreHistory.Text = history.Text;
        _device.Text = device.Text;
    }

    private void ExplorerPress(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(ExplorerGrip);
        if (_explorerActive || !point.Properties.IsLeftButtonPressed || Entries.SelectedItems.Count == 0) return;
        _explorerOrigin = point.Position;
        ExplorerGrip.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void ExplorerRelease(object sender, PointerRoutedEventArgs e) => _explorerOrigin = null;

    private void ExplorerMove(object sender, PointerRoutedEventArgs e)
    {
        if (_explorerOrigin is not { } origin) return;
        var point = e.GetCurrentPoint(ExplorerGrip);
        if (!point.Properties.IsLeftButtonPressed) { _explorerOrigin = null; return; }
        if (Math.Abs(point.Position.X - origin.X) < 5 && Math.Abs(point.Position.Y - origin.Y) < 5) return;
        _explorerOrigin = null;
        ExplorerGrip.ReleasePointerCapture(e.Pointer);
        if (_index is { } index)
        {
            var paths = SelectedPaths();
            var manifest = _manifestBrowser;
            DispatcherQueue.TryEnqueue(() => CopyToExplorer(index, manifest, paths));
        }
        e.Handled = true;
    }

    private async void CopyToExplorer(TapeIndex index, ManifestBrowser? manifest, string[] paths)
    {
        if (_explorerActive || _closing) return;
        string? firstError = null;
        try
        {
            if (_active is not null) throw new InvalidOperationException(L("Wait for the active archive job before copying to Explorer."));
            var entries = manifest?.SelectForExplorer(paths) ?? ExplorerSelection.FromIndex(index, paths);
            bool hasFiles = entries.Any(entry => !entry.IsDirectory && entry.Size > 0);
            var tapeIdentity = manifest is null && hasFiles ? ExplorerSelection.TapeIdentity(index) : default;
            bool recoverFromTape = manifest is not null && _useTapeForManifest;
            long fileLimit = recoverFromTape ? ExplorerCacheLimit / 2 : ExplorerCacheLimit;
            if (entries.FirstOrDefault(entry => entry.StagedBytes > fileLimit) is { } oversized)
                throw new InvalidOperationException(F("{0} requires more than the available Explorer staging budget. Use the restore target for this file.", oversized.ShellName));
            var volumes = VolumeLines(_volumes);
            var history = _restoreHistory.Text;
            var device = _device.Text;
            if (hasFiles && manifest is not null && !recoverFromTape && volumes.Length == 0)
                throw new ArgumentException(L("Add the directory-backed volumes under Restore media."));
            if (hasFiles && recoverFromTape && string.IsNullOrWhiteSpace(history))
                throw new ArgumentException(L("Choose the tape backup history directory under Restore media."));
            if (hasFiles && !File.Exists(_runner.Executable))
                throw new FileNotFoundException(L("Place LTEXP.Archive.exe beside LTEXP.exe to copy archived files."));

            _explorerActive = true;
            using var cancellation = new CancellationTokenSource();
            _explorerCancellation = cancellation;
            StopExplorer.Visibility = Visibility.Visible;
            UpdateDragAvailability(paths.Length);
            IndexNotice.IsOpen = false;
            var directory = Directory.CreateTempSubdirectory("ltexp-explorer-").FullName;
            var snapshot = Path.Combine(directory, "manifest" + (manifest is null ? ".json" : Path.GetExtension(manifest.Path)));
            await using var cache = new ExplorerCache(directory, ExplorerCacheLimit, async (entry, destination, token) =>
            {
                JobRequest request;
                if (manifest is null)
                {
                    await File.WriteAllBytesAsync(snapshot, ExplorerSelection.TapeRanges(tapeIdentity, [entry]), token).ConfigureAwait(false);
                    request = JobRequest.TapeRestore(device, snapshot, destination);
                }
                else if (recoverFromTape)
                    request = JobRequest.TapeRecover(snapshot, history, device, destination, [entry.ManifestPath]);
                else
                    request = JobRequest.Restore(snapshot, destination, volumes, [entry.ManifestPath], history);
                while (true)
                {
                    var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
                    var exit = await _runner.RunAsync(request, line =>
                    {
                        log.Enqueue(line);
                        if (log.Count > 8) log.TryDequeue(out _);
                    }, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (exit.Code != 0)
                        throw new IOException(F("Restore failed for {0} (exit {1}). {2}", entry.ManifestPath, exit.Code, string.Join(" ", log)));
                    string? pending = log.Select(line => TapeProgress.TryGetPending(line, out var volume) ? volume : null)
                        .FirstOrDefault(volume => volume is not null);
                    if (!recoverFromTape || pending is null) return;
                    if (!await PromptForTape(entry.ShellName, pending, token).ConfigureAwait(false))
                        throw new OperationCanceledException(L("Explorer tape restore was canceled."));
                }
            }, stagingCopies: recoverFromTape ? 2 : 1);
            _shellCache = cache;
            // Prepare descriptors and open the native modal loop before the mouse button is released.
            if (manifest is not null) File.WriteAllBytes(snapshot, manifest.Bytes);
            var data = new ExplorerDataObject(entries, cache, error => Interlocked.CompareExchange(ref firstError, error.Message, null));
            var (status, effect) = OleDrag.Run(data);
            var result = await data.CompleteDrag(status, effect).WaitAsync(cancellation.Token);
            if (Volatile.Read(ref firstError) is { } message) Notice(IndexNotice, message);
            else if (result.Status < 0) Notice(IndexNotice, F("Explorer copy failed (0x{0:X8}).", result.Status));
            else if ((result.Effect & OleDrag.Copy) != 0) Notice(IndexNotice, L("Explorer copy finished."), InfoBarSeverity.Success);
        }
        catch (OperationCanceledException) { Notice(IndexNotice, L("Explorer copy canceled."), InfoBarSeverity.Informational); }
        catch (Exception error) { Notice(IndexNotice, error.Message); }
        finally
        {
            _shellCache = null;
            _explorerCancellation = null;
            _explorerActive = false;
            StopExplorer.Visibility = Visibility.Collapsed;
            UpdateDragAvailability(Entries.SelectedItems.Count);
            if (_closing && _active is null) Close();
            else _ = RunQueueAsync();
        }
    }

    private Task<bool> PromptForTape(string file, string volume, CancellationToken token)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            if (token.IsCancellationRequested) { result.TrySetCanceled(token); return; }
            var dialog = new ContentDialog
            {
                XamlRoot = Shell.XamlRoot, Title = L("Insert the requested tape"),
                Content = Hint(file + Environment.NewLine + F("Volume UUID {0}", volume)),
                PrimaryButtonText = L("Continue"), CloseButtonText = L("Cancel")
            };
            using var registration = token.Register(() => DispatcherQueue.TryEnqueue(dialog.Hide));
            try
            {
                var choice = await dialog.ShowAsync() == ContentDialogResult.Primary;
                if (!choice) CancelExplorerCopy(null, null);
                result.TrySetResult(choice);
            }
            catch (Exception error) { result.TrySetException(error); }
        })) result.TrySetResult(false);
        return result.Task.WaitAsync(token);
    }

    private void CancelExplorerCopy(object? sender, RoutedEventArgs? e)
    {
        _shellCache?.RequestCancel();
        _explorerCancellation?.Cancel();
    }

    private void StartRestoreDrag(UIElement sender, DragStartingEventArgs e)
    {
        var paths = SelectedPaths();
        if (paths.Length == 0) { e.Cancel = true; return; }
        string manifest = _manifestBrowser?.Path ?? _manifest.Text;
        if (string.IsNullOrWhiteSpace(manifest))
        {
            e.Cancel = true;
            Notice(IndexNotice, L("Open a backup manifest or choose one in the restore form."));
            return;
        }
        var token = Guid.NewGuid().ToString("N");
        _restoreDrag = new RestoreDrag(token, manifest, paths);
        e.AllowedOperations = DataPackageOperation.Copy;
        e.Data.RequestedOperation = DataPackageOperation.Copy;
        e.Data.SetData(LocalRestoreFormat, token);
    }

    private void RestoreDragCompleted(UIElement sender, DropCompletedEventArgs e) => _restoreDrag = null;

    private void RestoreTargetOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.None;
        if (_restoreDrag is not null && e.DataView.Contains(LocalRestoreFormat) && Directory.Exists(_destination.Text))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = L("Queue restore here");
        }
        else if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = L("Set restore destination");
        }
        e.Handled = true;
    }

    private async void RestoreTargetDrop(object sender, DragEventArgs e)
    {
        var deferral = e.GetDeferral();
        var selection = _restoreDrag;
        e.Handled = true;
        try
        {
            if (selection is not null && e.DataView.Contains(LocalRestoreFormat) &&
                await e.DataView.GetDataAsync(LocalRestoreFormat) as string == selection.Token)
            {
                var destination = _destination.Text;
                if (!Directory.Exists(destination) || Directory.EnumerateFileSystemEntries(destination).Any())
                    throw new ArgumentException(L("Choose an existing, empty restore target."));
                var request = _useTapeForManifest
                    ? JobRequest.TapeRecover(selection.Manifest, _restoreHistory.Text, _device.Text, destination, selection.Paths)
                    : JobRequest.Restore(selection.Manifest, destination, VolumeLines(_volumes), selection.Paths, _restoreHistory.Text);
                Enqueue(request);
                Notice(IndexNotice, F("Restore queued to {0}", destination), InfoBarSeverity.Success);
                return;
            }
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            var items = await e.DataView.GetStorageItemsAsync();
            if (items.Count != 1 || items[0] is not StorageFolder folder)
                throw new ArgumentException(L("Drop one folder to set the restore target."));
            SetLibraryTarget(folder.Path);
        }
        catch (Exception error) { e.AcceptedOperation = DataPackageOperation.None; Notice(IndexNotice, error.Message); }
        finally { deferral.Complete(); }
    }

    private async void PickLibraryTarget(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = await PickLocalFolder();
            if (folder is not null) SetLibraryTarget(folder.Path);
        }
        catch (Exception error) { Notice(IndexNotice, error.Message); }
    }

    private void SetLibraryTarget(string path)
    {
        if (!Directory.Exists(path) || Directory.EnumerateFileSystemEntries(path).Any())
            throw new ArgumentException(L("Choose an existing, empty restore target."));
        _destination.Text = path;
    }

    private sealed record RestoreDrag(string Token, string Manifest, string[] Paths);
}
