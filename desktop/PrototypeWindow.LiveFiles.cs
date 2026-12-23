using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using LTEXP.Archive.Planning;
using LTEXP.Desktop.Core;

namespace LTEXP.Desktop;

public sealed partial class PrototypeWindow
{
    private void ConfigureLiveFileActions()
    {
        AddAddressAction(SourceAddress, "Choose source folder…", "\uE838", async () =>
        {
            if (await PickLiveFolderAsync() is { } path) ChangeLiveSource(path);
        });
        AddAddressAction(TapeAddress, "Browse backup history…", "\uE8B7", ShowLiveCatalogAsync);
    }

    private void AddAddressAction(TextBox address, string label, string glyph, Func<Task> action)
    {
        if (address.Parent is not Grid grid) throw new InvalidOperationException("Missing address bar grid.");
        var button = LiveButton(label, action);
        button.Content = new FontIcon { Glyph = glyph, FontSize = 14 };
        ToolTipService.SetToolTip(button, L(label));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, L(label));
        Grid.SetColumn(button, grid.ColumnDefinitions.Count);
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(button);
    }

    private static string HistoryPreferenceFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LTEXP", "history-location.txt");

    private static string ReadLiveHistoryPreference()
    {
        try
        {
            string saved = File.ReadAllText(HistoryPreferenceFile).Trim();
            if (Path.IsPathFullyQualified(saved)) return Path.GetFullPath(saved);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return Path.Combine(Path.GetDirectoryName(HistoryPreferenceFile)!, "History");
    }

    private void SetLiveHistoryPreference(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(HistoryPreferenceFile)!);
        File.WriteAllText(HistoryPreferenceFile, path);
        _liveHistory.Text = path;
    }

    private async Task<string?> ChooseNonOverlappingHistoryAsync(SourceScope scope, string history, string conflict)
    {
        while (true)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot, Title = L("Backup history overlaps the selection"),
                Content = Muted(F("Selected source: {0}\nBackup history: {1}\nChoose a history folder outside the selected files and folders. For an entire drive, choose another drive.", conflict, history)),
                PrimaryButtonText = L("Choose history folder…"), CloseButtonText = L("Cancel"),
                DefaultButton = ContentDialogButton.Primary
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || await PickLiveFolderAsync() is not { } path) return null;
            history = Path.GetFullPath(path);
            if (BackupSelectionPaths.FindOverlap(scope.Source, scope.Selection, history) is not { } overlap)
            {
                SetLiveHistoryPreference(history);
                await RefreshLiveCatalogAsync();
                return history;
            }
            conflict = overlap;
        }
    }
}
