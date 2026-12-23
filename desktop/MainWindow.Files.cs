using LTEXP.Desktop.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace LTEXP.Desktop;

public sealed partial class MainWindow
{
    private readonly List<IndexEntry> _folderTrail = [];
    private readonly List<IndexEntry> _folderHistory = [];
    private readonly Dictionary<TreeViewNode, IndexEntry> _folderNodes = [];
    private int _historyPosition;
    private int _fileSort;
    private bool _descending;

    private static string L(string text) => Ui.Text(text);
    private static string F(string format, params object?[] args) => Ui.Format(format, args);

    private void SelectPage(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (FilesPage is null || JobsPage is null) return;
        var files = sender.SelectedItem == FilesNav;
        FilesPage.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        JobsPage.Visibility = files ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void ShowLanguage(object sender, RoutedEventArgs args)
    {
        string[] codes = ["system", "en", "zh-Hans"];
        var options = Options(L("Display language"), L("System default"), "English", "简体中文");
        options.SelectedIndex = Array.IndexOf(codes, Ui.Preference);
        var dialog = new ContentDialog
        {
            XamlRoot = Shell.XamlRoot,
            Title = L("Language"),
            Content = new StackPanel { Spacing = 10, Children = { options, Hint(L("Restart LTEXP to apply the language.")) } },
            PrimaryButtonText = L("Save"),
            CloseButtonText = L("Cancel")
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || options.SelectedIndex < 0) return;
        try { Ui.SavePreference(codes[options.SelectedIndex]); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Notice(FilesPage.Visibility == Visibility.Visible ? IndexNotice : JobNotice, error.Message);
        }
    }

    private void ResetFolderNavigation()
    {
        _folderTrail.Clear();
        _folderHistory.Clear();
        FolderTree.RootNodes.Clear();
        _folderNodes.Clear();
        _historyPosition = 0;
        Search.Text = "";
        if (_index is not { } index)
        {
            RenderFolder();
            return;
        }
        var root = NewFolderNode(index.Root, (Indexes.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? index.Name);
        FolderTree.RootNodes.Add(root);
        MaterializeFolders(root);
        root.IsExpanded = true;
        _folderHistory.Add(index.Root);
        DisplayFolder(index.Root);
    }

    private TreeViewNode NewFolderNode(IndexEntry entry, string name)
    {
        var node = new TreeViewNode { Content = name, HasUnrealizedChildren = entry.Children.Any(child => child.IsFolder) };
        _folderNodes.Add(node, entry);
        return node;
    }

    private void MaterializeFolders(TreeViewNode node)
    {
        if (!node.HasUnrealizedChildren || !_folderNodes.TryGetValue(node, out var folder)) return;
        foreach (var child in folder.Children.Where(entry => entry.IsFolder)
                     .OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase))
            node.Children.Add(NewFolderNode(child, child.Name));
        node.HasUnrealizedChildren = false;
    }

    private void ExpandFolder(TreeView sender, TreeViewExpandingEventArgs args) => MaterializeFolders(args.Node);

    private void OpenTreeFolder(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        var node = args.InvokedItem as TreeViewNode ?? sender.SelectedNode;
        if (node is not null && _folderNodes.TryGetValue(node, out var entry)) NavigateTo(entry);
    }

    private void NavigateTo(IndexEntry entry)
    {
        if (_folderHistory.Count == 0) return;
        if (!ReferenceEquals(_folderHistory[_historyPosition], entry))
        {
            _folderHistory.RemoveRange(_historyPosition + 1, _folderHistory.Count - _historyPosition - 1);
            _folderHistory.Add(entry);
            _historyPosition++;
        }
        DisplayFolder(entry);
    }

    private void DisplayFolder(IndexEntry entry)
    {
        var current = _index!.Root;
        var node = FolderTree.RootNodes[0];
        _folderTrail.Clear();
        _folderTrail.Add(current);
        foreach (var part in entry.TapePath[1..].Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            MaterializeFolders(node);
            node.IsExpanded = true;
            node = node.Children.First(child => _folderNodes[child].Name == part);
            current = _folderNodes[node];
            _folderTrail.Add(current);
        }
        FolderTree.SelectedNode = node;
        Search.Text = "";
        RenderFolder();
    }

    private void GoBack(object sender, RoutedEventArgs args)
    {
        if (Search.Text.Length > 0) { Search.Text = ""; RenderFolder(); }
        else if (_historyPosition > 0) DisplayFolder(_folderHistory[--_historyPosition]);
    }

    private void GoForward(object sender, RoutedEventArgs args)
    {
        if (_historyPosition + 1 < _folderHistory.Count) DisplayFolder(_folderHistory[++_historyPosition]);
    }

    private void GoUp(object sender, RoutedEventArgs args)
    {
        if (Search.Text.Length > 0) { Search.Text = ""; RenderFolder(); }
        else if (_folderTrail.Count > 1) NavigateTo(_folderTrail[^2]);
    }

    private void OpenBreadcrumb(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Index >= 0 && args.Index < _folderTrail.Count) NavigateTo(_folderTrail[args.Index]);
    }

    private void SearchChanged(object sender, TextChangedEventArgs args)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void SortFiles(object sender, RoutedEventArgs args)
    {
        var column = int.Parse((string)((Button)sender).Tag, System.Globalization.CultureInfo.InvariantCulture);
        _descending = column == _fileSort && !_descending;
        _fileSort = column;
        RenderFolder(preserveSelection: true);
    }

    private void RenderFolder(bool preserveSelection = false)
    {
        _searchTimer.Stop();
        var query = Search.Text.Trim();
        BackButton.IsEnabled = _historyPosition > 0 || query.Length != 0;
        ForwardButton.IsEnabled = _historyPosition + 1 < _folderHistory.Count && query.Length == 0;
        UpButton.IsEnabled = _folderTrail.Count > 1 || query.Length != 0;
        Address.ItemsSource = _folderTrail.Count == 0 ? new[] { L("Archives") } : _folderTrail
            .Select((folder, i) => i == 0 ? (string)FolderTree.RootNodes[0].Content : folder.Name)
            .Concat(query.Length == 0 ? [] : [L("Search results")]).ToArray();

        IEnumerable<IndexEntry> items = _index is null ? [] : query.Length == 0 ? _folderTrail[^1].Children :
            _index.Entries.Where(entry => entry.TapePath.Contains(query, StringComparison.OrdinalIgnoreCase));
        var groups = items.OrderBy(entry => !entry.IsFolder);
        var names = StringComparer.CurrentCultureIgnoreCase;
        var ordered = _fileSort switch
        {
            1 => _descending ? groups.ThenByDescending(e => e.ModifiedUtc) : groups.ThenBy(e => e.ModifiedUtc),
            2 => _descending ? groups.ThenByDescending(e => e.DisplayType, names) : groups.ThenBy(e => e.DisplayType, names),
            3 => _descending ? groups.ThenByDescending(e => e.Size) : groups.ThenBy(e => e.Size),
            _ => _descending ? groups.ThenByDescending(e => e.Name, names) : groups.ThenBy(e => e.Name, names)
        };
        var rows = ordered.ThenBy(e => e.Name, names).ThenBy(e => e.TapePath, StringComparer.Ordinal).ToArray();
        var selected = preserveSelection ? Entries.SelectedItems.OfType<IndexEntry>().ToArray() : [];
        Entries.ItemsSource = rows;
        foreach (var item in selected) Entries.SelectedItems.Add(item);
        FileEmpty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        FileEmptyText.Text = L(_index is null ? "EmptyLibrary" : query.Length == 0 ? "This folder is empty." : "No files match your search.");
        NameSort.Content = ColumnLabel("Name", 0);
        DateSort.Content = ColumnLabel("Date modified", 1);
        TypeSort.Content = ColumnLabel("Type", 2);
        SizeSort.Content = ColumnLabel("Size", 3);
        RefreshSelection();
    }

    private string ColumnLabel(string label, int index) => L(label) + (_fileSort == index ? (_descending ? "  ▾" : "  ▴") : "");

    private void OpenFolder(object sender, DoubleTappedRoutedEventArgs args) => OpenEntry(args.OriginalSource as DependencyObject);

    private void EntryKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter && OpenEntry(args.OriginalSource as DependencyObject)) args.Handled = true;
    }

    private bool OpenEntry(DependencyObject? source)
    {
        while (source is not null and not ListViewItem) source = VisualTreeHelper.GetParent(source);
        if (source is not ListViewItem { Content: IndexEntry { IsFolder: true } entry }) return false;
        NavigateTo(entry);
        return true;
    }
}
