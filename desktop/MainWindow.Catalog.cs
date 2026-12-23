using LTEXP.Desktop.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LTEXP.Desktop;

public sealed partial class MainWindow
{
    private CatalogEvidence? _catalogEvidence;
    private long _evidenceVersion;

    private async void OpenHistoryFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await PickLocalFolder() is not { } folder) return;
            _restoreHistory.Text = folder.Path;
            await LoadHistory(folder.Path, select: true);
        }
        catch (Exception error) { Notice(IndexNotice, error.Message); }
    }

    private async Task LoadHistory(string directory, bool select, Guid? batch = null)
    {
        var result = await Task.Run(() =>
        {
            var items = new List<ManifestBrowser>();
            foreach (var path in Directory.EnumerateFiles(directory, batch is { } id ? $"{id:N}.ltexp-record" : "*.ltexp-record")
                .OrderBy(File.GetLastWriteTimeUtc))
                items.Add(new ManifestBrowser(path));
            return items;
        });
        if (result.Count == 0 && select) Notice(IndexNotice, L("The history folder has no matching completed backups."), InfoBarSeverity.Informational);
        foreach (var manifest in result) AddManifest(manifest);
        if (select && result.LastOrDefault() is { } last) Indexes.SelectedItem = AddManifest(last);
    }

    private ComboBoxItem AddManifest(ManifestBrowser manifest)
    {
        if (_knownIndexes.TryGetValue(manifest.Path, out var item)) return item;
        item = new ComboBoxItem { Content = F("Backup · {0}", manifest.Manifest.BatchId), Tag = manifest };
        Indexes.Items.Add(item);
        _knownIndexes.Add(manifest.Path, item);
        return item;
    }

    private async Task RefreshFromJob(JobRequest request)
    {
        try
        {
            var history = request.Option("--history");
            if (history is not null && request.Kind == JobKind.TapeImport)
            {
                _restoreHistory.Text = history;
                _useTapeForManifest = true;
                await LoadHistory(history, select: true, Guid.TryParse(request.Option("--batch"), out var importedId) ? importedId : null);
                Pages.SelectedItem = FilesNav;
            }
            else if (history is not null && request.Kind is JobKind.Backup or JobKind.TapeBackup)
                await LoadHistory(history, select: false, Guid.TryParse(request.Option("--batch"), out var id) ? id : null);
            if (request.Kind is JobKind.Verify or JobKind.TapeVerify && history is not null)
                _restoreHistory.Text = history;
            await RefreshCatalogEvidence();
        }
        catch (Exception error) { Notice(JobNotice, F("Could not refresh the offline library. {0}", error.Message), InfoBarSeverity.Warning); }
    }

    private async Task RefreshCatalogEvidence()
    {
        var version = ++_evidenceVersion;
        if (_manifestBrowser is not { } browser) return;
        var history = _restoreHistory.Text;
        try
        {
            var evidence = await Task.Run(() => CatalogEvidence.Read(browser, history));
            if (_manifestBrowser != browser || version != _evidenceVersion) return;
            _catalogEvidence = evidence;
            UpdateCatalogSummary(browser);
            RefreshSelection();
        }
        catch (Exception error)
        {
            if (version == _evidenceVersion) Notice(IndexNotice, F("Could not read backup evidence. {0}", error.Message), InfoBarSeverity.Warning);
        }
    }

    private void UpdateCatalogSummary(ManifestBrowser browser)
    {
        string summary = F("Batch {0}", browser.Manifest.BatchId);
        if (_catalogEvidence is { BackedUp: true } evidence)
        {
            summary += "  ·  " + L("Backed up");
            if (evidence.FileCount > 0)
                summary += "  ·  " + F("{0:N0}/{1:N0} files readback verified", evidence.VerifiedPaths.Count, evidence.FileCount);
        }
        else summary += "  ·  " + L("Completion receipt required for backup status");
        IndexMeta.Text = summary;
    }
}
