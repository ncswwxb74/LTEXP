using System.Text.Json;
using LTEXP.Archive.Planning;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;

namespace LTEXP.Desktop;

public sealed partial class PrototypeWindow
{
    private sealed record LiveExtent(char Partition, ulong StartBlock, long ByteOffset, long FileOffset, long ByteCount);
    private sealed record LiveTapeObject(string Path, long Length, LiveExtent[] Extents);
    private sealed record LiveTapeMap(Guid VolumeUuid, ulong Generation, long BlockSize, LiveTapeObject[] Files)
    {
        private Dictionary<string, LiveTapeObject>? _objects;
        public IReadOnlyDictionary<string, LiveTapeObject> Objects => _objects ??= Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
    }
    private readonly record struct LiveBlockRange(char Partition, ulong Start, ulong End);
    private LiveTapeMap? _livePositionMap;
    private PreviewFile? _liveHoverFile;
    private readonly Brush _liveRangeFill = new SolidColorBrush(Color.FromArgb(255, 38, 117, 202));
    private readonly Brush _liveTrackFill = new SolidColorBrush(Color.FromArgb(48, 113, 121, 134));

    private static async Task<LiveTapeMap> ReadLiveTapeMapAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var map = await JsonSerializer.DeserializeAsync<LiveTapeMap>(stream, cancellationToken: cancellationToken);
        if (map is null || map.BlockSize <= 0) throw new InvalidDataException("Invalid LTFS block map.");
        return map;
    }

    private IEnumerable<LiveBlockRange> LiveFileRanges(PreviewFile file, LiveTapeMap map)
    {
        foreach (var entry in EnumerateFiles(file))
        foreach (var location in entry.LiveLocations)
        {
            if (location.VolumeId != map.VolumeUuid || location.Length <= 0 ||
                !map.Objects.TryGetValue(location.TapePath, out var tapeFile)) continue;
            long end = checked(location.DataOffset + location.Length);
            if (end > tapeFile.Length) continue;
            foreach (var extent in tapeFile.Extents)
            {
                long startInFile = Math.Max(extent.FileOffset, location.DataOffset);
                long endInFile = Math.Min(checked(extent.FileOffset + extent.ByteCount), end);
                if (endInFile <= startInFile) continue;
                long begin = checked(extent.ByteOffset + startInFile - extent.FileOffset);
                long endByte = checked(extent.ByteOffset + endInFile - extent.FileOffset - 1);
                yield return new(extent.Partition, checked(extent.StartBlock + (ulong)(begin / map.BlockSize)),
                    checked(extent.StartBlock + (ulong)(endByte / map.BlockSize)));
            }
        }
    }

    private static LiveBlockRange[] MergeLiveRanges(IEnumerable<LiveBlockRange> ranges)
    {
        var combined = new List<LiveBlockRange>();
        foreach (var next in ranges.OrderBy(range => range.Partition).ThenBy(range => range.Start))
        {
            if (combined.Count > 0 && combined[^1] is var last && last.Partition == next.Partition &&
                (last.End >= next.Start || next.Start - last.End == 1))
            {
                combined[^1] = last with { End = Math.Max(last.End, next.End) };
            }
            else combined.Add(next);
        }
        return combined.ToArray();
    }

    private Dictionary<char, ulong> _liveIndexedEnds = [];

    private void SetLivePositionMap(LiveTapeMap? map)
    {
        _livePositionMap = map;
        _liveIndexedEnds = map is null ? [] : map.Files.SelectMany(file => file.Extents).Where(extent => extent.ByteCount > 0)
            .GroupBy(extent => extent.Partition).ToDictionary(group => group.Key, group => group.Max(extent =>
                checked(extent.StartBlock + (ulong)(checked(extent.ByteOffset + extent.ByteCount - 1) / map.BlockSize))));
    }

    private string LiveRangeText(LiveBlockRange[] ranges)
    {
        string text = string.Join("\n", ranges.Take(24).Select(range => F("Partition {0} · blocks {1}–{2}", range.Partition, range.Start, range.End)));
        return ranges.Length > 24 ? text + "\n" + F("… {0} more", ranges.Length - 24) : text;
    }

    private FrameworkElement? CreateLiveTapeStrip(PreviewFile file)
    {
        if (_livePositionMap is not { } map) return null;
        var ranges = MergeLiveRanges(LiveFileRanges(file, map));
        if (ranges.Length == 0) return null;
        return DrawLiveTapeStrip(ranges, _liveRangeFill);
    }

    private Grid DrawLiveTapeStrip(LiveBlockRange[] ranges, Brush rangeFill, Storyboard? pulse = null)
    {
        var root = new Grid { Height = 12, ColumnSpacing = 6 };
        foreach (var (partition, lastBlock) in _liveIndexedEnds.OrderBy(item => item.Key))
        {
            var track = new Grid();
            track.Children.Add(new Border { Background = _liveTrackFill, Height = 6, CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center });
            var canvas = new Canvas();
            var visible = ranges.Where(range => range.Partition == partition).ToArray();
            foreach (var _ in visible)
            {
                var marker = new Border { Background = rangeFill, Height = 6, CornerRadius = new CornerRadius(2) };
                canvas.Children.Add(marker);
                if (pulse is not null)
                {
                    var animation = new DoubleAnimation { From = 0.35, To = 1.0, Duration = new Duration(TimeSpan.FromMilliseconds(480)) };
                    Storyboard.SetTarget(animation, marker);
                    Storyboard.SetTargetProperty(animation, "Opacity");
                    pulse.Children.Add(animation);
                }
            }
            canvas.SizeChanged += (_, args) =>
            {
                double width = args.NewSize.Width;
                for (int i = 0; i < visible.Length; i++)
                {
                    var range = visible[i];
                    double left = width * (range.Start / (lastBlock + 1d));
                    double right = width * ((range.End + 1d) / (lastBlock + 1d));
                    var marker = (Border)canvas.Children[i];
                    marker.Width = Math.Min(width, Math.Max(2, right - left));
                    Canvas.SetLeft(marker, Math.Min(left, width - marker.Width));
                    Canvas.SetTop(marker, 3);
                }
            };
            track.Children.Add(canvas);
            Grid.SetColumn(track, root.ColumnDefinitions.Count);
            root.ColumnDefinitions.Add(new ColumnDefinition());
            root.Children.Add(track);
        }
        ToolTipService.SetToolTip(root, L("Indexed LTFS blocks") + "\n" + LiveRangeText(ranges));
        return root;
    }

    private void ShowLiveCapacityHover(PreviewFile? file)
    {
        if (ReferenceEquals(file, _liveHoverFile) && file is not null) return;
        _liveHoverFile = file;
        _hoverPulse?.Stop();
        _hoverPulse = null;
        CapacityBlocks.Children.Clear();
        if (_livePositionMap is not { } map || _liveIndexedEnds.Count == 0)
        {
            CapacityBlocks.Visibility = Visibility.Collapsed;
            CapacityHoverText.Text = "";
            return;
        }
        var ranges = file is null ? [] : MergeLiveRanges(LiveFileRanges(file, map));
        var pulse = _uiSettings.AnimationsEnabled && ranges.Length > 0
            ? new Storyboard { RepeatBehavior = RepeatBehavior.Forever, AutoReverse = true } : null;
        var strip = DrawLiveTapeStrip(ranges, _liveRangeFill, pulse);
        CapacityBlocks.Children.Add(strip);
        CapacityBlocks.Visibility = Visibility.Visible;
        _hoverPulse = pulse;
        pulse?.Begin();
        CapacityHoverText.Text = file is null ? L("Hover over a tape item to see its recorded positions.") : LiveRangeText(ranges);
        if (ranges.Length <= 24) ToolTipService.SetToolTip(CapacityHoverText, CapacityHoverText.Text);
    }

    private void RenderLiveTapeSchedule()
    {
        var pending = _operations.Where(operation => !operation.Done).Select(operation => operation.Job!).ToArray();
        if (pending.Length == 0)
        {
            TapeSchedule.Content = null;
            TapeSchedule.Visibility = Visibility.Collapsed;
            return;
        }
        var schedule = new StackPanel { Spacing = 6 };
        schedule.Children.Add(Heading(L("Tape access"), 13));
        var reads = pending.SelectMany(job => job.ReadEntries).ToArray();
        Guid[] volumes = reads.SelectMany(LiveVolumes).Distinct().Order().ToArray();
        if (volumes.Length > 0) schedule.Children.Add(PathLine(F("Required tape: {0}", string.Join(", ", volumes))));
        if (_livePositionMap is { } map)
        {
            var ranges = MergeLiveRanges(reads.SelectMany(file => LiveFileRanges(file, map)));
            if (ranges.Length > 0) schedule.Children.Add(PathLine(LiveRangeText(ranges)));
        }
        if (pending.Any(job => job.Request.Kind == Core.JobKind.TapeBackup && !job.BackupCommitted))
            schedule.Children.Add(Muted(L("The LTFS writer assigns blocks during the write.")));
        schedule.Children.Add(Muted(L("Mechanical direction changes and start/stop counts are unavailable.")));
        TapeSchedule.Content = Card(schedule);
        TapeSchedule.Visibility = Visibility.Visible;
    }
}
