using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LTEXP.Desktop;

public sealed partial class PrototypeWindow
{
    private void InitSettings()
    {
        SettingGroups.Children.Add(Heading(L("Settings"), 26));
        SettingGroups.Children.Add(Muted(L("Settings apply to this preview session.")));

        var mounting = SettingsGroup("Mounting");
        mounting.Children.Add(Check("Eject cartridge after unmount"));
        mounting.Children.Add(Check("Remount at system start-up"));
        mounting.Children.Add(Check("Mark tape files as offline"));
        mounting.Children.Add(Check("Block file and folder deletion on tape", true));
        mounting.Children.Add(Muted(L("LTOG mounting options shown for layout review.")));

        var indexing = SettingsGroup("Indexing");
        indexing.Children.Add(Check("Capture snapshot of index at mount/unmount time", true));
        indexing.Children.Add(SettingBox("Working folder", @"C:\LTEXP\Indexes"));
        var overridePolicy = Check("Override default index update policy");
        indexing.Children.Add(overridePolicy);
        var dismount = new RadioButton { GroupName = "PreviewIndexSync", Content = L("When the volume is dismounted"), IsEnabled = false };
        var periodic = new RadioButton { GroupName = "PreviewIndexSync", Content = L("Periodically"), IsChecked = true, IsEnabled = false };
        var interval = new NumberBox { Header = L("Minutes"), Value = 5, Minimum = 1, Maximum = 1440, SmallChange = 1,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, Width = 130, HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = false };
        var policyChoices = new StackPanel { Margin = new Thickness(24, 0, 0, 0), Spacing = 4 };
        policyChoices.Children.Add(dismount);
        policyChoices.Children.Add(periodic);
        policyChoices.Children.Add(interval);
        indexing.Children.Add(policyChoices);
        void SyncPolicy()
        {
            dismount.IsEnabled = periodic.IsEnabled = overridePolicy.IsChecked == true;
            interval.IsEnabled = periodic.IsEnabled && periodic.IsChecked == true;
        }
        overridePolicy.Checked += (_, _) => SyncPolicy();
        overridePolicy.Unchecked += (_, _) => SyncPolicy();
        periodic.Checked += (_, _) => SyncPolicy();
        periodic.Unchecked += (_, _) => SyncPolicy();
        indexing.Children.Add(Muted(L("Default policy: sync the index when a modified file closes.")));

        var logging = SettingsGroup("Logging");
        logging.Children.Add(SettingBox("Support ticket folder", @"C:\ProgramData\LTEXP"));
        logging.Children.Add(SettingChoice("Logging verbosity", "Normal", "Verbose (trace)", "Full trace (slow)"));
        logging.Children.Add(Muted(L("Higher verbosity is intended for troubleshooting.")));

        var advanced = SettingsGroup("Advanced mount options");
        advanced.Children.Add(Check("Append-only mode (LTO-7 and newer)"));
        var overrideLayout = Check("Request mount-time override of formatted configuration");
        advanced.Children.Add(overrideLayout);
        var limit = new NumberBox { Header = L("Maximum file size in index partition"), Value = 128, Minimum = 0,
            Width = 255, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, IsEnabled = false };
        var units = SettingChoice("Unit", "KB", "MB", "GB");
        units.SelectedIndex = 1;
        units.IsEnabled = false;
        var threshold = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        threshold.Children.Add(limit);
        threshold.Children.Add(units);
        advanced.Children.Add(threshold);
        var patterns = SettingBox("File name patterns", "*.jpg:*.gif");
        patterns.IsEnabled = false;
        advanced.Children.Add(patterns);
        overrideLayout.Checked += (_, _) => limit.IsEnabled = units.IsEnabled = patterns.IsEnabled = true;
        overrideLayout.Unchecked += (_, _) => limit.IsEnabled = units.IsEnabled = patterns.IsEnabled = false;
        advanced.Children.Add(Muted(L("Separate file name patterns with a colon. The cartridge must allow an override.")));
    }

    private StackPanel SettingsGroup(string title)
    {
        var group = new StackPanel { Spacing = 8 };
        group.Children.Add(Heading(L(title)));
        var content = new StackPanel { Spacing = 8 };
        group.Children.Add(Card(content));
        SettingGroups.Children.Add(group);
        return content;
    }

    private static CheckBox Check(string label, bool initial = false) => new() { Content = L(label), IsChecked = initial };

    private static TextBox SettingBox(string label, string value) => new() { Header = L(label), Text = value, MaxWidth = 460, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 300 };

    private static ComboBox SettingChoice(string label, params string[] options) => new()
    {
        Header = L(label), ItemsSource = options.Select(L).ToArray(), SelectedIndex = 0, MinWidth = 80
    };

    private void AddLog(string title, string command, string output, string result)
    {
        if (_logText.Count == 0) LogCards.Children.Clear();
        var time = DateTime.Now.ToString("HH:mm:ss");
        _logText.Add($"[{time}] {L(title)}\r\n$ {command}\r\n{output}\r\n{L(result)}");
        var body = new StackPanel { Spacing = 7 };
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new());
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.Children.Add(new FontIcon { Glyph = "\uE7C3", FontSize = 15, Margin = new Thickness(0, 3, 0, 0), VerticalAlignment = VerticalAlignment.Top });
        var heading = Heading(L(title), 15);
        Grid.SetColumn(heading, 1);
        header.Children.Add(heading);
        var timestamp = Muted(time);
        timestamp.FontFamily = new("Consolas");
        Grid.SetColumn(timestamp, 2);
        header.Children.Add(timestamp);
        body.Children.Add(header);
        body.Children.Add(LogLine("$ " + command));
        if (output.Length != 0) body.Children.Add(LogLine(output));
        var status = Muted(L(result));
        status.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        body.Children.Add(status);
        LogCards.Children.Add(Card(body));
        if (LogsPage.Visibility == Visibility.Visible) ScrollToLatestLog();
    }

    private Border LogLine(string text)
    {
        var line = PathLine(text);
        line.FontFamily = new("Consolas");
        var block = Card(line);
        block.Padding = new Thickness(9, 6, 9, 6);
        return block;
    }

    private void ScrollToLatestLog()
    {
        if (AutoScroll.IsChecked == true)
            DispatcherQueue.TryEnqueue(() => { LogScroll.UpdateLayout(); LogScroll.ChangeView(null, LogScroll.ScrollableHeight, null, true); });
    }

    private void ClearLogs(object sender, RoutedEventArgs args)
    {
        _logText.Clear();
        LogCards.Children.Clear();
        LogCards.Children.Add(Muted(L("No activity yet.")));
    }

    private async void PreviewLogFile(object sender, RoutedEventArgs args)
    {
        var log = new TextBox
        {
            Text = _logText.Count > 0 ? string.Join("\r\n\r\n", _logText) : L("No activity yet."),
            IsReadOnly = true, AcceptsReturn = true, MaxHeight = 420, TextWrapping = TextWrapping.Wrap,
            FontFamily = new("Consolas")
        };
        ScrollViewer.SetVerticalScrollBarVisibility(log, ScrollBarVisibility.Auto);
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = L("Log file preview"), Content = log, CloseButtonText = L("Close") };
        await dialog.ShowAsync();
    }
}
