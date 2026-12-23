using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace LTEXP.Desktop;

public sealed partial class PrototypeWindow
{
    private sealed record CapacitySlice(int Start, int Length, Canvas Canvas);
    private sealed record CapacityMarker(int Offset, int Length, Border Border);

    private readonly AccessibilitySettings _highContrast = new();
    private readonly UISettings _uiSettings = new();
    private readonly List<CapacitySlice> _capacitySlices = [];
    private PreviewFile? _hoveredTapeFile;
    private Storyboard? _hoverPulse;

    private void InitializeCapacityHover()
    {
        TapeFiles.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(TrackCapacityHover), true);
        TapeFiles.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(ExitCapacityHover), true);
    }

    private void TrackCapacityHover(object sender, PointerRoutedEventArgs args)
    {
        var row = RowAt(TapeFiles, args.GetCurrentPoint(TapeFiles).Position)?.Content as PreviewFileRow;
        var target = row is { IsPlaceholder: false } ? row.File : null;
        if (!ReferenceEquals(_hoveredTapeFile, target)) ShowCapacityHover(target);
    }

    private void ExitCapacityHover(object sender, PointerRoutedEventArgs args)
    {
        if (ReferenceEquals(args.OriginalSource, TapeFiles) || !Within(TapeFiles, args.GetCurrentPoint(TapeFiles).Position))
            ClearCapacityHover();
    }

    private void ClearCapacityHover() => ShowCapacityHover(null);

    private void ResetCapacityMarkers()
    {
        _hoverPulse?.Stop();
        _hoverPulse = null;
        foreach (var slice in _capacitySlices) slice.Canvas.Children.Clear();
        _capacitySlices.Clear();
    }

    private void ShowCapacityHover(PreviewFile? file)
    {
        if (_live) { ShowLiveCapacityHover(file); return; }
        _hoverPulse?.Stop();
        _hoverPulse = null;
        foreach (var slice in _capacitySlices) slice.Canvas.Children.Clear();
        _hoveredTapeFile = file;
        if (file is null)
        {
            CapacityHoverText.Text = L("Hover over a tape item to see its recorded positions.");
            ToolTipService.SetToolTip(CapacityHoverText, null);
            return;
        }

        var spans = TapeSpans(file, includeQueued: false).Distinct().OrderBy(span => span.StartBlock).ToArray();
        if (spans.Length == 0)
        {
            CapacityHoverText.Text = L("No recorded tape blocks");
            ToolTipService.SetToolTip(CapacityHoverText, null);
            return;
        }
        var positions = spans.Select(span =>
        {
            var (pStart, pEnd, fwd) = PhysicalSpanFraction(span);
            string dir = L(fwd ? "Forward movement" : "Reverse movement");
            return F("{0} · pass {1} · {2} (blocks {3}–{4})", dir, span.Region + 1, FormatPhysicalPercent(pStart, pEnd), span.StartBlock, span.EndBlock - 1);
        });
        string description = file.Name + " · " + string.Join("  /  ", positions);
        CapacityHoverText.Text = description;
        ToolTipService.SetToolTip(CapacityHoverText, description);

        bool animate = _uiSettings.AnimationsEnabled;
        var pulse = new Storyboard { RepeatBehavior = RepeatBehavior.Forever, AutoReverse = true };
        var highlight = new SolidColorBrush(Color.FromArgb(255, 24, 210, 244));
        foreach (var slice in _capacitySlices)
        {
            foreach (var span in spans)
            {
                int first = Math.Max(slice.Start, span.StartBlock);
                int last = Math.Min(slice.Start + slice.Length, span.EndBlock);
                if (first >= last) continue;
                var indicator = new Border { Background = highlight, IsHitTestVisible = false };
                indicator.Tag = new CapacityMarker(first - slice.Start, last - first, indicator);
                slice.Canvas.Children.Add(indicator);
                if (animate)
                {
                    var animation = new DoubleAnimation { From = 1, To = 0.32, Duration = new Duration(TimeSpan.FromMilliseconds(650)) };
                    Storyboard.SetTarget(animation, indicator);
                    Storyboard.SetTargetProperty(animation, "Opacity");
                    pulse.Children.Add(animation);
                }
            }
            PositionCapacityMarkers(slice);
        }
        if (pulse.Children.Count > 0)
        {
            _hoverPulse = pulse;
            pulse.Begin();
        }
    }

    private static void PositionCapacityMarkers(CapacitySlice slice)
    {
        double width = slice.Canvas.ActualWidth;
        foreach (var indicator in slice.Canvas.Children.OfType<Border>())
        {
            if (indicator.Tag is not CapacityMarker marker) continue;
            double left = width * marker.Offset / slice.Length;
            double length = width * marker.Length / slice.Length;
            double visibleWidth = Math.Min(width, Math.Max(3, length));
            Canvas.SetLeft(marker.Border, Math.Clamp(left, 0, Math.Max(0, width - visibleWidth)));
            marker.Border.Width = visibleWidth;
            marker.Border.Height = slice.Canvas.ActualHeight;
        }
    }
}
