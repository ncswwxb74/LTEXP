using LTEXP.Desktop.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace LTEXP.Desktop;

public sealed partial class MainWindow
{
    private IReadOnlyList<SourceScope> _sourceScopes = [];
    private StackPanel? _scopePreview;

    private UIElement BackupDropZone()
    {
        _scopePreview = new StackPanel { Spacing = 4 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var add = new Button { Content = L("Select files…") };
        add.Click += async (_, _) =>
        {
            try
            {
                var picker = new FileOpenPicker();
                picker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
                var files = await picker.PickMultipleFilesAsync();
                if (files.Count != 0) SetSourceScopes(files.Select(file => file.Path));
            }
            catch (Exception error) { Notice(JobNotice, error.Message); }
        };
        var folder = new Button { Content = L("Select folder…") };
        folder.Click += async (_, _) =>
        {
            try { if (await PickLocalFolder() is { } selected) SetSourceScopes([selected.Path]); }
            catch (Exception error) { Notice(JobNotice, error.Message); }
        };
        buttons.Children.Add(add);
        buttons.Children.Add(folder);
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(Hint("Drop source files or folders here"));
        panel.Children.Add(buttons);
        panel.Children.Add(_scopePreview);
        var target = new Border
        {
            AllowDrop = true, Padding = new Thickness(10), CornerRadius = new CornerRadius(6),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent), Child = panel
        };
        target.DragOver += (_, args) =>
        {
            var allowed = args.DataView.Contains(StandardDataFormats.StorageItems);
            args.AcceptedOperation = allowed ? DataPackageOperation.Copy : DataPackageOperation.None;
            if (allowed) args.DragUIOverride.Caption = L("Select original paths for backup");
            args.Handled = true;
        };
        target.Drop += DropBackupSource;
        RenderSourceScopes();
        return target;
    }

    private async void DropBackupSource(object sender, DragEventArgs args)
    {
        if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        args.Handled = true;
        var deferral = args.GetDeferral();
        try
        {
            var items = await args.DataView.GetStorageItemsAsync();
            if (items.Any(item => string.IsNullOrWhiteSpace(item.Path)))
                throw new ArgumentException("Drop local files or folders with filesystem paths.");
            SetSourceScopes(items.Select(item => item.Path));
        }
        catch (Exception error) { Notice(JobNotice, error.Message); }
        finally { deferral.Complete(); }
    }

    private void SetSourceScopes(IEnumerable<string> paths)
    {
        _sourceScopes = SourceScope.FromPaths(paths);
        JobNotice.IsOpen = false;
        RenderSourceScopes();
    }

    private void RenderSourceScopes()
    {
        if (_scopePreview is null) return;
        _scopePreview.Children.Clear();
        _source.IsReadOnly = _sourceScopes.Count != 0;
        if (_sourceScopes.Count == 0) return;
        _scopePreview.Children.Add(Hint(_sourceScopes.Count == 1 ? "One scoped job will be queued." :
            F("{0} scoped jobs will be queued, one per filesystem root.", _sourceScopes.Count)));
        foreach (var scope in _sourceScopes)
        {
            _scopePreview.Children.Add(Hint(scope.Source));
            var items = Field("Selected paths", multiline: true);
            items.IsReadOnly = true;
            items.Text = scope.Selection.Count == 0 ? L("Entire filesystem root") : string.Join(Environment.NewLine, scope.Selection);
            _scopePreview.Children.Add(items);
        }
        var clear = new Button { Content = L("Clear scoped selection") };
        clear.Click += (_, _) => { _sourceScopes = []; RenderSourceScopes(); };
        _scopePreview.Children.Add(clear);
    }

    private IReadOnlyList<JobRequest> BackupRequests(JobKind kind)
    {
        if (_sourceScopes.Count > 1 && kind == JobKind.TapeBackup && !string.IsNullOrWhiteSpace(_batch.Text))
            throw new ArgumentException(L("Clear the batch GUID so each source scope can get its own batch."));
        var scopes = _sourceScopes.Count > 0 ? _sourceScopes : [new SourceScope(_source.Text, [])];
        return scopes.Select(scope => JobRequest.Archive(kind, scope.Source, _history.Text,
            (string)((ComboBoxItem)_mode.SelectedItem).Tag, (string)((ComboBoxItem)_layout.SelectedItem).Tag, _strict.IsChecked == true,
            VolumeLines(_volumes), _device.Text, _volumeUuid.Text, _batch.Text, scope.Selection)).ToArray();
    }
}
