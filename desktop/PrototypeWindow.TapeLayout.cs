using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LTEXP.Desktop;

// Blocks and region boundaries are synthetic coordinates for this UI preview.
internal sealed record PreviewTapeSpan(int StartBlock, int BlockCount, string Member, bool Queued = false)
{
    public int EndBlock => StartBlock + BlockCount;
    public int Region => StartBlock / PrototypeWindow.TapeRegionSize;
}

public sealed partial class PrototypeWindow
{
    internal const int TapeRegionSize = 750;
    private const int DefaultTapeCapacity = 6000;
    private const int InitialUsedBlocks = 2290;
    private const int CapacityCellSize = 250;
    private const int ReadThroughGap = 6;
    private int PlannedTapeEnd { get; set; }

    private static IEnumerable<PreviewTapeSpan> SplitAtRegionBoundaries(int start, int length, string member, bool queued)
    {
        while (length > 0)
        {
            int take = Math.Min(length, TapeRegionSize - start % TapeRegionSize);
            yield return new(start, take, member, queued);
            start += take;
            length -= take;
        }
    }

    private static void SeedTapeLayout(IEnumerable<PreviewFile> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.Children is { } children)
            {
                SeedTapeLayout(children);
                continue;
            }
            if (entry.TapeSpans.Count > 0) continue;
            entry.TapeSpans = entry.Name switch
            {
                "records.pdf" => [new(320, 2, entry.Name)],
                "demo.mp4" => [new(501, 23, entry.Name), new(1210, 11, entry.Name), new(1878, 8, entry.Name)],
                "roadmap.docx" => [new(525, 1, entry.Name)],
                "architecture.vsdx" => [new(528, 1, entry.Name)],
                "notes.md" => [new(529, 1, entry.Name)],
                "review-notes.txt" => [new(1236, 1, entry.Name)],
                "IMG_102.jpg" => [new(1599, 1, entry.Name)],
                "cover.jpg" => [new(1570, 1, entry.Name)],
                "trip.mp4" => [new(1600, 12, entry.Name), new(2221, 17, entry.Name)],
                _ when entry.Name.StartsWith("IMG_", StringComparison.Ordinal) => [new(1585, 1, entry.Name)],
                _ => []
            };
        }
    }

    private static int SimulatedPayloadBlocks(PreviewFile file)
    {
        var parts = file.Size.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !decimal.TryParse(parts[0], NumberStyles.Number, CultureInfo.InvariantCulture, out decimal amount))
            return 1;
        decimal gigabytes = parts[1] switch { "TB" => amount * 1000, "GB" => amount, "MB" => amount / 1000, _ => 0 };
        return Math.Max(1, (int)Math.Ceiling(gigabytes));
    }

    private void ReplanTapeWrites()
    {
        int block = _currentIndex?.UsedBlocks ?? 0;
        foreach (var operation in _operations.Where(operation => !operation.Done && operation.Backup))
            AllocateWrite(operation.Result, ref block);
        PlannedTapeEnd = block;
    }

    private static void AllocateWrite(PreviewFile file, ref int block)
    {
        if (file.Children is { Count: > 0 } children)
        {
            foreach (var child in children) AllocateWrite(child, ref block);
            return;
        }
        int length = file.IsFolder ? 1 : SimulatedPayloadBlocks(file);
        file.TapeSpans = SplitAtRegionBoundaries(block, length, file.Name, queued: true).ToArray();
        block += length;
    }

    private void CommitTapeAllocation(PreviewFile file)
    {
        file.TapeSpans = file.TapeSpans.Select(span => span with { Queued = false }).ToArray();
        foreach (var span in file.TapeSpans) _currentIndex.UsedBlocks = Math.Max(_currentIndex.UsedBlocks, span.EndBlock);
        if (file.Children is { } children)
            foreach (var child in children) CommitTapeAllocation(child);
    }

    private IEnumerable<PreviewTapeSpan> TapeSpans(PreviewFile file, bool includeQueued)
    {
        if (!includeQueued && file.PendingChange != PreviewChange.None)
            return file.PendingOriginal is { } original ? RecordedSpans(original) : [];
        var ownSpans = file.PendingOriginal is { } previous && file.PendingChange == PreviewChange.Updated
            ? previous.TapeSpans.Concat(file.TapeSpans) : file.TapeSpans;
        return ownSpans.Concat(VisibleChildren(file, tape: true).SelectMany(child => TapeSpans(child, includeQueued)));
    }

    private static IEnumerable<PreviewTapeSpan> RecordedSpans(PreviewFile file) =>
        file.TapeSpans.Where(span => !span.Queued).Concat(file.Children?.SelectMany(RecordedSpans) ?? []);

    private static IEnumerable<PreviewFile> RestoreFiles(PreviewFile source, PreviewFile planned)
    {
        if (!source.IsFolder)
        {
            yield return source;
            yield break;
        }
        foreach (var change in planned.Children ?? [])
            if (source.Children!.Find(entry => entry.Name == change.Name) is { } original)
                foreach (var member in RestoreFiles(original, change)) yield return member;
    }

    private sealed record TapeRun(string Serial, bool Write, int Region, int Start, int End, PreviewTapeSpan[] Spans)
    {
        public int Direction => Region % 2 == 0 ? 1 : -1;
        public string[] Members => Spans.Select(span => span.Member).Distinct(StringComparer.Ordinal).ToArray();
    }

    internal static (double Left, double Right, bool Forward) PhysicalSpanFraction(PreviewTapeSpan span)
    {
        int region = span.Region;
        int relStart = Math.Clamp(span.StartBlock - region * TapeRegionSize, 0, TapeRegionSize);
        int relEnd = Math.Clamp(span.EndBlock - region * TapeRegionSize, relStart, TapeRegionSize);
        bool forward = region % 2 == 0;
        double left = (forward ? relStart : TapeRegionSize - relEnd) / (double)TapeRegionSize;
        double right = (forward ? relEnd : TapeRegionSize - relStart) / (double)TapeRegionSize;
        return (Math.Clamp(left, 0, 1), Math.Clamp(right, 0, 1), forward);
    }

    private static string FormatPhysicalPercent(double left, double right)
    {
        int p1 = (int)Math.Round(left * 100);
        int p2 = (int)Math.Round(right * 100);
        return p1 == p2 ? $"{p1}%" : $"{p1}%–{p2}%";
    }

    private static IEnumerable<TapeRun> PlanTapeRuns(string serial, bool write, IEnumerable<PreviewTapeSpan> spans)
    {
        int maxGap = write ? 0 : ReadThroughGap;
        TapeRun? current = null;
        foreach (var span in spans.Distinct().OrderBy(span => span.StartBlock))
        {
            if (current is not null && current.Region == span.Region && span.StartBlock <= current.End + maxGap)
            {
                current = current with { End = Math.Max(current.End, span.EndBlock), Spans = [.. current.Spans, span] };
                continue;
            }
            if (current is not null) yield return current;
            current = new(serial, write, span.Region, span.StartBlock, span.EndBlock, [span]);
        }
        if (current is not null) yield return current;
    }

    private static int CountDirectionChanges(IEnumerable<TapeRun> runs)
    {
        int reversals = 0;
        foreach (var cartridge in runs.GroupBy(run => run.Serial))
        {
            int head = 0;
            int lastDirection = 0;
            foreach (var run in cartridge)
            {
                Count(Math.Sign(AlongTape(run.Start, run) - head));
                Count(run.Direction);
                head = AlongTape(run.End, run);
            }
            void Count(int direction)
            {
                if (direction == 0) return;
                if (lastDirection != 0 && direction != lastDirection) reversals++;
                lastDirection = direction;
            }
        }
        return reversals;
    }

    private static int AlongTape(int block, TapeRun run)
    {
        int offset = block - run.Region * TapeRegionSize;
        return run.Direction == 1 ? offset : TapeRegionSize - offset;
    }

    private static Color StepColor(TapeRun run, int stepIndex)
    {
        if (run.Write) return Color.FromArgb(255, 198, 122, 20);
        return ((stepIndex - 1) % 4) switch
        {
            0 => Color.FromArgb(255, 38, 117, 202),
            1 => Color.FromArgb(255, 16, 137, 122),
            2 => Color.FromArgb(255, 121, 91, 193),
            _ => Color.FromArgb(255, 194, 98, 52)
        };
    }

    private static (double Left, double Right) RunPhysicalBounds(TapeRun run)
    {
        var first = PhysicalSpanFraction(new(run.Start, Math.Max(1, run.End - run.Start), ""));
        return (first.Left, first.Right);
    }

    private FrameworkElement CreateCartridgeScheduleMap((int Step, TapeRun Run, Color Color)[] steps)
    {
        var whiteBrush = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
        var secondaryBrush = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var outer = new StackPanel { Spacing = 4, Margin = new Thickness(0, 2, 0, 2) };
        var scale = new Grid();
        scale.Children.Add(new TextBlock { Text = L("BOT 0%"), FontSize = 10, Foreground = secondaryBrush });
        scale.Children.Add(new TextBlock
        {
            Text = L("EOT 100%"), FontSize = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
            Foreground = secondaryBrush
        });
        outer.Children.Add(scale);

        FrameworkElement BuildLane(string labelText, bool forward)
        {
            var laneSteps = steps.Where(s => (s.Run.Direction == 1) == forward).ToArray();
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new() { Width = new GridLength(38) });
            row.ColumnDefinitions.Add(new());
            row.Children.Add(new TextBlock
            {
                Text = labelText, FontSize = 10, VerticalAlignment = VerticalAlignment.Center,
                Foreground = secondaryBrush
            });

            var trackWrap = new Grid { Height = 16, VerticalAlignment = VerticalAlignment.Center };
            trackWrap.Children.Add(new Border
            {
                Height = 8, CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(Color.FromArgb(30, 113, 121, 134)),
                VerticalAlignment = VerticalAlignment.Center
            });
            var canvas = new Canvas { Height = 16 };
            foreach (var item in laneSteps)
            {
                var chip = new Border
                {
                    Height = 14, CornerRadius = new CornerRadius(4),
                    Background = new SolidColorBrush(item.Color),
                    Padding = new Thickness(3, 0, 3, 0),
                    Child = new TextBlock
                    {
                        Text = item.Step.ToString(), FontSize = 9,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = whiteBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                var (left, right) = RunPhysicalBounds(item.Run);
                ToolTipService.SetToolTip(chip, F("Step {0} · {1} · {2} · {3}",
                    item.Step, L(item.Run.Write ? "Write run" : "Read run"),
                    L(forward ? "Forward movement" : "Reverse movement"), FormatPhysicalPercent(left, right)));
                canvas.Children.Add(chip);
            }
            canvas.SizeChanged += (_, args) =>
            {
                double w = args.NewSize.Width;
                for (int i = 0; i < laneSteps.Length; i++)
                {
                    var chip = (Border)canvas.Children[i];
                    var (left, right) = RunPhysicalBounds(laneSteps[i].Run);
                    double segW = Math.Max(14, w * (right - left));
                    double x = Math.Clamp(w * left, 0, Math.Max(0, w - segW));
                    chip.Width = Math.Min(w, segW);
                    Canvas.SetLeft(chip, x);
                    Canvas.SetTop(chip, 1);
                }
            };
            trackWrap.Children.Add(canvas);
            Grid.SetColumn(trackWrap, 1);
            row.Children.Add(trackWrap);
            return row;
        }

        outer.Children.Add(BuildLane(L("Forward lane"), forward: true));
        outer.Children.Add(BuildLane(L("Reverse lane"), forward: false));
        return outer;
    }

    private static FrameworkElement CreateScheduleMemberBar(PreviewTapeSpan[] memberSpans, Color color)
    {
        var wrap = new Grid { Height = 8, VerticalAlignment = VerticalAlignment.Center };
        wrap.Children.Add(new Border
        {
            Height = 4, CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(Color.FromArgb(30, 113, 121, 134)),
            VerticalAlignment = VerticalAlignment.Center
        });
        var canvas = new Canvas { Height = 8 };
        foreach (var _ in memberSpans)
            canvas.Children.Add(new Border { Height = 5, CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(color) });
        canvas.SizeChanged += (_, args) =>
        {
            double w = args.NewSize.Width;
            for (int i = 0; i < memberSpans.Length; i++)
            {
                var (left, right, _) = PhysicalSpanFraction(memberSpans[i]);
                double segW = Math.Max(4, w * (right - left));
                double x = Math.Clamp(w * left, 0, Math.Max(0, w - segW));
                var seg = (Border)canvas.Children[i];
                seg.Width = Math.Min(w, segW);
                Canvas.SetLeft(seg, x);
                Canvas.SetTop(seg, 1.5);
            }
        };
        wrap.Children.Add(canvas);
        return wrap;
    }

    private void RefreshTapeSchedule()
    {
        var pending = _operations.Where(operation => !operation.Done).ToArray();
        var restoreFiles = pending.Where(operation => !operation.Backup)
            .SelectMany(operation => RestoreFiles(operation.Entry, operation.Result)).ToArray();
        var prerequisiteReads = new Dictionary<string, List<PreviewTapeSpan>>(StringComparer.Ordinal);
        foreach (var file in restoreFiles)
        {
            if (file.DependencyTapeSerial is not { } serial) continue;
            var prerequisite = FindTapeMatches(file).FirstOrDefault(match => match.Index.Serial == serial);
            if (prerequisite is null) continue;
            if (!prerequisiteReads.TryGetValue(serial, out var spans)) prerequisiteReads.Add(serial, spans = []);
            spans.AddRange(RecordedSpans(prerequisite.Path[^1]));
        }
        string activeSerial = _currentIndex?.Serial ?? PrimarySerial;
        var runs = prerequisiteReads.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .SelectMany(pair => PlanTapeRuns(pair.Key, write: false, pair.Value))
            .Concat(PlanTapeRuns(activeSerial, write: false, restoreFiles.SelectMany(RecordedSpans)))
            .Concat(PlanTapeRuns(activeSerial, write: true, pending.Where(operation => operation.Backup)
                .SelectMany(operation => EnumerateFiles(operation.Result)).SelectMany(file => file.TapeSpans)))
            .ToArray();
        TapeSchedule.Visibility = runs.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (runs.Length == 0)
        {
            TapeSchedule.Content = null;
            return;
        }
        var whiteBrush = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(Heading(L("Tape schedule"), 13));
        int readRuns = runs.Count(run => !run.Write);
        int writeRuns = runs.Length - readRuns;
        int reversals = CountDirectionChanges(runs);
        string summaryLine = (readRuns, writeRuns) switch
        {
            (> 0, > 0) => F("Read {0} · Write {1} · Reversals {2}", readRuns, writeRuns, reversals),
            (> 0, 0) => F("Read {0} · Reversals {1}", readRuns, reversals),
            _ => F("Write {0} · Reversals {1}", writeRuns, reversals)
        };
        panel.Children.Add(Muted(summaryLine));
        var counts = Muted(F("{0} I/O starts · {1} I/O stops", runs.Length, runs.Length));
        counts.FontSize = 11;
        ToolTipService.SetToolTip(counts, L("Starts and stops count each continuous read or write run in this preview."));
        panel.Children.Add(counts);

        foreach (var tapeGroup in runs.GroupBy(run => run.Serial))
        {
            panel.Children.Add(DetailsDivider());
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 2, 0, 0) };
            header.Children.Add(Heading(F("Tape {0}", tapeGroup.Key), 12));
            if (tapeGroup.Key != activeSerial)
            {
                header.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(32, 183, 121, 37)),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(5, 1, 5, 1),
                    Child = new TextBlock { Text = L("Prerequisite cartridge"), FontSize = 10, Foreground = NameForegroundBrush(NameTone.Diff) }
                });
            }
            panel.Children.Add(header);

            var steps = tapeGroup.Select((run, idx) => (Step: idx + 1, Run: run, Color: StepColor(run, idx + 1))).ToArray();
            panel.Children.Add(CreateCartridgeScheduleMap(steps));

            foreach (var (step, run, color) in steps)
            {
                var (left, right) = RunPhysicalBounds(run);
                var cardRow = new StackPanel { Spacing = 3, Margin = new Thickness(0, 3, 0, 0) };
                var titleRow = new Grid { ColumnSpacing = 6 };
                titleRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                titleRow.ColumnDefinitions.Add(new());
                var stepBadge = new Border
                {
                    Width = 17, Height = 17, CornerRadius = new CornerRadius(8.5),
                    Background = new SolidColorBrush(color),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = step.ToString(), FontSize = 10,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = whiteBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                titleRow.Children.Add(stepBadge);
                var titleText = new TextBlock
                {
                    Text = F("{0} · {1} · {2}",
                        L(run.Write ? "Write run" : "Read run"),
                        L(run.Direction == 1 ? "Forward movement" : "Reverse movement"),
                        FormatPhysicalPercent(left, right)),
                    FontSize = 11,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(titleText, 1);
                titleRow.Children.Add(titleText);
                cardRow.Children.Add(titleRow);

                var passLine = Muted(F("Pass {0} · blocks {1}–{2}", run.Region + 1, run.Start, run.End - 1));
                passLine.FontSize = 10;
                passLine.Margin = new Thickness(23, 0, 0, 0);
                cardRow.Children.Add(passLine);

                foreach (var memberGroup in run.Spans.GroupBy(span => span.Member, StringComparer.Ordinal))
                {
                    var memberSpans = memberGroup.ToArray();
                    double mLeft = memberSpans.Min(s => PhysicalSpanFraction(s).Left);
                    double mRight = memberSpans.Max(s => PhysicalSpanFraction(s).Right);
                    var memberRow = new Grid { ColumnSpacing = 6, Margin = new Thickness(23, 1, 0, 0) };
                    memberRow.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                    memberRow.ColumnDefinitions.Add(new() { Width = new GridLength(74) });
                    memberRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    memberRow.Children.Add(new TextBlock
                    {
                        Text = memberGroup.Key, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    var bar = CreateScheduleMemberBar(memberSpans, color);
                    Grid.SetColumn(bar, 1);
                    memberRow.Children.Add(bar);
                    var pctText = Muted(FormatPhysicalPercent(mLeft, mRight));
                    pctText.FontSize = 10;
                    pctText.VerticalAlignment = VerticalAlignment.Center;
                    Grid.SetColumn(pctText, 2);
                    memberRow.Children.Add(pctText);
                    ToolTipService.SetToolTip(memberRow, $"{memberGroup.Key} · {FormatPhysicalPercent(mLeft, mRight)}");
                    cardRow.Children.Add(memberRow);
                }

                panel.Children.Add(cardRow);
            }
        }

        var card = Card(panel);
        card.Padding = new Thickness(10);
        TapeSchedule.Content = card;
    }

    private FrameworkElement CreateTapeStrip(PreviewFile file)
    {
        var spans = TapeSpans(file, includeQueued: true).Distinct().OrderBy(span => span.StartBlock).ToArray();
        var fwdSpans = spans.Where(span => span.Region % 2 == 0).ToArray();
        var revSpans = spans.Where(span => span.Region % 2 == 1).ToArray();
        int fwdPasses = fwdSpans.Select(span => span.Region).Distinct().Count();
        int revPasses = revSpans.Select(span => span.Region).Distinct().Count();
        bool showPassCounts = fwdPasses > 1 || revPasses > 1 || (fwdPasses + revPasses) > 2;

        var fwdColor = Color.FromArgb(255, 38, 117, 202);
        var revColor = Color.FromArgb(255, 121, 91, 193);
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        var trackBg = new SolidColorBrush(Color.FromArgb(35, 113, 121, 134));
        var badgeBg = new SolidColorBrush(dark ? Color.FromArgb(235, 36, 39, 46) : Color.FromArgb(240, 250, 251, 253));

        FrameworkElement BuildDirectionHalf(PreviewTapeSpan[] dirSpans, int passCount, Color accent)
        {
            var container = new Grid { Height = 12 };
            container.Children.Add(new Border
            {
                Height = 6, CornerRadius = new CornerRadius(3),
                Background = trackBg, VerticalAlignment = VerticalAlignment.Center
            });
            var canvas = new Canvas { Height = 12 };
            var brush = new SolidColorBrush(accent);
            foreach (var span in dirSpans)
                canvas.Children.Add(new Border
                {
                    Height = 6, CornerRadius = new CornerRadius(2),
                    Background = brush, Opacity = span.Queued ? 0.48 : 1
                });
            canvas.SizeChanged += (_, args) =>
            {
                double w = args.NewSize.Width;
                for (int i = 0; i < dirSpans.Length; i++)
                {
                    var (left, right, _) = PhysicalSpanFraction(dirSpans[i]);
                    double segW = Math.Max(3, w * (right - left));
                    double x = Math.Clamp(w * left, 0, Math.Max(0, w - segW));
                    var seg = (Border)canvas.Children[i];
                    seg.Width = Math.Min(w, segW);
                    Canvas.SetLeft(seg, x);
                    Canvas.SetTop(seg, 3);
                }
            };
            container.Children.Add(canvas);

            if (showPassCounts && passCount > 0)
            {
                container.Children.Add(new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = badgeBg,
                    BorderBrush = new SolidColorBrush(Color.FromArgb(170, accent.R, accent.G, accent.B)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(4, 0, 4, 0),
                    Height = 12,
                    Child = new TextBlock
                    {
                        Text = passCount.ToString(),
                        FontSize = 9,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = brush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                });
            }
            return container;
        }

        var root = new Grid { Height = 12, ColumnSpacing = 4 };
        root.ColumnDefinitions.Add(new());
        root.ColumnDefinitions.Add(new() { Width = new GridLength(1) });
        root.ColumnDefinitions.Add(new());

        var fwdHalf = BuildDirectionHalf(fwdSpans, fwdPasses, fwdColor);
        root.Children.Add(fwdHalf);

        var divider = new Border
        {
            Width = 1, Height = 10,
            Background = new SolidColorBrush(Color.FromArgb(65, 113, 121, 134)),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(divider, 1);
        root.Children.Add(divider);

        var revHalf = BuildDirectionHalf(revSpans, revPasses, revColor);
        Grid.SetColumn(revHalf, 2);
        root.Children.Add(revHalf);

        string hint;
        if (spans.Length == 0)
        {
            hint = L("No recorded tape blocks");
        }
        else
        {
            var lines = new List<string>();
            if (showPassCounts)
                lines.Add(F("Forward {0} passes · Reverse {1} passes", fwdPasses, revPasses));
            foreach (var span in spans)
            {
                var (pStart, pEnd, fwd) = PhysicalSpanFraction(span);
                string dir = L(fwd ? "Forward movement" : "Reverse movement");
                lines.Add(F(span.Queued ? "Planned {0} · pass {1} · {2} (blocks {3}–{4})" : "{0} · pass {1} · {2} (blocks {3}–{4})",
                    dir, span.Region + 1, FormatPhysicalPercent(pStart, pEnd), span.StartBlock, span.EndBlock - 1));
            }
            hint = string.Join("\n", lines);
        }
        ToolTipService.SetToolTip(root, hint);
        AutomationProperties.SetHelpText(root, hint);
        return root;
    }

    private static string TapeSpace(int blocks) => blocks switch
    {
        0 => "0 B",
        < 1000 => $"{blocks} GB",
        _ => $"{blocks / 1000.0:0.00} TB"
    };

    private Border DetailsDivider() => new()
    {
        Height = 1,
        Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
    };

    private void RefreshCapacity()
    {
        if (_live) return;
        var hovered = _hoveredTapeFile;
        ResetCapacityMarkers();
        CapacityBlocks.Children.Clear();
        CapacityBlocks.ColumnDefinitions.Clear();
        CapacityTapeLabel.Text = CanBrowseTape ? _visibleIndex.Serial : (ActiveCartridge?.Serial ?? "");
        if (!CanBrowseTape)
        {
            CapacityBlocks.Visibility = Visibility.Collapsed;
            CapacitySummary.Text = L(_activeDrive is { Phase: DrivePhase.Loaded, Cartridge.IsLtfs: false }
                ? "Unformatted cartridge" : "No cartridge loaded");
            CapacityHoverText.Text = "";
            return;
        }
        int capacity = CurrentTapeCapacity;
        int cellSize = Math.Max(CapacityCellSize, capacity / 24);
        CapacityBlocks.Visibility = Visibility.Visible;
        int used = _visibleIndex.UsedBlocks;
        int plannedEnd = _visibleIndex == _currentIndex ? PlannedTapeEnd : used;
        int queued = plannedEnd - used;
        int free = Math.Max(0, capacity - plannedEnd);
        var usedBrush = new SolidColorBrush(Color.FromArgb(255, 134, 140, 149));
        var queuedBrush = new SolidColorBrush(Color.FromArgb(255, 183, 121, 37));
        var freeBrush = new SolidColorBrush(Color.FromArgb(27, 113, 121, 134));
        for (int start = 0; start < capacity; start += cellSize)
        {
            var cell = new Border { Background = freeBrush, CornerRadius = new CornerRadius(2) };
            var fill = new Grid();
            cell.Child = fill;
            int spanSize = Math.Min(cellSize, capacity - start);
            int usedPart = Math.Clamp(used - start, 0, spanSize);
            int plannedPart = Math.Clamp(plannedEnd - start, 0, spanSize) - usedPart;
            int emptyPart = spanSize - usedPart - plannedPart;
            foreach (var (size, brush) in new[] { (usedPart, usedBrush), (plannedPart, queuedBrush), (emptyPart, freeBrush) })
            {
                if (size <= 0) continue;
                FrameworkElement slice = new Border { Background = brush };
                if (ReferenceEquals(brush, usedBrush))
                {
                    var highlights = new Canvas { Background = usedBrush };
                    var location = new CapacitySlice(start, usedPart, highlights);
                    highlights.SizeChanged += (_, _) => PositionCapacityMarkers(location);
                    _capacitySlices.Add(location);
                    slice = highlights;
                }
                Grid.SetColumn(slice, fill.ColumnDefinitions.Count);
                fill.ColumnDefinitions.Add(new() { Width = new GridLength(size, GridUnitType.Star) });
                fill.Children.Add(slice);
            }
            ToolTipService.SetToolTip(cell, F("{0} used · {1} queued · {2} free", TapeSpace(usedPart), TapeSpace(plannedPart), TapeSpace(emptyPart)));
            Grid.SetColumn(cell, CapacityBlocks.ColumnDefinitions.Count);
            CapacityBlocks.ColumnDefinitions.Add(new());
            CapacityBlocks.Children.Add(cell);
        }
        CapacitySummary.Text = F("{0} used · {1} queued · {2} free", TapeSpace(used), TapeSpace(queued), TapeSpace(free));
        if (plannedEnd > capacity) CapacitySummary.Text += "\n" + F("Over capacity by {0}", TapeSpace(plannedEnd - capacity));
        ShowCapacityHover(hovered);
    }
}
