using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace LTEXP.Desktop;

public sealed partial class PrototypeWindow
{
    private sealed record FileGesture(Pointer Pointer, Point Start, ListView List, ListViewItem? Origin,
        PreviewFileRow[] Rows, VirtualKeyModifiers Modifiers)
    {
        public bool Active { get; set; }
        public bool IsMarquee => Origin is null;
    }

    private FileGesture? _fileGesture;

    private void InitializeFileGestures()
    {
        FilesPage.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(BeginFileGesture), true);
        FilesPage.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(TrackFileGesture), true);
        FilesPage.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(EndFileGesture), true);
        FilesPage.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(CancelFileGesture), true);
        FilesPage.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(LoseFileCapture), true);
        FilesPage.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(CancelWithEscape), true);
    }

    private void BeginFileGesture(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(FilesPage);
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse || !point.Properties.IsLeftButtonPressed ||
            point.Properties.IsRightButtonPressed || _fileGesture is not null) return;

        if (Ancestor<ButtonBase>(args.OriginalSource as DependencyObject) is not null) return;

        var list = ListAt(point.Position);
        if (list is null || Ancestor<ScrollBar>(args.OriginalSource as DependencyObject) is not null) return;
        var hit = RowAt(list, args.GetCurrentPoint(list).Position);
        var selection = list.SelectedItems.OfType<PreviewFileRow>().Where(entry => !entry.IsPlaceholder && !entry.IsMergedGroup).ToArray();
        if (hit?.Content is PreviewFileRow row)
        {
            if (row.IsPlaceholder || row.IsMergedGroup || row.File.PendingChange != PreviewChange.None || !CanStage(list == SourceFiles)) return;
            selection = selection.Contains(row)
                ? selection.Where(entry => !entry.IsPlaceholder && !entry.IsMergedGroup && entry.File.PendingChange == PreviewChange.None).ToArray() : [row];
        }
        else
        {
            list.Focus(FocusState.Pointer);
        }
        _fileGesture = new(args.Pointer, point.Position, list, hit, selection, args.KeyModifiers);
    }

    private void TrackFileGesture(object sender, PointerRoutedEventArgs args)
    {
        if (_fileGesture is not { } gesture || gesture.Pointer.PointerId != args.Pointer.PointerId) return;
        var point = args.GetCurrentPoint(FilesPage);
        if (!point.Properties.IsLeftButtonPressed) { ClearFileGesture(); return; }
        if (!gesture.Active)
        {
            if (Math.Abs(point.Position.X - gesture.Start.X) < 5 && Math.Abs(point.Position.Y - gesture.Start.Y) < 5) return;
            gesture.Origin?.ReleasePointerCapture(args.Pointer);
            if (!FilesPage.CapturePointer(args.Pointer)) { ClearFileGesture(); return; }
            gesture.Active = true;
            DragLayer.Visibility = Visibility.Visible;
        }
        if (gesture.IsMarquee) UpdateMarquee(gesture, point.Position);
        else UpdateCopyBadge(gesture, point.Position);
        args.Handled = true;
    }

    private void UpdateMarquee(FileGesture gesture, Point position)
    {
        var viewport = BoundsIn(gesture.List, FilesPage);
        var rectangle = Intersect(RectBetween(gesture.Start, position), viewport);
        PlaceOverlay(DragMarquee, rectangle);
        var desired = new HashSet<PreviewFileRow>();
        if ((gesture.Modifiers & (VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)) != 0)
            desired.UnionWith(gesture.Rows);
        foreach (var item in RealizedRows(gesture.List))
        {
            var row = (PreviewFileRow)item.Content;
            if (row.IsPlaceholder || row.IsMergedGroup) continue;
            var overlap = Intersect(rectangle, BoundsIn(item, FilesPage));
            if (overlap.Width <= 0 || overlap.Height <= 0) continue;
            if ((gesture.Modifiers & VirtualKeyModifiers.Control) != 0 && desired.Contains(row)) desired.Remove(row);
            else desired.Add(row);
        }
        var current = gesture.List.SelectedItems.OfType<PreviewFileRow>().ToArray();
        if (desired.SetEquals(current)) return;
        _refreshingRows = true;
        try
        {
            foreach (var item in current.Where(item => !desired.Contains(item))) gesture.List.SelectedItems.Remove(item);
            foreach (var item in desired.Where(item => !current.Contains(item))) gesture.List.SelectedItems.Add(item);
        }
        finally { _refreshingRows = false; }
        _detailsList = gesture.List;
        RefreshItemDetails();
    }

    private void UpdateCopyBadge(FileGesture gesture, Point position)
    {
        bool backup = gesture.List == SourceFiles;
        var list = backup ? TapeFiles : SourceFiles;
        var relative = FilesPage.TransformToVisual(list).TransformPoint(position);
        bool canDrop = TryGetDrop(list, relative, backup, out var target);
        DragName.Text = gesture.Rows.Length == 1 ? gesture.Rows[0].Name : F("{0} items", gesture.Rows.Length);
        if (canDrop)
        {
            var targetRow = target?.Content as PreviewFileRow;
            var liveWarning = PreviewDuplicateHint(backup, gesture.Rows, targetRow);
            if (liveWarning is not null)
            {
                DragHint.Text = liveWarning;
                var warnBrush = NameForegroundBrush(NameTone.Diff);
                DragBadge.BorderBrush = warnBrush;
                DragTarget.BorderBrush = warnBrush;
            }
            else
            {
                var folder = targetRow?.File;
                var path = backup ? _tapePath : _sourcePath;
                char separator = backup ? '/' : '\\';
                var location = Location(path, separator);
                if (folder is not null && targetRow is not null)
                {
                    if (targetRow.RelativeParents.Length > 0)
                        location += separator + string.Join(separator, targetRow.RelativeParents);
                    location += separator + folder.Name;
                }
                else if (gesture.Rows.Length == 1 && gesture.Rows[0].RelativeParents.Length > 0)
                {
                    location += separator + string.Join(separator, gesture.Rows[0].RelativeParents);
                }
                DragHint.Text = _live && backup ? L("Queue a new backup batch") : F("Copy to {0}", location);
                var accent = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
                DragBadge.BorderBrush = accent;
                DragTarget.BorderBrush = accent;
            }
            PlaceOverlay(DragTarget, Intersect(BoundsIn(target is null ? list : target, FilesPage), BoundsIn(list, FilesPage)));
        }
        else
        {
            DragTarget.Visibility = Visibility.Collapsed;
            DragBadge.BorderBrush = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
            DragHint.Text = L(Within(list, relative) ? "Cannot copy here" : "Drag to the opposite list");
        }
        DragBadge.Visibility = Visibility.Visible;
        DragBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(DragBadge, Math.Clamp(position.X + 14, 0, Math.Max(0, FilesPage.ActualWidth - DragBadge.DesiredSize.Width)));
        Canvas.SetTop(DragBadge, Math.Clamp(position.Y + 16, 0, Math.Max(0, FilesPage.ActualHeight - DragBadge.DesiredSize.Height)));
    }

    private void EndFileGesture(object sender, PointerRoutedEventArgs args)
    {
        if (_fileGesture is not { } gesture || gesture.Pointer.PointerId != args.Pointer.PointerId) return;
        if (!gesture.Active)
        {
            if (gesture.IsMarquee && gesture.Modifiers == VirtualKeyModifiers.None)
                gesture.List.SelectedItems.Clear();
            ClearFileGesture();
            return;
        }
        args.Handled = true;
        if (gesture.IsMarquee)
        {
            UpdateMarquee(gesture, args.GetCurrentPoint(FilesPage).Position);
            ClearFileGesture();
            return;
        }
        bool backup = gesture.List == SourceFiles;
        var list = backup ? TapeFiles : SourceFiles;
        var position = args.GetCurrentPoint(list).Position;
        ClearFileGesture();
        if (TryGetDrop(list, position, backup, out var target))
            Stage(backup, gesture.Rows, target?.Content as PreviewFileRow);
    }

    private void CancelFileGesture(object sender, PointerRoutedEventArgs args)
    {
        if (_fileGesture?.Pointer.PointerId == args.Pointer.PointerId) ClearFileGesture();
    }

    private void LoseFileCapture(object sender, PointerRoutedEventArgs args)
    {
        if (ReferenceEquals(sender, args.OriginalSource)) CancelFileGesture(sender, args);
    }

    private void CancelWithEscape(object sender, KeyRoutedEventArgs args)
    {
        if (_fileGesture is not { } gesture || args.Key != VirtualKey.Escape) return;
        ClearFileGesture();
        if (gesture.IsMarquee && gesture.Active)
        {
            gesture.List.SelectedItems.Clear();
            foreach (var row in gesture.Rows) gesture.List.SelectedItems.Add(row);
        }
        args.Handled = true;
    }

    private void ClearFileGesture()
    {
        var gesture = _fileGesture;
        _fileGesture = null;
        DragLayer.Visibility = DragBadge.Visibility = DragTarget.Visibility = DragMarquee.Visibility = Visibility.Collapsed;
        if (gesture?.Active == true) FilesPage.ReleasePointerCapture(gesture.Pointer);
    }

    private ListView? ListAt(Point position)
    {
        if (BoundsIn(SourceFiles, FilesPage).Contains(position)) return SourceFiles;
        if (BoundsIn(TapeFiles, FilesPage).Contains(position)) return TapeFiles;
        return null;
    }

    private static T? Ancestor<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null && element is not T) element = VisualTreeHelper.GetParent(element);
        return element as T;
    }

    private static bool Within(FrameworkElement element, Point point) =>
        new Rect(0, 0, element.ActualWidth, element.ActualHeight).Contains(point);

    private static IEnumerable<ListViewItem> RealizedRows(ListView list) => list.ItemsPanelRoot is Panel panel
        ? panel.Children.OfType<ListViewItem>().Where(item => item.Content is PreviewFileRow { IsPlaceholder: false, IsMergedGroup: false }) : [];

    private bool TryGetDrop(ListView list, Point position, bool backup, out ListViewItem? folder)
    {
        folder = null;
        if (!Within(list, position) || !CanStage(backup)) return false;
        if (RowAt(list, position) is { Content: PreviewFileRow { IsPlaceholder: false, IsMergedGroup: false, File.IsFolder: true } row } target)
        {
            if (row.File.PendingChange != PreviewChange.None) return false;
            folder = target;
        }
        return true;
    }

    private static ListViewItem? RowAt(ListView list, Point position) => Within(list, position)
        ? RealizedRows(list).FirstOrDefault(item => BoundsIn(item, list).Contains(position)) : null;

    private static Rect BoundsIn(FrameworkElement element, UIElement relativeTo) =>
        element.TransformToVisual(relativeTo).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    private static Rect RectBetween(Point first, Point last) => new(Math.Min(first.X, last.X), Math.Min(first.Y, last.Y),
        Math.Abs(first.X - last.X), Math.Abs(first.Y - last.Y));

    private static Rect Intersect(Rect first, Rect second)
    {
        double x = Math.Max(first.X, second.X);
        double y = Math.Max(first.Y, second.Y);
        return new(x, y, Math.Max(0, Math.Min(first.Right, second.Right) - x), Math.Max(0, Math.Min(first.Bottom, second.Bottom) - y));
    }

    private static void PlaceOverlay(FrameworkElement element, Rect bounds)
    {
        element.Width = bounds.Width;
        element.Height = bounds.Height;
        Canvas.SetLeft(element, bounds.X);
        Canvas.SetTop(element, bounds.Y);
        element.Visibility = Visibility.Visible;
    }
}
