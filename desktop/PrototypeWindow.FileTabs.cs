using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LTEXP.Desktop;

public sealed partial class PrototypeWindow
{
    private sealed class FileTabState
    {
        public List<PreviewFile> SourcePath { get; } = [];
        public List<PreviewFile> TapePath { get; } = [];
        public TapeIndex Index { get; set; } = null!;
        public string[] SourceSelection { get; set; } = [];
        public string[] TapeSelection { get; set; } = [];
        public bool? DetailsOnTape { get; set; }
        public TabViewItem Header { get; set; } = null!;
    }

    private FileTabState _activeFileTab = new();

    private void CreateFileTab(FileTabState state)
    {
        var tab = new TabViewItem { Tag = state, IconSource = new FontIconSource { Glyph = "\uE8B7" } };
        state.Header = tab;
        FileTabs.TabItems.Add(tab);
        RefreshTabCloseButtons();
        FileTabs.SelectedItem = tab;
        RefreshTabHeader();
    }

    private void AddFileTab(TabView sender, object args)
    {
        var state = new FileTabState { Index = _visibleIndex };
        state.SourcePath.AddRange(_sourcePath);
        state.TapePath.AddRange(_tapePath);
        CreateFileTab(state);
    }

    private void CloseFileTab(TabView sender, TabViewTabCloseRequestedEventArgs args)
    {
        int index = sender.TabItems.IndexOf(args.Tab);
        if (sender.TabItems.Count <= 1 || index < 0) return;
        if (ReferenceEquals(_activeFileTab.Header, args.Tab))
            sender.SelectedItem = sender.TabItems[index > 0 ? index - 1 : index + 1];
        sender.TabItems.Remove(args.Tab);
        RefreshTabCloseButtons();
    }

    private void SelectFileTab(object sender, SelectionChangedEventArgs args)
    {
        if (FileTabs.SelectedItem is not TabViewItem { Tag: FileTabState selected } || ReferenceEquals(_activeFileTab, selected)) return;
        ClearFileGesture();
        _activeFileTab.SourceSelection = SelectedKeys(SourceFiles);
        _activeFileTab.TapeSelection = SelectedKeys(TapeFiles);
        _activeFileTab.DetailsOnTape = _detailsList is null ? null : _detailsList == TapeFiles;
        _activeFileTab = selected;
        if (!_tapeIndexes.Contains(_visibleIndex))
        {
            ShowTapeIndex(_currentIndex);
            selected.TapeSelection = [];
        }
        _detailsList = selected.DetailsOnTape switch { true => TapeFiles, false => SourceFiles, null => null };
        RefreshFileLists(selected);
    }

    private void RefreshTabCloseButtons()
    {
        foreach (var tab in FileTabs.TabItems.OfType<TabViewItem>()) tab.IsClosable = FileTabs.TabItems.Count > 1;
    }

    private void RefreshTabHeader()
    {
        if (_activeFileTab.Header is not { } tab) return;
        tab.Header = _tapePath.Count > 2 || _visibleIndex != _currentIndex
            ? F("{0} / {1}", _sourcePath[^1].Name, _tapePath[^1].Name) : _sourcePath[^1].Name;
        ToolTipService.SetToolTip(tab, F("{0}  ↔  {1}", SourceAddress.Text, TapeAddress.Text));
    }

    private static string[] SelectedKeys(ListView list) => list.SelectedItems.OfType<PreviewFileRow>()
        .Where(row => !row.IsPlaceholder).Select(row => row.SelectionKey).ToArray();

    private enum StatusTone { Muted, Green, Blue, Violet, Amber }
    private sealed record StatusPart(string Label, StatusTone Tone, TapeMatch[]? Matches = null,
        string? TargetSerial = null, string? Tooltip = null, bool IsDiffTag = false);

    private IReadOnlyList<StatusPart> BackupStatus(PreviewFile entry)
    {
        if (_live) return LiveBackupStatus(entry);
        var matches = FindTapeMatches(entry).ToArray();
        if (matches.Length == 0)
            return [new("Not backed up", StatusTone.Muted)];

        var activeIndex = HasActiveLtfsCartridge ? _currentIndex : null;
        List<StatusPart> locationLabels = [];

        if (activeIndex is not null)
        {
            var onThis = matches.Where(m => m.Index == activeIndex).ToArray();
            if (onThis.Length > 0) locationLabels.Add(new("On this tape", StatusTone.Green, onThis, Tooltip: FormatMatchPaths(onThis)));

            var onOther = matches.Where(m => m.Index != activeIndex && m.Index.Batch == activeIndex.Batch).ToArray();
            if (onOther.Length > 0) locationLabels.Add(new("On other tapes", StatusTone.Blue, onOther, Tooltip: FormatMatchPaths(onOther)));

            var otherBatch = matches.Where(m => m.Index.Batch != activeIndex.Batch).ToArray();
            if (otherBatch.Length > 0) locationLabels.Add(new("In another batch", StatusTone.Violet, otherBatch, Tooltip: FormatMatchPaths(otherBatch)));
        }
        else
        {
            var primaryBatch = _currentIndex?.Batch;
            var sameBatch = matches.Where(m => m.Index.Batch == primaryBatch).ToArray();
            if (sameBatch.Length > 0) locationLabels.Add(new("On other tapes", StatusTone.Blue, sameBatch, Tooltip: FormatMatchPaths(sameBatch)));

            var otherBatch = matches.Where(m => m.Index.Batch != primaryBatch).ToArray();
            if (otherBatch.Length > 0) locationLabels.Add(new("In another batch", StatusTone.Violet, otherBatch, Tooltip: FormatMatchPaths(otherBatch)));
        }

        if (locationLabels.Count == 0) return [new("Not backed up", StatusTone.Muted)];

        var visibleLabels = IsShowAllTags ? locationLabels : [locationLabels[0]];
        var baseline = locationLabels[0].Matches![0].Path[^1];
        var changes = DetectSourceChanges(entry, baseline).ToArray();
        if (changes.Length > 0)
        {
            string tip = string.Join("\n", changes.Take(6));
            if (changes.Length > 6) tip += "\n" + F("… {0} more", changes.Length - 6);
            visibleLabels.Add(new("Modified", StatusTone.Amber, Tooltip: tip, IsDiffTag: true));
        }

        return visibleLabels;
    }

    private static string FormatMatchPaths(TapeMatch[] matches) =>
        string.Join("\n", matches.Select(m => $"{m.Index.Serial} · {string.Join('/', m.Path.Select(e => e.Name))}"));

    private TapeMatch? PrimaryMatch(PreviewFile entry)
    {
        var matches = FindTapeMatches(entry).ToArray();
        if (matches.Length == 0) return null;
        var activeIndex = HasActiveLtfsCartridge ? _currentIndex : null;
        return (activeIndex is not null ? matches.FirstOrDefault(m => m.Index == activeIndex) : null)
            ?? matches.FirstOrDefault(m => m.Index.Batch == _currentIndex?.Batch)
            ?? matches[0];
    }

    private string[] GetSourceChangesForDetails(PreviewFile entry) =>
        PrimaryMatch(entry) is { } primary ? DetectSourceChanges(entry, primary.Path[^1]).ToArray() : [];

    private PreviewFile? FindSourceByKey(string? sourceKey) =>
        sourceKey is null ? null : EnumerateFiles(_sourceDriveRoot).FirstOrDefault(entry => entry.SourceKey == sourceKey);

    private bool IsFullNodeInCurrentBatch(TapeIndex index, PreviewFile node) =>
        index.Batch == _currentIndex.Batch
        && node.PendingChange == PreviewChange.None
        && node.Package is not null
        && !node.HasIncremental
        && DependencySerials(node).Length == 0;

    private NameTone SourceNameTone(PreviewFile entry)
    {
        if (_live) return LiveBackupStatus(entry).Any(part => part.IsDiffTag) ? NameTone.Diff : NameTone.Default;
        var matches = FindTapeMatches(entry).ToArray();
        if (matches.Length == 0) return NameTone.Default;
        var baseline = PrimaryMatch(entry)!.Path[^1];
        if (DetectSourceChanges(entry, baseline).Any()) return NameTone.Diff;
        return matches.Any(m => IsFullNodeInCurrentBatch(m.Index, m.Path[^1]))
            ? NameTone.CurrentBatchFull
            : NameTone.Default;
    }

    private NameTone TapeNameTone(PreviewFile tapeFile)
    {
        if (_live) return NameTone.Default;
        var sourceMatch = FindSourceByKey(tapeFile.SourceKey);
        if (sourceMatch is not null && DetectSourceChanges(sourceMatch, tapeFile).Any())
            return NameTone.Diff;
        if (IsFullNodeInCurrentBatch(_visibleIndex, tapeFile))
            return NameTone.CurrentBatchFull;
        if (sourceMatch is not null && FindTapeMatches(sourceMatch).Any(m => IsFullNodeInCurrentBatch(m.Index, m.Path[^1])))
            return NameTone.CurrentBatchFull;
        return NameTone.Default;
    }

    private Brush NameForegroundBrush(NameTone tone)
    {
        if (tone == NameTone.Default || _highContrast.HighContrast)
            return (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        var color = tone switch
        {
            NameTone.Diff => dark ? Color.FromArgb(255, 245, 214, 123) : Color.FromArgb(255, 194, 134, 14),
            NameTone.CurrentBatchFull => dark ? Color.FromArgb(255, 114, 212, 152) : Color.FromArgb(255, 22, 125, 68),
            _ => Color.FromArgb(255, 0, 0, 0)
        };
        return new SolidColorBrush(color);
    }

    private IEnumerable<string> DetectSourceChanges(PreviewFile source, PreviewFile backedUp)
    {
        if (!source.IsFolder)
        {
            if (source.SourceKey != backedUp.SourceKey || source.Revision != backedUp.Revision || source.Size != backedUp.Size)
            {
                string detail = source.Size != backedUp.Size
                    ? F("{0} ({1} → {2})", source.Name, backedUp.Size, source.Size)
                    : F("{0} (modified)", source.Name);
                yield return detail;
            }
            yield break;
        }

        foreach (var child in source.Children ?? [])
        {
            var existing = backedUp.Children?.Find(entry => entry.Name == child.Name);
            if (existing is null)
            {
                yield return F("{0} (not on tape)", child.Name);
                continue;
            }
            if (existing.IsFolder != child.IsFolder)
            {
                yield return F("{0} (modified)", child.Name);
                continue;
            }
            foreach (var nested in DetectSourceChanges(child, existing))
                yield return nested;
        }
    }

    private IReadOnlyList<StatusPart> TapeVersion(PreviewFile file, string[] dependencies)
    {
        if (_live)
        {
            List<StatusPart> parts = [new(file.LiveMode switch
            {
                LTEXP.Archive.Planning.BackupMode.Incremental => "Incremental version",
                LTEXP.Archive.Planning.BackupMode.Differential => "Differential backup",
                _ => "Full"
            }, file.HasIncremental ? StatusTone.Violet : StatusTone.Green)];
            if (dependencies.Length > 0)
                parts.Add(new("Cross-tape dependency", StatusTone.Amber, Tooltip: F("Required tape: {0}", string.Join(", ", dependencies))));
            return parts;
        }
        if (file.Package is null) return [];
        List<StatusPart> labels = [];
        if (IsShowAllTags) labels.Add(new("Full", StatusTone.Green));
        if (file.HasIncremental) labels.Add(new("Incremental version", StatusTone.Violet));
        if (dependencies.Length > 0)
            labels.Add(new("Cross-tape dependency", StatusTone.Amber, TargetSerial: dependencies[0],
                Tooltip: F("Required tape: {0}", string.Join(", ", dependencies))));
        return labels;
    }

    private string[] DependencySerials(PreviewFile file) => _live
        ? LiveVolumes(file).Where(volume => volume.ToString("D") != _visibleIndex.Serial).Select(volume => volume.ToString("D")).ToArray()
        : TapeDependencies(file).Distinct(StringComparer.Ordinal).ToArray();

    private IEnumerable<string> TapeDependencies(PreviewFile file)
    {
        if (file.DependencyTapeSerial is { } serial) yield return serial;
        foreach (var dependency in VisibleChildren(file, tape: true).SelectMany(TapeDependencies))
            yield return dependency;
    }

    private static IEnumerable<PreviewFile> EnumerateFiles(PreviewFile file)
    {
        yield return file;
        if (file.Children is { } children)
            foreach (var child in children.SelectMany(EnumerateFiles)) yield return child;
    }

    private static string StatusDescription(IReadOnlyList<StatusPart> status, string[] dependencies)
    {
        string text = string.Join(" · ", status.Select(part => L(part.Label)));
        return dependencies.Length == 0 ? text : text + "\n" + F("Required tape: {0}", string.Join(", ", dependencies));
    }

    private UIElement StatusElement(IReadOnlyList<StatusPart> status, PreviewFile file, string[] relativeParents,
        string expandKey, bool tape)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        foreach (var part in status)
        {
            var (fg, bg, border) = ToneColors(part.Tone);
            bool clickable = (!tape && (part.Matches is { Length: > 0 } || part.IsDiffTag))
                || (tape && part.TargetSerial is not null);
            var label = new TextBlock
            {
                Text = L(part.Label),
                FontSize = 11,
                FontWeight = part.Tone == StatusTone.Muted ? Microsoft.UI.Text.FontWeights.Normal : Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = fg
            };

            if (!clickable)
            {
                if (part.Tone == StatusTone.Muted)
                {
                    panel.Children.Add(new TextBlock { Text = L(part.Label), FontSize = 12, Foreground = fg, VerticalAlignment = VerticalAlignment.Center });
                }
                else
                {
                    panel.Children.Add(new Border
                    {
                        Background = bg,
                        BorderBrush = border,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(10),
                        Padding = new Thickness(7, 1, 7, 1),
                        Child = label
                    });
                }
                continue;
            }

            var button = new Button
            {
                Content = label,
                Background = bg,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(7, 1, 7, 1),
                MinHeight = 0,
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(button, L(part.Label));
            if (!string.IsNullOrEmpty(part.Tooltip))
                ToolTipService.SetToolTip(button, part.Tooltip);

            if (!tape && part.Matches is { Length: > 0 } matches)
            {
                button.Click += (_, _) =>
                {
                    if (matches.Length == 1)
                    {
                        JumpToTape(matches[0]);
                        return;
                    }
                    var flyout = new MenuFlyout();
                    foreach (var match in matches)
                    {
                        var item = new MenuFlyoutItem { Text = $"{match.Index.Serial} · {string.Join('/', match.Path.Select(entry => entry.Name))}" };
                        item.Click += (_, _) => JumpToTape(match);
                        flyout.Items.Add(item);
                    }
                    flyout.ShowAt(button);
                };
            }
            else if (!tape && part.IsDiffTag)
            {
                button.Click += (_, _) => StageIncrementalFromTag(file, relativeParents);
            }
            else if (tape && part.TargetSerial is { } targetSerial)
            {
                button.Click += (_, _) => JumpToTapeSerial(targetSerial, file);
            }

            panel.Children.Add(button);
        }
        return panel;
    }

    private UIElement EllipsisStatusElement(string groupKey, int hiddenCount, string[] hiddenNames)
    {
        var (fg, bg, border) = ToneColors(StatusTone.Muted);
        var label = new TextBlock
        {
            Text = F("Expand {0}", hiddenCount),
            FontSize = 11,
            Foreground = fg
        };
        var button = new Button
        {
            Content = label,
            Background = bg,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(7, 1, 7, 1),
            MinHeight = 0,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(button, label.Text);
        string tip = string.Join("\n", hiddenNames.Take(10));
        if (hiddenNames.Length > 10) tip += "\n" + F("… {0} more", hiddenNames.Length - 10);
        if (!string.IsNullOrEmpty(tip)) ToolTipService.SetToolTip(button, tip);
        button.Click += (_, _) => ExpandMergedGroup(groupKey);
        return button;
    }

    private static bool HasExactTreeMatch(PreviewFile source, PreviewFile tape)
    {
        if (source.IsFolder != tape.IsFolder) return false;
        if (!source.IsFolder)
            return source.SourceKey == tape.SourceKey && source.Revision == tape.Revision && source.Size == tape.Size;
        var srcChildren = source.Children ?? [];
        var tapeChildren = tape.Children ?? [];
        if (srcChildren.Count != tapeChildren.Count) return false;
        foreach (var sc in srcChildren)
        {
            var tc = tapeChildren.Find(entry => entry.Name == sc.Name);
            if (tc is null || !HasExactTreeMatch(sc, tc)) return false;
        }
        return true;
    }

    private Color FolderColor(int indentLevel)
    {
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        return (indentLevel % 4) switch
        {
            0 => dark ? Color.FromArgb(255, 229, 184, 92) : Color.FromArgb(255, 212, 154, 42),
            1 => dark ? Color.FromArgb(255, 124, 180, 232) : Color.FromArgb(255, 86, 152, 214),
            2 => dark ? Color.FromArgb(255, 118, 200, 182) : Color.FromArgb(255, 78, 168, 148),
            _ => dark ? Color.FromArgb(255, 176, 156, 232) : Color.FromArgb(255, 132, 112, 204)
        };
    }

    private Color FolderDisplayColor(PreviewFile? file, int indentLevel, bool isFolder, bool tape)
    {
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        if (!isFolder)
            return dark ? Color.FromArgb(255, 154, 165, 180) : Color.FromArgb(255, 108, 118, 132);

        if (file is not null)
        {
            if (!tape)
            {
                if (PrimaryMatch(file) is not { } match)
                    return dark ? Color.FromArgb(255, 228, 228, 231) : Color.FromArgb(255, 24, 24, 27);
                if (HasExactTreeMatch(file, match.Path[^1]))
                    return dark ? Color.FromArgb(255, 114, 212, 152) : Color.FromArgb(255, 22, 125, 68);
            }
            else if (FindSourceByKey(file.SourceKey) is { } sourceMatch && HasExactTreeMatch(sourceMatch, file))
            {
                return dark ? Color.FromArgb(255, 114, 212, 152) : Color.FromArgb(255, 22, 125, 68);
            }
        }

        return FolderColor(indentLevel);
    }

    private Brush GuideBrush(Color ownerColor)
    {
        if (_highContrast.HighContrast)
            return (Brush)Application.Current.Resources["SystemControlForegroundBaseMediumBrush"];
        byte alpha = Root.ActualTheme == ElementTheme.Dark ? (byte)150 : (byte)135;
        return new SolidColorBrush(Color.FromArgb(alpha, ownerColor.R, ownerColor.G, ownerColor.B));
    }

    private UIElement? BuildTreeGuides(int indentLevel, bool[] ancestorHasMore, bool hasMoreSiblings,
        bool isExpandedWithChildren, bool childHasExpander, Color[] ancestorColors, Color currentColor,
        bool isPlaceholder = false, bool isContinuationOnly = false)
    {
        if (indentLevel == 0 && (isPlaceholder || isContinuationOnly || !isExpandedWithChildren)) return null;

        var grid = new Grid
        {
            Width = (indentLevel + (!isPlaceholder && !isContinuationOnly && isExpandedWithChildren ? 1 : 0)) * 16 +
                    (isPlaceholder || isContinuationOnly || childHasExpander ? 0 : 14),
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Left,
            IsHitTestVisible = false
        };

        Color AncestorColor(int depth) => depth < ancestorColors.Length ? ancestorColors[depth] : FolderColor(depth);

        void AddLine(double x, double top, double width, double height, Brush brush) => grid.Children.Add(new Border
        {
            Width = width,
            Height = height,
            Background = brush,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = double.IsNaN(height) ? VerticalAlignment.Stretch : VerticalAlignment.Top,
            Margin = new Thickness(x, top, 0, 0)
        });

        for (int d = 0; d < indentLevel - 1; d++)
        {
            if (d < ancestorHasMore.Length && ancestorHasMore[d])
                AddLine(d * 16 + 8, 0, 1, double.NaN, GuideBrush(AncestorColor(d)));
        }

        if (isPlaceholder || isContinuationOnly)
        {
            if (indentLevel >= 1 && hasMoreSiblings)
                AddLine((indentLevel - 1) * 16 + 8, 0, 1, double.NaN, GuideBrush(AncestorColor(indentLevel - 1)));
            return grid.Children.Count == 0 ? null : grid;
        }

        if (indentLevel >= 1)
        {
            int x = (indentLevel - 1) * 16 + 8;
            var parentBrush = GuideBrush(AncestorColor(indentLevel - 1));
            AddLine(x, 0, 1, hasMoreSiblings ? double.NaN : 17, parentBrush);
            AddLine(x, 17, childHasExpander ? 7 : 19, 1, parentBrush);
        }

        if (isExpandedWithChildren)
            AddLine(indentLevel * 16 + 8, 25, 1, double.NaN, GuideBrush(currentColor));

        return grid;
    }

    private sealed record MergeDisplaySlot<T>(T? Item, bool IsEllipsis, string GroupKey, int HiddenCount,
        string[] HiddenNames, bool IsFolder, string Bucket);

    private List<MergeDisplaySlot<T>> CollapseSimilarRuns<T>(IReadOnlyList<T> items,
        Func<T, (bool IsFolder, string Name, bool CanMerge, string Bucket)> describe, string keyPrefix)
    {
        var result = new List<MergeDisplaySlot<T>>();
        int i = 0;
        while (i < items.Count)
        {
            var d = describe(items[i]);
            string? sig = d.CanMerge ? SimilarNameSignature(d.IsFolder, d.Name) : null;
            if (sig is null)
            {
                result.Add(new(items[i], false, "", 0, [], d.IsFolder, d.Bucket));
                i++;
                continue;
            }

            int j = i + 1;
            var groupNames = new List<string> { d.Name };
            while (j < items.Count)
            {
                var dj = describe(items[j]);
                if (!dj.CanMerge || dj.IsFolder != d.IsFolder || dj.Bucket != d.Bucket ||
                    SimilarNameSignature(dj.IsFolder, dj.Name) != sig)
                    break;
                groupNames.Add(dj.Name);
                j++;
            }

            int runLength = j - i;
            string groupKey = $"{keyPrefix}:{sig}:{d.Bucket}:{groupNames[0]}..{groupNames[^1]}";
            if (runLength < 5 || _expandedMergeGroups.Contains(groupKey))
            {
                for (int k = i; k < j; k++)
                    result.Add(new(items[k], false, "", 0, [], d.IsFolder, d.Bucket));
            }
            else
            {
                result.Add(new(items[i], false, "", 0, [], d.IsFolder, d.Bucket));
                result.Add(new(items[i + 1], false, "", 0, [], d.IsFolder, d.Bucket));
                result.Add(new(default, true, groupKey, runLength - 4, groupNames.Skip(2).Take(runLength - 4).ToArray(),
                    d.IsFolder, d.Bucket));
                result.Add(new(items[j - 2], false, "", 0, [], d.IsFolder, d.Bucket));
                result.Add(new(items[j - 1], false, "", 0, [], d.IsFolder, d.Bucket));
            }
            i = j;
        }
        return result;
    }

    private static string? SimilarNameSignature(bool isFolder, string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        string stem = isFolder ? name : Path.GetFileNameWithoutExtension(name);
        string ext = isFolder ? "" : Path.GetExtension(name).ToLowerInvariant();
        string pattern = Regex.Replace(stem, @"\d+", "#");
        return pattern == stem ? null : $"{(isFolder ? 'D' : 'F')}:{pattern.ToLowerInvariant()}:{ext}";
    }

    private static int NaturalCompare(string a, string b)
    {
        int ia = 0, ib = 0;
        var compareInfo = CultureInfo.CurrentCulture.CompareInfo;
        while (ia < a.Length && ib < b.Length)
        {
            if (char.IsAsciiDigit(a[ia]) && char.IsAsciiDigit(b[ib]))
            {
                int startA = ia, startB = ib;
                while (ia < a.Length && char.IsAsciiDigit(a[ia])) ia++;
                while (ib < b.Length && char.IsAsciiDigit(b[ib])) ib++;
                var sliceA = a.AsSpan(startA, ia - startA);
                var sliceB = b.AsSpan(startB, ib - startB);
                var trimA = sliceA.TrimStart('0');
                var trimB = sliceB.TrimStart('0');
                if (trimA.Length != trimB.Length) return trimA.Length.CompareTo(trimB.Length);
                int digitsCmp = trimA.SequenceCompareTo(trimB);
                if (digitsCmp != 0) return digitsCmp;
                if (sliceA.Length != sliceB.Length) return sliceA.Length.CompareTo(sliceB.Length);
            }
            else
            {
                int textA = ia, textB = ib;
                while (ia < a.Length && !char.IsAsciiDigit(a[ia])) ia++;
                while (ib < b.Length && !char.IsAsciiDigit(b[ib])) ib++;
                int textCmp = compareInfo.Compare(a, textA, ia - textA, b, textB, ib - textB, CompareOptions.IgnoreCase);
                if (textCmp != 0) return textCmp;
            }
        }
        return a.Length.CompareTo(b.Length);
    }

    private (Brush Foreground, Brush Background, Brush Border) ToneColors(StatusTone tone)
    {
        if (_highContrast.HighContrast)
        {
            var text = (Brush)Application.Current.Resources["SystemControlForegroundBaseHighBrush"];
            return (text, new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)), text);
        }
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        uint rgb = tone switch
        {
            StatusTone.Green => dark ? 0x80d4a1u : 0x16673bu,
            StatusTone.Blue => dark ? 0x8ec4ffu : 0x195fa4u,
            StatusTone.Violet => dark ? 0xd2afffu : 0x7544a0u,
            StatusTone.Amber => dark ? 0xffcd77u : 0x895500u,
            _ => dark ? 0xaeb7c4u : 0x56606du
        };
        byte r = (byte)(rgb >> 16), g = (byte)(rgb >> 8), b = (byte)rgb;
        return (
            new SolidColorBrush(Color.FromArgb(255, r, g, b)),
            new SolidColorBrush(Color.FromArgb((byte)(dark ? 42 : 24), r, g, b)),
            new SolidColorBrush(Color.FromArgb((byte)(dark ? 96 : 64), r, g, b))
        );
    }
}
