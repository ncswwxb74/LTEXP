using System.Collections.Concurrent;
using LTEXP.Desktop.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace LTEXP.Desktop;

public sealed partial class MainWindow
{
    private void JobTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        JobNotice.IsOpen = false;
        JobFields.Children.Clear();
        switch ((JobKind)JobType.SelectedIndex)
        {
            case JobKind.Plan:
            case JobKind.Backup:
            case JobKind.TapeBackup:
                JobFields.Children.Add(_source);
                JobFields.Children.Add(BackupDropZone());
                JobFields.Children.Add(WithPicker(_history, "Browse…", () => PickFolder(_history)));
                JobFields.Children.Add(_mode);
                JobFields.Children.Add(_layout);
                JobFields.Children.Add(_strict);
                if ((JobKind)JobType.SelectedIndex == JobKind.Backup) AddVolumeFields();
                if ((JobKind)JobType.SelectedIndex == JobKind.TapeBackup)
                {
                    JobFields.Children.Add(_device);
                    JobFields.Children.Add(_volumeUuid);
                    JobFields.Children.Add(_batch);
                }
                break;
            case JobKind.Restore:
                JobFields.Children.Add(WithPicker(_manifest, "Browse…", PickManifest));
                JobFields.Children.Add(WithPicker(_destination, "Browse…", () => PickFolder(_destination)));
                AddVolumeFields();
                JobFields.Children.Add(WithPicker(_restoreHistory, "Browse…", () => PickFolder(_restoreHistory)));
                JobFields.Children.Add(_selection);
                JobFields.Children.Add(Hint("Choose an empty destination. Use paths from the manifest. Leaving the selection empty restores the entire manifest."));
                break;
            case JobKind.TapeRecover:
                JobFields.Children.Add(WithPicker(_manifest, "Browse…", PickManifest));
                JobFields.Children.Add(WithPicker(_restoreHistory, "Browse…", () => PickFolder(_restoreHistory)));
                JobFields.Children.Add(_device);
                JobFields.Children.Add(WithPicker(_destination, "Browse…", () => PickFolder(_destination)));
                JobFields.Children.Add(_selection);
                JobFields.Children.Add(Hint("Use paths from the manifest. Leaving the selection empty recovers the entire manifest."));
                break;
            case JobKind.Verify:
            case JobKind.TapeVerify:
                JobFields.Children.Add(WithPicker(_manifest, "Browse…", PickManifest));
                JobFields.Children.Add(WithPicker(_restoreHistory, "Browse…", () => PickFolder(_restoreHistory)));
                if ((JobKind)JobType.SelectedIndex == JobKind.Verify) AddVolumeFields();
                else JobFields.Children.Add(_device);
                JobFields.Children.Add(_selection);
                JobFields.Children.Add(Hint("Leaving the selection empty verifies the entire manifest."));
                break;
            case JobKind.TapeRestore:
                JobFields.Children.Add(_device);
                JobFields.Children.Add(WithPicker(_ranges, "Browse…", async () => { if (await PickFile(".json") is { } file) _ranges.Text = file.Path; }));
                JobFields.Children.Add(WithPicker(_destination, "Browse…", () => PickFolder(_destination)));
                break;
            case JobKind.TapeImport:
                JobFields.Children.Add(_device);
                JobFields.Children.Add(WithPicker(_restoreHistory, "Browse…", () => PickFolder(_restoreHistory)));
                JobFields.Children.Add(_batch);
                break;
            case JobKind.TapeInfo:
                JobFields.Children.Add(_device);
                break;
            case JobKind.TapeRead:
                JobFields.Children.Add(_device);
                JobFields.Children.Add(_tapePath);
                JobFields.Children.Add(WithPicker(_output, "Save as…", PickOutput));
                break;
        }
    }

    private void AddVolumeFields()
    {
        JobFields.Children.Add(Hint("Directory-backed media"));
        JobFields.Children.Add(WithPicker(_volumes, "Add folder…", () => PickFolder(_volumes, append: true)));
    }

    private static TextBlock Hint(string text) => new() { Text = L(text), TextWrapping = TextWrapping.Wrap };

    private static TextBox Field(string header, bool multiline = false) => new()
    {
        Header = L(header),
        AcceptsReturn = multiline,
        MinHeight = multiline ? 80 : 0,
        MaxHeight = multiline ? 140 : double.PositiveInfinity,
        TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap
    };

    private static ComboBox Options(string header, params string[] choices) => new()
    {
        Header = L(header), ItemsSource = choices.Select(choice => new ComboBoxItem { Content = L(choice), Tag = choice }).ToArray(), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
    };

    private Grid WithPicker(TextBox field, string label, Func<Task> pick)
    {
        // Reuse the fields across forms so switching jobs preserves the draft.
        if (field.Parent is Grid oldLayout) oldLayout.Children.Remove(field);
        var layout = new Grid { ColumnSpacing = 8 };
        layout.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var button = new Button { Content = L(label), VerticalAlignment = VerticalAlignment.Bottom };
        button.Click += async (_, _) =>
        {
            try { await pick(); }
            catch (Exception error) { Notice(JobNotice, error.Message); }
        };
        Grid.SetColumn(button, 1);
        layout.Children.Add(field);
        layout.Children.Add(button);
        return layout;
    }

    private async Task PickFolder(TextBox field, bool append = false)
    {
        if (await PickLocalFolder() is { } folder)
            field.Text = append ? string.Join(Environment.NewLine, VolumeLines(field).Append(folder.Path)
                .Distinct(StringComparer.OrdinalIgnoreCase)) : folder.Path;
    }

    private async Task<Windows.Storage.StorageFolder?> PickLocalFolder()
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        return await picker.PickSingleFolderAsync();
    }

    private async Task PickManifest()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        if (await picker.PickSingleFileAsync() is { } file) _manifest.Text = file.Path;
    }

    private async Task PickOutput()
    {
        var picker = new FileSavePicker();
        var leaf = _tapePath.Text.Split('/').Last();
        var extension = Path.GetExtension(leaf);
        if (extension.Length == 0) extension = ".";
        picker.FileTypeChoices.Add(L("Tape file"), new List<string> { extension });
        picker.SuggestedFileName = leaf.Length == 0 ? "tape-file" : leaf;
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        if (await picker.PickSaveFileAsync() is { } file) _output.Text = file.Path;
    }

    private static string[] SelectionLines(TextBox field) => field.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    private static string[] VolumeLines(TextBox field) => field.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private void AddJob(object sender, RoutedEventArgs e)
    {
        JobNotice.IsOpen = false;
        try
        {
            var kind = (JobKind)JobType.SelectedIndex;
            if (kind is JobKind.Plan or JobKind.Backup or JobKind.TapeBackup)
            {
                foreach (var job in BackupRequests(kind)) Enqueue(job);
                return;
            }
            var request = kind switch
            {
                JobKind.Verify or JobKind.TapeVerify => JobRequest.Verify(kind, _manifest.Text, _restoreHistory.Text,
                    _device.Text, VolumeLines(_volumes), SelectionLines(_selection)),
                JobKind.Restore => JobRequest.Restore(_manifest.Text, _destination.Text, VolumeLines(_volumes), SelectionLines(_selection), _restoreHistory.Text),
                JobKind.TapeRecover => JobRequest.TapeRecover(_manifest.Text, _restoreHistory.Text, _device.Text, _destination.Text, SelectionLines(_selection)),
                JobKind.TapeRestore => JobRequest.TapeRestore(_device.Text, _ranges.Text, _destination.Text),
                JobKind.TapeImport => JobRequest.TapeImport(_device.Text, _restoreHistory.Text, _batch.Text),
                JobKind.TapeInfo => JobRequest.TapeInfo(_device.Text),
                JobKind.TapeRead => JobRequest.TapeRead(_device.Text, _tapePath.Text, _output.Text),
                _ => throw new ArgumentException(L("Select an operation."))
            };
            Enqueue(request);
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Notice(JobNotice, error.Message);
        }
    }

    private static void Notice(InfoBar bar, string message, InfoBarSeverity severity = InfoBarSeverity.Error)
    {
        bar.Severity = severity;
        bar.Message = message;
        bar.IsOpen = true;
    }

    private void Enqueue(JobRequest request)
    {
        if (_closing) return;
        var job = new Job(request);
        _jobs.Add(job);
        JobList.Items.Add(job.Item);
        SetState(job, "Queued");
        JobList.SelectedItem = job.Item;
        _ = RunQueueAsync();
    }

    private async Task RunQueueAsync()
    {
        if (_active is not null || _explorerActive) return;
        while (!_closing && _jobs.FirstOrDefault(job => job.State == "Queued") is { } job)
        {
            _active = job;
            using var cancellation = new CancellationTokenSource();
            job.Cancellation = cancellation;
            SetState(job, "Running");
            job.Write($"[desktop] {_runner.Executable}");
            job.Write(F("[desktop] Arguments: {0}", string.Join(" ", job.Request.Arguments.Select(arg => System.Text.Json.JsonSerializer.Serialize(arg)))));
            _logTimer.Start();
            try
            {
                string? pending = null;
                int nextBackupVolume = 0;
                var unverifiedVolumes = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
                var exit = await Task.Run(() => _runner.RunAsync(job.Request, line =>
                {
                    job.Write(line);
                    if (job.Request.Kind == JobKind.TapeRecover && TapeProgress.TryGetPending(line, out var recoveryVolume))
                        Volatile.Write(ref pending, recoveryVolume);
                    if (job.Request.Kind == JobKind.TapeVerify && TapeProgress.TryGetPending(line, out var unverifiedVolume))
                        unverifiedVolumes.TryAdd(unverifiedVolume, 0);
                    if (job.Request.Kind == JobKind.TapeBackup && TapeProgress.NeedsNextBackupVolume(line, job.Request.Option("--batch")))
                        Interlocked.Exchange(ref nextBackupVolume, 1);
                }, cancellation.Token));
                job.Write(F("[desktop] Exit code {0}.", exit.Code));
                if (exit.Code == 0 && !exit.CancellationRequested && job.Request.Kind == JobKind.TapeVerify)
                {
                    if (job.UnverifiedVolumes is null) job.UnverifiedVolumes = unverifiedVolumes.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    else job.UnverifiedVolumes.IntersectWith(unverifiedVolumes.Keys);
                    if (job.UnverifiedVolumes.Count > 0) pending = string.Join(", ", job.UnverifiedVolumes.Order(StringComparer.OrdinalIgnoreCase));
                    _ = RefreshFromJob(job.Request);
                }
                bool awaiting = !exit.Forced && !exit.CancellationRequested &&
                    (nextBackupVolume != 0 || (exit.Code == 0 && pending is not null));
                if (awaiting)
                {
                    if (pending is not null) job.Write(F("[desktop] Insert a required volume and select Resume. Volume UUID {0}", pending));
                    SetState(job, "Awaiting volume", nextBackupVolume != 0 ? L("Insert the next cartridge") : pending);
                }
                else if (exit.Forced) SetState(job, "Force-stopped");
                else if (exit.CancellationRequested) SetState(job, "Canceled");
                else if (exit.Code != 0) SetState(job, "Failed", F("Failed ({0})", exit.Code));
                else
                {
                    SetState(job, job.Request.Kind is JobKind.Backup or JobKind.TapeBackup ? "Backed up" : "Succeeded");
                    if (job.Request.Kind != JobKind.TapeVerify) _ = RefreshFromJob(job.Request);
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { SetState(job, "Canceled"); }
            catch (Exception error) { job.Write($"[desktop] {error.Message}"); SetState(job, "Failed"); }
            finally
            {
                _logTimer.Stop();
                job.Drain();
                UpdateOutput(job);
                job.Cancellation = null;
                _active = null;
            }
        }
        if (_closing) Close();
    }

    private Job? SelectedJob => (JobList.SelectedItem as ListViewItem)?.Tag as Job;

    private void JobSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        JobOutput.Text = "";
        if (SelectedJob is { } job) UpdateOutput(job);
        RefreshJobActions();
    }

    private void UpdateOutput(Job job)
    {
        if (SelectedJob != job) return;
        JobOutput.Text = string.Join(Environment.NewLine, job.Log);
        JobOutput.SelectionStart = JobOutput.Text.Length;
    }

    private void RefreshJobActions()
    {
        CancelJobButton.IsEnabled = SelectedJob?.State is "Queued" or "Running" or "Awaiting volume";
        RetryJobButton.Content = SelectedJob?.State == "Awaiting volume" ? L("Resume") : L("Queue again");
        RetryJobButton.IsEnabled = SelectedJob is { } job && job.State is not ("Queued" or "Running" or "Canceling");
    }

    private void SetState(Job job, string state, string? detail = null)
    {
        job.State = state;
        var source = job.Request.Title.Split(" · ", 2, StringSplitOptions.None);
        var title = source.Length == 2 ? $"{L(source[0])}  ·  {source[1]}" : L(source[0]);
        var label = $"{L(state)}  ·  {title}";
        if (detail is not null) label += $"  ·  {detail}";
        job.Item.Content = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTipService.SetToolTip(job.Item, label);
        RefreshJobActions();
    }

    private void CancelJob(object sender, RoutedEventArgs e)
    {
        if (SelectedJob is { } job) RequestCancellation(job);
    }

    private void RequestCancellation(Job job)
    {
        if (job.State is "Queued" or "Awaiting volume") SetState(job, "Canceled");
        if (job.State != "Running") return;
        SetState(job, "Canceling");
        job.Cancellation?.Cancel();
    }

    private async void RetryJob(object sender, RoutedEventArgs e)
    {
        if (SelectedJob is not { } job) return;
        if (job.State != "Awaiting volume") { Enqueue(job.Request); return; }
        try
        {
            if (job.Request.Kind == JobKind.TapeBackup)
            {
                var nextVolume = Field("Next tape volume UUID");
                var dialog = new ContentDialog
                {
                    XamlRoot = Shell.XamlRoot, Title = L("Resume tape backup"), Content = nextVolume,
                    PrimaryButtonText = L("Resume"), CloseButtonText = L("Cancel")
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || job.State != "Awaiting volume") return;
                var updated = job.Request.ResumeTapeBackup(nextVolume.Text);
                if (updated.Option("--volume-uuid") == job.Request.Option("--volume-uuid"))
                    throw new ArgumentException(L("Insert the next cartridge and enter its UUID."));
                job.Request = updated;
            }
            SetState(job, "Queued");
            _ = RunQueueAsync();
        }
        catch (Exception error) { Notice(JobNotice, error.Message); }
    }

    private sealed class Job
    {
        private readonly ConcurrentQueue<string> _pending = new();
        private int _pendingCount;
        public JobRequest Request { get; set; }
        public ListViewItem Item { get; }
        public string State { get; set; } = "Queued";
        public CancellationTokenSource? Cancellation { get; set; }
        public Queue<string> Log { get; } = new();
        public HashSet<string>? UnverifiedVolumes { get; set; }

        public Job(JobRequest request)
        {
            Request = request;
            Item = new() { Tag = this, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        }

        public void Write(string line)
        {
            _pending.Enqueue(line.Length > 2048 ? line[..2048] + "…" : line);
            if (Interlocked.Increment(ref _pendingCount) > 500 && _pending.TryDequeue(out _))
                Interlocked.Decrement(ref _pendingCount);
        }

        public bool Drain()
        {
            bool changed = false;
            // Leave time for the dispatcher if the CLI emits output continuously.
            for (int i = 0; i < 500 && _pending.TryDequeue(out var line); i++)
            {
                Interlocked.Decrement(ref _pendingCount);
                Log.Enqueue(line);
                if (Log.Count > 500) Log.Dequeue();
                changed = true;
            }
            return changed;
        }
    }
}
