using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using DeskCal.Core;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using Path = System.Windows.Shapes.Path;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace DeskCal.App;

/// <summary>Zero-dependency WPF vector charts for the Period Dashboard (donut, stacked bars, weekday heatmap, calendar heatmap).</summary>
internal static class Charts
{
    public sealed record Slice(string Label, string ColorHex, double Value, string Tooltip);
    public sealed record BarSegment(string Label, string ColorHex, double Value);
    public sealed record BarColumn(string Label, IReadOnlyList<BarSegment> Segments, double Total, string Tooltip);

    /// <summary>Vector donut chart built from WPF Path + ArcSegment with center summary text.</summary>
    public static FrameworkElement Donut(IReadOnlyList<Slice> slices, double size = 164, string centerTop = "", string centerSub = "")
    {
        var host = new Grid { Width = size, Height = size, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var canvas = new Canvas { Width = size, Height = size };
        double cx = size / 2.0, cy = size / 2.0;
        double outerR = size / 2.0 - 4;
        double innerR = outerR * 0.60;
        double total = slices.Sum(s => Math.Max(0, s.Value));

        if (total <= 0)
        {
            var ring = new Ellipse
            {
                Width = outerR * 2, Height = outerR * 2,
                Stroke = ModernUi.LineBrush, StrokeThickness = outerR - innerR, Fill = Brushes.Transparent,
            };
            Canvas.SetLeft(ring, cx - outerR);
            Canvas.SetTop(ring, cy - outerR);
            canvas.Children.Add(ring);
        }
        else
        {
            var nonZero = slices.Where(s => s.Value > 0).ToList();
            if (nonZero.Count == 1)
            {
                var s = nonZero[0];
                var ring = new Ellipse
                {
                    Width = outerR * 2, Height = outerR * 2,
                    Stroke = UiColors.Frozen(UiColors.Parse(s.ColorHex, ModernUi.AccentColor)),
                    StrokeThickness = outerR - innerR, Fill = Brushes.Transparent,
                    ToolTip = s.Tooltip,
                };
                Canvas.SetLeft(ring, cx - outerR);
                Canvas.SetTop(ring, cy - outerR);
                canvas.Children.Add(ring);
            }
            else
            {
                double startDeg = -90;
                foreach (var s in nonZero)
                {
                    double sweep = s.Value / total * 360.0;
                    if (sweep < 0.8) { startDeg += sweep; continue; }
                    double endDeg = startDeg + Math.Min(sweep, 359.6);
                    var path = MakeArcSlice(cx, cy, outerR, innerR, startDeg, endDeg, s.ColorHex, s.Tooltip);
                    canvas.Children.Add(path);
                    startDeg += sweep;
                }
            }
        }
        host.Children.Add(canvas);

        var center = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, IsHitTestVisible = false };
        if (centerTop.Length > 0)
            center.Children.Add(new TextBlock
            {
                Text = centerTop, FontSize = 15, FontWeight = FontWeights.Bold, Foreground = ModernUi.InkBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
        if (centerSub.Length > 0)
            center.Children.Add(new TextBlock
            {
                Text = centerSub, FontSize = 11, Foreground = ModernUi.MutedBrush,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 1, 0, 0),
            });
        host.Children.Add(center);
        return host;
    }

    private static Path MakeArcSlice(double cx, double cy, double rOut, double rIn, double startDeg, double endDeg, string hex, string tooltip)
    {
        double a0 = startDeg * Math.PI / 180.0;
        double a1 = endDeg * Math.PI / 180.0;
        bool large = (endDeg - startDeg) > 180.0;

        Point P(double r, double a) => new(cx + r * Math.Cos(a), cy + r * Math.Sin(a));
        var fig = new PathFigure { StartPoint = P(rOut, a0), IsClosed = true, IsFilled = true };
        fig.Segments.Add(new ArcSegment(P(rOut, a1), new Size(rOut, rOut), 0, large, SweepDirection.Clockwise, true));
        fig.Segments.Add(new LineSegment(P(rIn, a1), true));
        fig.Segments.Add(new ArcSegment(P(rIn, a0), new Size(rIn, rIn), 0, large, SweepDirection.Counterclockwise, true));

        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        return new Path
        {
            Data = geo,
            Fill = UiColors.Frozen(UiColors.Parse(hex, ModernUi.AccentColor)),
            Stroke = Brushes.White,
            StrokeThickness = 1.2,
            ToolTip = tooltip,
        };
    }

    /// <summary>Stacked vertical bar chart for weekly or monthly trends.</summary>
    public static UIElement StackedBars(IReadOnlyList<BarColumn> cols, double chartHeight = 148)
    {
        if (cols.Count == 0)
            return new TextBlock { Text = "표시할 추세 데이터가 없습니다.", Foreground = ModernUi.MutedBrush, FontSize = 12.5 };

        double max = Math.Max(1, cols.Max(c => c.Total));
        var grid = new Grid { Margin = new Thickness(0, 6, 0, 2) };
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(chartHeight) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < cols.Count; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // subtle horizontal baseline
        var baseline = new Border
        {
            Height = 1, Background = ModernUi.LineBrush, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false,
        };
        Grid.SetRow(baseline, 0);
        Grid.SetColumnSpan(baseline, cols.Count);
        grid.Children.Add(baseline);

        double barMaxH = chartHeight - 22;
        for (int i = 0; i < cols.Count; i++)
        {
            var col = cols[i];
            var stack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Center,
                ToolTip = col.Tooltip,
            };

            if (col.Total > 0)
            {
                var stackClip = new Border
                {
                    CornerRadius = new CornerRadius(4, 4, 0, 0),
                    ClipToBounds = true,
                    Width = cols.Count > 10 ? 16 : 26,
                };
                var segStack = new StackPanel();
                // Draw segments top-to-bottom (reversed so primary sits at bottom)
                foreach (var seg in col.Segments.Where(s => s.Value > 0).Reverse())
                {
                    double h = Math.Max(2, seg.Value / max * barMaxH);
                    segStack.Children.Add(new Rectangle
                    {
                        Height = h,
                        Fill = UiColors.Frozen(UiColors.Parse(seg.ColorHex, ModernUi.AccentColor)),
                    });
                }
                stackClip.Child = segStack;
                stack.Children.Add(stackClip);
            }
            else
            {
                stack.Children.Add(new Rectangle
                {
                    Width = cols.Count > 10 ? 16 : 26, Height = 2, Fill = ModernUi.LineBrush,
                });
            }

            Grid.SetRow(stack, 0);
            Grid.SetColumn(stack, i);
            grid.Children.Add(stack);

            var lbl = new TextBlock
            {
                Text = col.Label, FontSize = cols.Count > 12 ? 9.5 : 11, Foreground = ModernUi.MutedBrush,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 5, 0, 0),
            };
            Grid.SetRow(lbl, 1);
            Grid.SetColumn(lbl, i);
            grid.Children.Add(lbl);
        }
        return grid;
    }

    /// <summary>7-weekday x 6 four-hour block rhythm heatmap.</summary>
    public static UIElement WeekdayHourHeatmap(int[,] counts)
    {
        string[] dows = ["일", "월", "화", "수", "목", "금", "토"];
        string[] slots = ["0–4시", "4–8시", "8–12시", "12–16시", "16–20시", "20–24시"];
        int max = 1;
        for (int d = 0; d < 7; d++)
            for (int b = 0; b < 6; b++)
                if (counts[d, b] > max) max = counts[d, b];

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        for (int b = 0; b < 6; b++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int d = 0; d < 7; d++)
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(20) });

        for (int b = 0; b < 6; b++)
        {
            var hdr = new TextBlock
            {
                Text = slots[b], FontSize = 10, Foreground = ModernUi.MutedBrush,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 4),
            };
            Grid.SetRow(hdr, 0); Grid.SetColumn(hdr, b + 1);
            grid.Children.Add(hdr);
        }

        for (int d = 0; d < 7; d++)
        {
            var dl = new TextBlock
            {
                Text = dows[d], FontSize = 11, Foreground = d == 0 ? ModernUi.DangerBrush : ModernUi.MutedBrush,
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            };
            Grid.SetRow(dl, d + 1); Grid.SetColumn(dl, 0);
            grid.Children.Add(dl);

            for (int b = 0; b < 6; b++)
            {
                int v = counts[d, b];
                double ratio = (double)v / max;
                Color c = v == 0
                    ? Color.FromRgb(0xF1, 0xF5, 0xF9)
                    : Color.FromArgb((byte)(48 + (int)(ratio * 195)), 0x2F, 0x8C, 0xFF);
                var cell = new Border
                {
                    Background = UiColors.Frozen(c), CornerRadius = new CornerRadius(3),
                    Margin = new Thickness(2),
                    ToolTip = $"{dows[d]}요일 {slots[b]}: 일정 {v}건",
                };
                if (v > 0)
                {
                    cell.Child = new TextBlock
                    {
                        Text = v.ToString(CultureInfo.InvariantCulture), FontSize = 9.5,
                        Foreground = ratio > 0.55 ? Brushes.White : ModernUi.InkBrush,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    };
                }
                Grid.SetRow(cell, d + 1); Grid.SetColumn(cell, b + 1);
                grid.Children.Add(cell);
            }
        }
        return grid;
    }

    private static readonly Color[] DefaultHeatPalette =
    [
        Color.FromRgb(0xF1, 0xF5, 0xF9), // 0
        Color.FromRgb(0xDB, 0xEA, 0xFE), // 1
        Color.FromRgb(0x93, 0xC5, 0xFD), // 2
        Color.FromRgb(0x3B, 0x82, 0xF6), // 3
        Color.FromRgb(0x1D, 0x4E, 0xD8), // 4
    ];

    /// <summary>Build a 5-step heatmap palette (empty + 4 intensity levels) derived from an optional topic color hex.</summary>
    internal static Color[] BuildHeatPalette(string? accentHex)
    {
        if (UiColors.TryParse(accentHex) is not { } baseColor)
            return DefaultHeatPalette;

        static Color Blend(Color a, Color b, double t) => Color.FromRgb(
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));

        return
        [
            DefaultHeatPalette[0],               // 0: no activity
            Blend(Colors.White, baseColor, 0.25), // 1: low
            Blend(Colors.White, baseColor, 0.56), // 2: medium
            baseColor,                            // 3: topic color
            Blend(baseColor, Colors.Black, 0.30), // 4: high (deep shade)
        ];
    }

    private static bool IsDark(Color c) => (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) < 155;

    /// <summary>
    /// Calendar heatmap: 7-column month grid for Month periods; GitHub-style week columns for Quarter / HalfYear / Year / long Custom.
    /// Clicking any day cell navigates the desktop calendar to that date.
    /// </summary>
    public static UIElement CalendarHeatmap(PeriodRange range, IReadOnlyDictionary<DateOnly, DayHeat> days, Action<DateOnly> onDayClick, string? accentHex = null)
    {
        var palette = BuildHeatPalette(accentHex);
        if (range.Kind == PeriodKind.Month)
            return MonthHeatmap(range, days, onDayClick, palette);
        return GrassHeatmap(range, days, onDayClick, palette);
    }

    private static UIElement MonthHeatmap(PeriodRange range, IReadOnlyDictionary<DateOnly, DayHeat> days, Action<DateOnly> onDayClick, Color[] palette)
    {
        string[] dows = ["일", "월", "화", "수", "목", "금", "토"];
        int lead = (int)range.From.DayOfWeek;
        int totalDays = range.TotalDays;
        int weeks = (lead + totalDays + 6) / 7;

        var grid = new Grid();
        for (int c = 0; c < 7; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int w = 0; w < weeks; w++) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(30) });

        for (int c = 0; c < 7; c++)
        {
            var h = new TextBlock
            {
                Text = dows[c], FontSize = 11, Foreground = c == 0 ? ModernUi.DangerBrush : ModernUi.MutedBrush,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 4),
            };
            Grid.SetRow(h, 0); Grid.SetColumn(h, c);
            grid.Children.Add(h);
        }

        for (int i = 0; i < totalDays; i++)
        {
            var d = range.From.AddDays(i);
            int idx = lead + i;
            int r = idx / 7 + 1, c = idx % 7;
            days.TryGetValue(d, out var heat);
            int lvl = heat?.Intensity ?? 0;
            var cellColor = palette[Math.Clamp(lvl, 0, 4)];
            var cell = new Border
            {
                Background = UiColors.Frozen(cellColor),
                CornerRadius = new CornerRadius(5), Margin = new Thickness(2), Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = DayTooltip(d, heat),
                Child = new TextBlock
                {
                    Text = d.Day.ToString(CultureInfo.InvariantCulture), FontSize = 11.5,
                    FontWeight = lvl >= 3 ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = lvl > 0 && IsDark(cellColor) ? Brushes.White : ModernUi.InkBrush,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
            var captured = d;
            cell.MouseLeftButtonUp += (_, _) => onDayClick(captured);
            Grid.SetRow(cell, r); Grid.SetColumn(cell, c);
            grid.Children.Add(cell);
        }
        return grid;
    }

    private static UIElement GrassHeatmap(PeriodRange range, IReadOnlyDictionary<DateOnly, DayHeat> days, Action<DateOnly> onDayClick, Color[] palette)
    {
        var start = range.From.AddDays(-(int)range.From.DayOfWeek);
        var end = range.To.AddDays(6 - (int)range.To.DayOfWeek);
        int weeks = (end.DayNumber - start.DayNumber + 1) / 7;
        const double labelColWidth = 18;
        double maxPitch = weeks > 30 ? 18 : 22;
        const double minPitch = 5;
        double initialPitch = weeks > 30 ? 12 : 18;

        var outer = new StackPanel();
        var host = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
        var grid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = labelColWidth + weeks * initialPitch,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelColWidth) });
        for (int w = 0; w < weeks; w++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var dayRows = new List<RowDefinition>(7);
        for (int dow = 0; dow < 7; dow++)
        {
            var row = new RowDefinition { Height = new GridLength(initialPitch) };
            dayRows.Add(row);
            grid.RowDefinitions.Add(row);
        }

        string[] dowLabels = ["일", "", "화", "", "목", "", "토"];
        for (int dow = 0; dow < 7; dow++)
        {
            if (dowLabels[dow].Length == 0) continue;
            var dl = new TextBlock { Text = dowLabels[dow], FontSize = 9.5, Foreground = ModernUi.MutedBrush, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(dl, dow + 1); Grid.SetColumn(dl, 0);
            grid.Children.Add(dl);
        }

        var cellBorders = new List<Border>();
        int lastMonth = -1;
        for (int w = 0; w < weeks; w++)
        {
            var weekStart = start.AddDays(w * 7);
            var sample = weekStart < range.From ? range.From : weekStart;
            if (sample <= range.To && sample.Month != lastMonth)
            {
                lastMonth = sample.Month;
                var ml = new TextBlock
                {
                    Text = $"{sample.Month}월", FontSize = 9.5, Foreground = ModernUi.MutedBrush,
                    Margin = new Thickness(1, 0, 0, 3), HorizontalAlignment = HorizontalAlignment.Left,
                };
                Grid.SetRow(ml, 0); Grid.SetColumn(ml, w + 1);
                Grid.SetColumnSpan(ml, Math.Min(4, weeks - w));
                grid.Children.Add(ml);
            }

            for (int dow = 0; dow < 7; dow++)
            {
                var d = weekStart.AddDays(dow);
                if (d < range.From || d > range.To) continue;
                days.TryGetValue(d, out var heat);
                int lvl = heat?.Intensity ?? 0;
                var box = new Border
                {
                    Margin = new Thickness(1),
                    CornerRadius = new CornerRadius(2.5),
                    Background = UiColors.Frozen(palette[Math.Clamp(lvl, 0, 4)]),
                    Cursor = System.Windows.Input.Cursors.Hand,
                    ToolTip = DayTooltip(d, heat),
                };
                var captured = d;
                box.MouseLeftButtonUp += (_, _) => onDayClick(captured);
                Grid.SetRow(box, dow + 1); Grid.SetColumn(box, w + 1);
                grid.Children.Add(box);
                cellBorders.Add(box);
            }
        }

        // Adapt grid width and square row pitch to the card's actual width so a full year fits without horizontal scrolling.
        double lastWidth = -1;
        double maxGridWidth = labelColWidth + weeks * maxPitch;
        double minGridWidth = labelColWidth + weeks * minPitch;
        void FitToWidth(double hostWidth)
        {
            if (hostWidth <= labelColWidth || weeks <= 0) return;
            double targetW = Math.Clamp(hostWidth, minGridWidth, maxGridWidth);
            if (Math.Abs(targetW - lastWidth) < 0.5) return;
            lastWidth = targetW;

            grid.Width = targetW;
            double pitch = (targetW - labelColWidth) / weeks;
            var rowH = new GridLength(pitch);
            foreach (var row in dayRows) row.Height = rowH;

            double m = pitch >= 15 ? 1.25 : pitch >= 9 ? 1.0 : 0.5;
            double cr = pitch >= 12 ? 2.5 : pitch >= 8 ? 2.0 : 1.0;
            var margin = new Thickness(m);
            var radius = new CornerRadius(cr);
            foreach (var b in cellBorders)
            {
                b.Margin = margin;
                b.CornerRadius = radius;
            }
        }

        host.Children.Add(grid);
        host.SizeChanged += (_, e) => FitToWidth(e.NewSize.Width);
        if (weeks > 60)
            outer.Children.Add(new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = host });
        else
            outer.Children.Add(host);

        // Legend
        var legend = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
        legend.Children.Add(new TextBlock { Text = "적음 ", FontSize = 10, Foreground = ModernUi.MutedBrush, VerticalAlignment = VerticalAlignment.Center });
        foreach (var c in palette)
            legend.Children.Add(new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(2), Background = UiColors.Frozen(c), Margin = new Thickness(2, 0, 2, 0) });
        legend.Children.Add(new TextBlock { Text = " 많음 (칸 클릭 → 달력 이동)", FontSize = 10, Foreground = ModernUi.MutedBrush, VerticalAlignment = VerticalAlignment.Center });
        outer.Children.Add(legend);
        return outer;
    }

    private static string DayTooltip(DateOnly d, DayHeat? heat)
    {
        if (heat is null || (heat.EventCount == 0 && heat.TodoTotal == 0 && heat.JournalCount == 0))
            return $"{d:yyyy-MM-dd}: 기록 없음";
        var parts = new List<string>();
        if (heat.EventCount > 0) parts.Add($"일정 {heat.EventCount}건 ({PeriodStatsCalculator.FormatDuration(heat.Minutes)})");
        if (heat.TodoTotal > 0) parts.Add($"할 일 {heat.TodoDone}/{heat.TodoTotal}");
        if (heat.JournalCount > 0) parts.Add($"일지 {heat.JournalCount}건");
        return $"{d:yyyy-MM-dd} — " + string.Join(" · ", parts);
    }
}
