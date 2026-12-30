using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DeskCal.Ai;
using DeskCal.Core;
using Brushes = System.Windows.Media.Brushes;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;

namespace DeskCal.App;

/// <summary>Stateless card builders for the unified Dashboard overview &amp; goal progress bars.</summary>
internal static class DashboardCards
{
    public static UIElement BuildInsightsCard(
        IReadOnlyList<DashboardInsight> insights,
        AiDashboardBrief? aiBrief,
        string? aiError,
        bool aiLoading,
        Action requestAi,
        Action<DashboardInsight> onAction)
    {
        var stack = new StackPanel();
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var modePill = ModernUi.Pill(aiBrief is not null ? "AI 심층 분석 반영" : "자동 진단",
            ModernUi.AccentBrush, ModernUi.AccentSoftBrush, ModernUi.AccentBorderBrush);
        modePill.Margin = new Thickness(0, 0, 6, 0);
        right.Children.Add(modePill);
        var aiRunBtn = ModernUi.ChipBtn(aiLoading ? "분석 중…" : (aiBrief is not null ? "다시 분석" : "✨ AI 심층 인사이트"), (_, _) => requestAi());
        aiRunBtn.Background = ModernUi.AccentSoftBrush;
        aiRunBtn.BorderBrush = ModernUi.AccentBorderBrush;
        aiRunBtn.Foreground = ModernUi.AccentBrush;
        aiRunBtn.FontWeight = FontWeights.SemiBold;
        aiRunBtn.IsEnabled = !aiLoading;
        right.Children.Add(aiRunBtn);
        DockPanel.SetDock(right, Dock.Right);
        head.Children.Add(right);
        head.Children.Add(new TextBlock
        {
            Text = "인사이트 & 진단", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.InkBrush, VerticalAlignment = VerticalAlignment.Center,
        });
        stack.Children.Add(head);

        foreach (var ins in insights)
        {
            var (badge, fg, bg, border) = ins.Severity switch
            {
                InsightSeverity.Warning => ("주의", ModernUi.WarnBrush, ModernUi.WarnSoftBrush, ModernUi.WarnBrush),
                InsightSeverity.Action => ("제안", ModernUi.AccentBrush, ModernUi.AccentSoftBrush, ModernUi.AccentBorderBrush),
                InsightSeverity.Positive => ("긍정", ModernUi.SuccessBrush, ModernUi.SuccessSoftBrush, ModernUi.SuccessBrush),
                _ => ("인사이트", ModernUi.MutedBrush, ModernUi.HoverBrush, ModernUi.LineBrush),
            };

            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            var pill = ModernUi.Pill(badge, fg, bg, border);
            pill.VerticalAlignment = VerticalAlignment.Top;
            pill.Margin = new Thickness(0, 1, 8, 0);
            DockPanel.SetDock(pill, Dock.Left);
            row.Children.Add(pill);

            if (ins.Action != InsightActionKind.None && !string.IsNullOrEmpty(ins.ActionLabel))
            {
                var cap = ins;
                var actBtn = ModernUi.ChipBtn(ins.ActionLabel + " →", (_, _) => onAction(cap));
                actBtn.VerticalAlignment = VerticalAlignment.Center;
                actBtn.Margin = new Thickness(8, 0, 0, 0);
                DockPanel.SetDock(actBtn, Dock.Right);
                row.Children.Add(actBtn);
            }

            var txtStack = new StackPanel();
            txtStack.Children.Add(new TextBlock { Text = ins.Title, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.InkBrush, TextWrapping = TextWrapping.Wrap });
            txtStack.Children.Add(new TextBlock { Text = ins.Detail, FontSize = 11.5, Foreground = ModernUi.MutedBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0) });
            row.Children.Add(txtStack);
            stack.Children.Add(row);
        }

        if (aiLoading)
        {
            stack.Children.Add(new Border
            {
                Background = ModernUi.AccentSoftBrush, BorderBrush = ModernUi.AccentBorderBrush, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 8, 0, 0),
                Child = new TextBlock { Text = "AI가 기간 통계·목표·일지를 종합해 패턴과 실행 제안을 분석하는 중…", FontSize = 12, Foreground = ModernUi.AccentBrush },
            });
        }
        else if (aiBrief is not null)
        {
            var aiPanel = new StackPanel();
            if (aiBrief.Summary.Length > 0)
                aiPanel.Children.Add(new TextBlock { Text = aiBrief.Summary, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.InkBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
            if (aiBrief.Findings.Count > 0)
            {
                aiPanel.Children.Add(ModernUi.FieldLabel("AI 패턴 진단", new Thickness(0, 2, 0, 3)));
                foreach (var f in aiBrief.Findings) aiPanel.Children.Add(BulletLine(f));
            }
            if (aiBrief.Actions.Count > 0)
            {
                aiPanel.Children.Add(ModernUi.FieldLabel("다음 기간 실행 제안", new Thickness(0, 6, 0, 3)));
                foreach (var a in aiBrief.Actions) aiPanel.Children.Add(BulletLine(a));
            }
            aiPanel.Children.Add(new TextBlock { Text = "사실 대조 검증을 통과한 AI 인사이트입니다.", FontSize = 10.5, Foreground = ModernUi.MutedBrush, Margin = new Thickness(0, 6, 0, 0) });
            stack.Children.Add(new Border
            {
                Background = ModernUi.AccentSoftBrush, BorderBrush = ModernUi.AccentBorderBrush, BorderThickness = new Thickness(1.2),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 8), Margin = new Thickness(0, 8, 0, 0),
                Child = aiPanel,
            });
        }
        else if (!string.IsNullOrEmpty(aiError))
        {
            stack.Children.Add(new TextBlock
            {
                Text = aiError, FontSize = 11.5, Foreground = ModernUi.MutedBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
            });
        }

        return ModernUi.Card(stack, new Thickness(14, 12, 14, 12), new Thickness(0, 0, 0, 10));
    }

    public static UIElement BuildKpiStrip(PeriodReport report, Tag? selTag)
    {
        var cur = report.Current;
        var delta = report.Delta;
        var kpiGrid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 6, Margin = new Thickness(-4, 0, -4, 10) };
        kpiGrid.Children.Add(KpiCard("일정", $"{cur.EventCount}건", FormatPctDelta(delta.EventPct, delta.EventDiff, "건")));
        kpiGrid.Children.Add(KpiCard("일정 시간", PeriodStatsCalculator.FormatDuration(cur.TimedEventMinutes),
            FormatPctDelta(delta.MinutesPct, delta.MinutesDiff / 60, "시간"),
            cur.HasOverlapDelta ? $"순수 {PeriodStatsCalculator.FormatDuration(cur.UnionBusyMinutes)}" : null));
        kpiGrid.Children.Add(KpiCard("할 일 완료율", cur.TodoCompletionRate is { } r ? $"{Math.Round(r * 100)}%" : "—",
            delta.TodoRateDiffPt is { } pt ? $"{(pt >= 0 ? "▲" : "▼")} {Math.Abs(Math.Round(pt))}%p" : $"{cur.TodoDone}/{cur.TodoTotal}",
            cur.TodoTotal > 0 ? $"{cur.TodoDone}/{cur.TodoTotal}개" : null,
            deltaPositive: delta.TodoRateDiffPt is >= 0));
        kpiGrid.Children.Add(KpiCard("미룬 횟수", $"{cur.PutOffCount}회",
            delta.PutOffDiff == 0 ? "변동 없음" : $"{(delta.PutOffDiff > 0 ? "▲" : "▼")} {Math.Abs(delta.PutOffDiff)}회",
            deltaPositive: delta.PutOffDiff <= 0));
        kpiGrid.Children.Add(KpiCard("업무 여유율", $"{Math.Round(cur.Rhythm.FreeRatio * 100)}%",
            $"평균 빈 시간 {PeriodStatsCalculator.FormatDuration(cur.Rhythm.AvgLongestFreeMinutes)}", neutralSub: true));

        var goalRow = selTag is not null ? cur.Topics.FirstOrDefault(t => t.Id == selTag.Id && t.GoalLabel is not null) : null;
        if (goalRow is not null)
        {
            int gp = goalRow.GoalTarget is > 0 ? (int)Math.Round(100.0 * (goalRow.GoalAchieved ?? 0) / goalRow.GoalTarget.Value) : 0;
            kpiGrid.Children.Add(KpiCard($"#{selTag!.Name} 목표", $"{gp}%", goalRow.GoalLabel!,
                cur.Journal is { } jsG ? $"일지 {jsG.TotalEntries}건 · 연속 {jsG.CurrentStreak}일" : null,
                deltaPositive: gp >= 100));
        }
        else if (cur.Journal is { } jsKpi)
        {
            kpiGrid.Children.Add(KpiCard("일지 · 연속 기록", $"{jsKpi.CurrentStreak}일",
                $"기록 {jsKpi.TotalEntries}건 (최장 {jsKpi.LongestStreak}일)",
                jsKpi.AvgRating is { } ar ? $"평균 ★{ar:0.0}" : null, neutralSub: true));
        }
        else
        {
            kpiGrid.Children.Add(KpiCard("종일·다일", $"{cur.AllDaySpanDays}일",
                cur.AllDayOrMultiDayCount > 0 ? $"{cur.AllDayOrMultiDayCount}건" : "없음", neutralSub: true));
        }
        return kpiGrid;
    }

    public static UIElement BuildYearBanner(PeriodReport report)
    {
        var cur = report.Current;
        var bestMonth = cur.Trends.OrderByDescending(b => b.TimedMinutes).ThenByDescending(b => b.EventCount).FirstOrDefault();
        var yirStack = new StackPanel();
        yirStack.Children.Add(new TextBlock
        {
            Text = $"🏆 {report.Range.From.Year}년 올해의 기록",
            FontSize = 14.5, FontWeight = FontWeights.Bold, Foreground = ModernUi.AccentBrush, Margin = new Thickness(0, 0, 0, 6),
        });
        var yirGrid = new WrapPanel();
        void YirBadge(string txt)
        {
            var p = ModernUi.Pill(txt, ModernUi.InkBrush, Brushes.White, ModernUi.AccentBorderBrush);
            p.Margin = new Thickness(0, 0, 6, 4);
            yirGrid.Children.Add(p);
        }
        if (cur.Highlights.MostActiveTopicName is { } mt) YirBadge($"최다 주제 #{mt}");
        if (bestMonth is not null && (bestMonth.TimedMinutes > 0 || bestMonth.EventCount > 0))
            YirBadge($"가장 바빴던 달 {bestMonth.Label} ({PeriodStatsCalculator.FormatDuration(bestMonth.TimedMinutes)})");
        YirBadge($"총 일정 시간 {PeriodStatsCalculator.FormatDuration(cur.TimedEventMinutes)}");
        if (cur.AllDaySpanDays > 0) YirBadge($"다일·종일 {cur.AllDaySpanDays}일");
        if (cur.Journal is { LongestStreak: > 0 } js0) YirBadge($"최장 연속 일지 {js0.LongestStreak}일");
        if (report.Delta.MinutesPct is { } mp) YirBadge($"전년 대비 {(mp >= 0 ? "+" : "")}{Math.Round(mp)}%");
        yirStack.Children.Add(yirGrid);
        return new Border
        {
            Background = ModernUi.AccentSoftBrush, BorderBrush = ModernUi.AccentBorderBrush, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 8), Margin = new Thickness(0, 0, 0, 10),
            Child = yirStack,
        };
    }

    public static UIElement BuildTopicAndTrendRow(
        Window win,
        DashboardHost host,
        PeriodReport report,
        string? filterTagId,
        bool topicByCount,
        bool trendByTodo,
        Action toggleTopicMode,
        Action toggleTrendMode,
        Action<string?> onTopicDrilldown,
        Action onCleanedUp)
    {
        var cur = report.Current;
        var delta = report.Delta;
        var rowBC = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        rowBC.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowBC.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        rowBC.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });

        var bPanel = new StackPanel();
        var bHead = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var toggleTopicBtn = ModernUi.ChipBtn(topicByCount ? "건수 기준" : "시간 기준", (_, _) => toggleTopicMode());
        DockPanel.SetDock(toggleTopicBtn, Dock.Right);
        bHead.Children.Add(toggleTopicBtn);
        bHead.Children.Add(new TextBlock
        {
            Text = cur.UsedColorFallback ? "색상별 분포 (주제 미설정)" : "주제별 분포",
            FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.InkBrush, VerticalAlignment = VerticalAlignment.Center,
        });
        bPanel.Children.Add(bHead);

        if (cur.UsedColorFallback)
        {
            var hintRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            hintRow.Children.Add(new TextBlock { Text = "등록된 주제가 없어 일정 색상별로 표시합니다.", FontSize = 11.5, Foreground = ModernUi.MutedBrush, VerticalAlignment = VerticalAlignment.Center });
            if (host.OpenTagSettings is { } openTags)
            {
                var btn = ModernUi.ChipBtn("주제 설정", (_, _) => openTags());
                btn.Margin = new Thickness(8, 0, 0, 0);
                hintRow.Children.Add(btn);
            }
            bPanel.Children.Add(hintRow);
        }

        var slices = cur.Topics.Select(t => new Charts.Slice(
            t.Name, t.Color,
            topicByCount ? (t.EventCount + t.TodoTotal) : t.TimedMinutes,
            $"{t.Name}: 일정 {t.EventCount}건 ({PeriodStatsCalculator.FormatDuration(t.TimedMinutes)}) · 할 일 {t.TodoDone}/{t.TodoTotal}")).ToList();

        var bBody = new Grid();
        bBody.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bBody.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var donut = Charts.Donut(slices, 148,
            topicByCount ? $"{cur.EventCount + cur.TodoTotal}건" : PeriodStatsCalculator.FormatDuration(cur.TimedEventMinutes),
            topicByCount ? "전체 항목" : "일정 시간");
        donut.Margin = new Thickness(0, 0, 14, 0);
        bBody.Children.Add(donut);

        var legend = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        foreach (var t in cur.Topics.Take(7))
        {
            double pct = (topicByCount ? t.ShareOfCount : t.ShareOfMinutes) * 100;
            var lrow = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var valTxt = new TextBlock
            {
                Text = topicByCount ? $"{t.EventCount + t.TodoTotal}건 ({Math.Round(pct)}%)" : $"{PeriodStatsCalculator.FormatDuration(t.TimedMinutes)} ({Math.Round(pct)}%)",
                FontSize = 11.5, Foreground = ModernUi.MutedBrush, VerticalAlignment = VerticalAlignment.Center,
            };
            DockPanel.SetDock(valTxt, Dock.Right);
            lrow.Children.Add(valTxt);
            var nameRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            nameRow.Children.Add(new Border
            {
                Width = 9, Height = 9, CornerRadius = new CornerRadius(4.5),
                Background = UiColors.Frozen(UiColors.Parse(t.Color, ModernUi.AccentColor)),
                Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
            });
            string extra = t.GoalLabel is not null ? $"  🎯{t.GoalLabel}" : t.TodoRate is { } tr ? $"  ✓{Math.Round(tr * 100)}%" : "";
            nameRow.Children.Add(new TextBlock
            {
                Text = (string.IsNullOrEmpty(t.Icon) ? "" : t.Icon + " ") + t.Name + extra,
                FontSize = 12, Foreground = ModernUi.InkBrush, TextTrimming = TextTrimming.CharacterEllipsis,
            });
            lrow.Children.Add(nameRow);
            if (!cur.UsedColorFallback && t.Id != PeriodStatsCalculator.UncategorizedId)
            {
                lrow.Cursor = Cursors.Hand;
                lrow.ToolTip = $"클릭하여 #{t.Name} 주제로 드릴다운";
                string capId = t.Id;
                lrow.MouseLeftButtonUp += (_, _) => onTopicDrilldown(filterTagId == capId ? null : capId);
            }
            legend.Children.Add(lrow);
        }
        if (cur.Topics.Count == 0)
            legend.Children.Add(new TextBlock { Text = "이 기간에 기록된 일정·할 일이 없습니다.", Foreground = ModernUi.MutedBrush, FontSize = 12 });
        Grid.SetColumn(legend, 1);
        bBody.Children.Add(legend);
        bPanel.Children.Add(bBody);

        if (delta.BiggestMovers.Count > 0)
        {
            var movers = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            movers.Children.Add(new TextBlock { Text = "변화 큰 주제: ", FontSize = 11.5, Foreground = ModernUi.MutedBrush, VerticalAlignment = VerticalAlignment.Center });
            foreach (var m in delta.BiggestMovers)
            {
                string sign = m.DeltaMinutes > 0 ? "▲" : "▼";
                movers.Children.Add(new TextBlock
                {
                    Text = $"{m.Name} {sign}{PeriodStatsCalculator.FormatDuration(Math.Abs(m.DeltaMinutes))}  ",
                    FontSize = 11.5, FontWeight = FontWeights.SemiBold,
                    Foreground = m.DeltaMinutes > 0 ? ModernUi.AccentBrush : ModernUi.MutedBrush,
                });
            }
            bPanel.Children.Add(movers);
        }
        if (cur.UncategorizedCount > 0 && !cur.UsedColorFallback)
        {
            var uncRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            uncRow.Children.Add(new TextBlock
            {
                Text = $"미분류 {cur.UncategorizedCount}건 ({Math.Round(cur.UncategorizedRatio * 100)}%)",
                FontSize = 11.5, Foreground = ModernUi.MutedBrush, VerticalAlignment = VerticalAlignment.Center,
            });
            if (host.SuggestUncategorized is not null && host.ApplyTagSuggestions is not null)
            {
                var cleanBtn = ModernUi.ChipBtn("미분류 자동 추천 정리", (_, _) =>
                {
                    var sugs = host.SuggestUncategorized();
                    if (TagCleanupDialog.Show(win, sugs, host.ApplyTagSuggestions) > 0) onCleanedUp();
                });
                cleanBtn.Margin = new Thickness(8, 0, 0, 0);
                uncRow.Children.Add(cleanBtn);
            }
            bPanel.Children.Add(uncRow);
        }

        var bCard = ModernUi.Card(bPanel, new Thickness(14, 12, 14, 12), new Thickness(0));
        Grid.SetColumn(bCard, 0);
        rowBC.Children.Add(bCard);

        var cPanel = new StackPanel();
        var cHead = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var toggleTrendBtn = ModernUi.ChipBtn(trendByTodo ? "할 일 완료" : "일정 시간", (_, _) => toggleTrendMode());
        DockPanel.SetDock(toggleTrendBtn, Dock.Right);
        cHead.Children.Add(toggleTrendBtn);
        cHead.Children.Add(new TextBlock
        {
            Text = trendByTodo ? "할 일 완료 추세" : "기간별 일정 시간 추세",
            FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.InkBrush, VerticalAlignment = VerticalAlignment.Center,
        });
        cPanel.Children.Add(cHead);

        var colorById = cur.Topics.ToDictionary(t => t.Id, t => t.Color, StringComparer.Ordinal);
        var barCols = cur.Trends.Select(b =>
        {
            if (trendByTodo)
            {
                return new Charts.BarColumn(b.Label,
                    [new Charts.BarSegment("완료", "#16A34A", b.TodoDone), new Charts.BarSegment("미완료", "#CBD5E1", Math.Max(0, b.TodoTotal - b.TodoDone))],
                    b.TodoTotal,
                    $"{b.Label} ({b.From:M/d}~{b.To:M/d}): 할 일 {b.TodoDone}/{b.TodoTotal}");
            }
            var segs = b.MinutesByTopic
                .OrderByDescending(kv => kv.Value)
                .Select(kv => new Charts.BarSegment(kv.Key, colorById.GetValueOrDefault(kv.Key, "#4C8DFF"), kv.Value))
                .ToList();
            return new Charts.BarColumn(b.Label, segs, b.TimedMinutes,
                $"{b.Label} ({b.From:M/d}~{b.To:M/d}): 일정 {b.EventCount}건 · {PeriodStatsCalculator.FormatDuration(b.TimedMinutes)}");
        }).ToList();

        cPanel.Children.Add(Charts.StackedBars(barCols, 152));
        var cCard = ModernUi.Card(cPanel, new Thickness(14, 12, 14, 12), new Thickness(0));
        Grid.SetColumn(cCard, 2);
        rowBC.Children.Add(cCard);
        return rowBC;
    }

    public static UIElement BuildRhythmAndExecutionRow(PeriodStats cur, Action? openRollover)
    {
        var rowDF = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        rowDF.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
        rowDF.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        rowDF.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var dPanel = new StackPanel();
        dPanel.Children.Add(new TextBlock { Text = "리듬과 패턴", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.InkBrush, Margin = new Thickness(0, 0, 0, 8) });
        dPanel.Children.Add(Charts.WeekdayHourHeatmap(cur.Rhythm.WeekdayHourHeat));
        var rhythmMetrics = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        void AddStatPill(string label)
        {
            var p = ModernUi.Pill(label, ModernUi.InkBrush, ModernUi.HoverBrush, ModernUi.LineBrush);
            p.Margin = new Thickness(0, 0, 6, 4);
            rhythmMetrics.Children.Add(p);
        }
        AddStatPill($"파편화 틈(<30분) {cur.Rhythm.FragmentedGaps}회");
        AddStatPill($"주말·공휴일 {cur.Rhythm.WeekendOrHolidayEvents}건");
        if (cur.Rhythm.EarlyMorningEvents > 0) AddStatPill($"07시 전 {cur.Rhythm.EarlyMorningEvents}건");
        if (cur.Rhythm.LateNightEvents > 0) AddStatPill($"21시 후 {cur.Rhythm.LateNightEvents}건");
        if (cur.Rhythm.ClashCount > 0) AddStatPill($"⚠ 겹침 {cur.Rhythm.ClashCount}건");
        dPanel.Children.Add(rhythmMetrics);
        if (cur.Rhythm.BusiestDays.Count > 0)
        {
            dPanel.Children.Add(new TextBlock
            {
                Text = "가장 바빴던 날: " + string.Join(" · ", cur.Rhythm.BusiestDays.Select(x => $"{x.Day:M/d}({x.EventCount}건, {PeriodStatsCalculator.FormatDuration(x.Minutes)})")),
                FontSize = 11.5, Foreground = ModernUi.MutedBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0),
            });
        }
        var dCard = ModernUi.Card(dPanel, new Thickness(14, 12, 14, 12), new Thickness(0));
        Grid.SetColumn(dCard, 0);
        rowDF.Children.Add(dCard);

        var fPanel = new StackPanel();
        var fHead = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        if (openRollover is not null && cur.RemainingOpen > 0)
        {
            var rb = ModernUi.ChipBtn($"미완료 정리 ({cur.RemainingOpen})", (_, _) => openRollover());
            DockPanel.SetDock(rb, Dock.Right);
            fHead.Children.Add(rb);
        }
        fHead.Children.Add(new TextBlock { Text = "할 일 실행력", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.InkBrush, VerticalAlignment = VerticalAlignment.Center });
        fPanel.Children.Add(fHead);

        fPanel.Children.Add(new TextBlock
        {
            Text = cur.TodoTotal == 0
                ? "이 기간에 등록된 할 일이 없습니다."
                : $"전체 {cur.TodoTotal}개 중 {cur.TodoDone}개 완료 ({Math.Round((cur.TodoCompletionRate ?? 0) * 100)}%) · 남은 미완료 {cur.RemainingOpen}개",
            FontSize = 12.5, Foreground = ModernUi.InkBrush, Margin = new Thickness(0, 0, 0, 6),
        });

        if (cur.ActivitySince is null)
        {
            fPanel.Children.Add(new TextBlock { Text = "※ 활동 로그가 아직 없어 작성·미룸 횟수는 앞으로 쌓입니다.", FontSize = 11.5, Foreground = ModernUi.MutedBrush, Margin = new Thickness(0, 0, 0, 6) });
        }
        else
        {
            fPanel.Children.Add(new TextBlock
            {
                Text = $"활동 기록: 새로 작성 {cur.ActivityCreated} · 완료 체크 {cur.ActivityDone} · 다른 날로 미룸 {cur.PutOffCount}회",
                FontSize = 12, Foreground = ModernUi.MutedBrush, Margin = new Thickness(0, 0, 0, 4),
            });
            if (cur.ActivitySince > cur.From)
                fPanel.Children.Add(new TextBlock
                {
                    Text = $"※ 할 일 활동 기록은 {cur.ActivitySince.Value:yyyy.M.d}부터 수집되었습니다.",
                    FontSize = 11, Foreground = ModernUi.WarnBrush, Margin = new Thickness(0, 0, 0, 6),
                });
        }

        if (cur.TopPutOff.Count > 0)
        {
            fPanel.Children.Add(ModernUi.FieldLabel("가장 많이 미룬 할 일", new Thickness(0, 6, 0, 4)));
            foreach (var p in cur.TopPutOff)
                fPanel.Children.Add(new TextBlock
                {
                    Text = $"• {p.Content}  ({p.Times}번 · {p.FromDay[5..].Replace('-', '/')}→{p.ToDay[5..].Replace('-', '/')})",
                    FontSize = 12, Foreground = ModernUi.InkBrush, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 2),
                });
        }
        if (cur.SeriesAdherence.Count > 0)
        {
            fPanel.Children.Add(ModernUi.FieldLabel("반복 할 일 달성률", new Thickness(0, 8, 0, 4)));
            foreach (var s in cur.SeriesAdherence)
                fPanel.Children.Add(new TextBlock
                {
                    Text = $"• {s.SampleContent} — {s.Done}/{s.Total} ({Math.Round(s.Rate * 100)}%)",
                    FontSize = 12, Foreground = ModernUi.InkBrush, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 2),
                });
        }
        var fCard = ModernUi.Card(fPanel, new Thickness(14, 12, 14, 12), new Thickness(0));
        Grid.SetColumn(fCard, 2);
        rowDF.Children.Add(fCard);
        return rowDF;
    }

    public static UIElement BuildJournalSummaryCard(JournalPeriodStats js, Action openJournalTimeline)
    {
        var hPanel = new StackPanel();
        var hHead = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var dBtn = ModernUi.ChipBtn("타임라인 · 일지 열기 →", (_, _) => openJournalTimeline());
        DockPanel.SetDock(dBtn, Dock.Right);
        hHead.Children.Add(dBtn);
        hHead.Children.Add(new TextBlock { Text = "주제 일지 요약", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.InkBrush, VerticalAlignment = VerticalAlignment.Center });
        hPanel.Children.Add(hHead);

        var jPills = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        void JPill(string txt)
        {
            var p = ModernUi.Pill(txt, ModernUi.AccentBrush, ModernUi.AccentSoftBrush, ModernUi.AccentBorderBrush);
            p.Margin = new Thickness(0, 0, 6, 4);
            jPills.Children.Add(p);
        }
        JPill($"기록 {js.TotalEntries}건 ({js.ActiveDays}일)");
        JPill($"연속 {js.CurrentStreak}일 (최장 {js.LongestStreak}일)");
        if (js.AvgRating is { } ar) JPill($"평균 ★{ar:0.0}");
        foreach (var jt in js.ByTopic.Take(4))
        {
            string extra = jt.MetricSum is { } ms ? $" · {ms:0.#}{jt.MetricUnit ?? ""}" : "";
            JPill($"#{jt.Name} {jt.EntryCount}건{extra}");
        }
        hPanel.Children.Add(jPills);

        foreach (var ex in js.Excerpts.Take(3))
        {
            string meta = (ex.Rating is >= 1 and <= 5 ? $" ★{ex.Rating}" : "") + (ex.MetricValue is { } mv ? $" ({mv:0.#}{ex.Unit ?? ""})" : "");
            hPanel.Children.Add(BulletLine($"{ex.Day:M/d} [#{ex.TopicName}] {ex.Content}{meta}"));
        }
        return ModernUi.Card(hPanel, new Thickness(14, 12, 14, 12), new Thickness(0, 0, 0, 10));
    }

    public static UIElement BuildHighlightsAndPreviewRow(PeriodReport report)
    {
        var cur = report.Current;
        var rowGI = new Grid();
        rowGI.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGI.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        rowGI.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var gPanel = new StackPanel();
        gPanel.Children.Add(new TextBlock { Text = "하이라이트", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.InkBrush, Margin = new Thickness(0, 0, 0, 6) });
        var hl = cur.Highlights;
        if (hl.MostActiveTopicName is not null)
            gPanel.Children.Add(BulletLine($"가장 집중한 주제: #{hl.MostActiveTopicName}"));
        if (hl.LongestEvent is { } le)
            gPanel.Children.Add(BulletLine($"가장 긴 일정: {le.Title} ({le.Date:M/d}, {PeriodStatsCalculator.FormatDuration(le.Minutes)})"));
        if (hl.MultiDayEvents.Count > 0)
            gPanel.Children.Add(BulletLine("다일 일정: " + string.Join(" · ", hl.MultiDayEvents.Take(3).Select(m => $"{m.Title}({m.Days}일)"))));
        if (hl.Countdowns.Count > 0)
            gPanel.Children.Add(BulletLine("기간 내 D-day: " + string.Join(" · ", hl.Countdowns.Take(4).Select(c => $"{c.Date:M/d} {c.Title}"))));
        if (hl.Holidays.Count > 0)
            gPanel.Children.Add(BulletLine($"공휴일 {hl.Holidays.Count}일: " + string.Join(", ", hl.Holidays.Take(5).Select(h => $"{h.Date:M/d} {h.Name}")) + (hl.Holidays.Count > 5 ? " …" : "")));
        if (hl.FirstEvent is { } fe && hl.LastEvent is { } la)
            gPanel.Children.Add(BulletLine($"첫 일정 {fe.Date:M/d} {fe.Title}  /  마지막 {la.Date:M/d} {la.Title}"));
        if (gPanel.Children.Count == 1)
            gPanel.Children.Add(new TextBlock { Text = "표시할 하이라이트가 없습니다.", FontSize = 12, Foreground = ModernUi.MutedBrush });
        var gCard = ModernUi.Card(gPanel, new Thickness(14, 12, 14, 12), new Thickness(0));
        Grid.SetColumn(gCard, 0);
        rowGI.Children.Add(gCard);

        var iPanel = new StackPanel();
        var np = report.NextPreview;
        iPanel.Children.Add(new TextBlock { Text = $"다음 기간 미리보기 ({np.NextRange.Label})", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.InkBrush, Margin = new Thickness(0, 0, 0, 6) });
        iPanel.Children.Add(BulletLine($"예정된 일정 {np.UpcomingEvents}건 · 총 {PeriodStatsCalculator.FormatDuration(np.UpcomingMinutes)}"));
        if (np.BusiestWeek is { } bw)
            iPanel.Children.Add(BulletLine($"가장 바빠 보이는 주: {bw.WeekStart:M/d} 주 ({bw.EventCount}건, {PeriodStatsCalculator.FormatDuration(bw.Minutes)})"));
        if (np.UpcomingCountdowns.Count > 0)
            iPanel.Children.Add(BulletLine("다가오는 D-day: " + string.Join(" · ", np.UpcomingCountdowns.Take(3).Select(c => $"{c.Label} {c.Title}"))));
        var iCard = ModernUi.Card(iPanel, new Thickness(14, 12, 14, 12), new Thickness(0));
        Grid.SetColumn(iCard, 2);
        rowGI.Children.Add(iCard);
        return rowGI;
    }

    public static UIElement BuildGoalProgressBar(TopicBreakdownRow gt, Action? onClick)
    {
        double ratio = gt.GoalTarget is > 0 ? Math.Clamp((double)(gt.GoalAchieved ?? 0) / gt.GoalTarget.Value, 0.0, 1.0) : 0;
        int pct = gt.GoalTarget is > 0 ? (int)Math.Round(100.0 * (gt.GoalAchieved ?? 0) / gt.GoalTarget.Value) : 0;
        var barColor = UiColors.Frozen(UiColors.Parse(gt.Color, ModernUi.AccentColor));

        var g = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });

        var labelDock = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var rightLbl = new TextBlock { Text = $"{gt.GoalLabel} ({pct}%)", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = pct >= 100 ? ModernUi.SuccessBrush : ModernUi.InkBrush };
        DockPanel.SetDock(rightLbl, Dock.Right);
        labelDock.Children.Add(rightLbl);
        labelDock.Children.Add(new TextBlock { Text = $"🎯 #{gt.Name} 목표 진행률", FontSize = 12, Foreground = ModernUi.MutedBrush });
        Grid.SetRow(labelDock, 0);
        g.Children.Add(labelDock);

        var track = new Grid();
        track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, ratio), GridUnitType.Star) });
        track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, 1.0 - ratio), GridUnitType.Star) });
        var bg = new Border { Background = ModernUi.HoverBrush, CornerRadius = new CornerRadius(4) };
        Grid.SetColumnSpan(bg, 2);
        track.Children.Add(bg);
        if (ratio > 0)
        {
            var fill = new Border { Background = barColor, CornerRadius = new CornerRadius(4) };
            Grid.SetColumn(fill, 0);
            track.Children.Add(fill);
        }
        Grid.SetRow(track, 1);
        g.Children.Add(track);

        if (onClick is not null)
        {
            g.Cursor = Cursors.Hand;
            g.MouseLeftButtonUp += (_, _) => onClick();
        }
        return g;
    }

    private static UIElement KpiCard(string title, string value, string deltaText, string? extraNote = null, bool neutralSub = false, bool deltaPositive = true)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, FontSize = 11.5, Foreground = ModernUi.MutedBrush });
        stack.Children.Add(new TextBlock { Text = value, FontSize = 18, FontWeight = FontWeights.Bold, Foreground = ModernUi.InkBrush, Margin = new Thickness(0, 3, 0, 2) });
        stack.Children.Add(new TextBlock
        {
            Text = deltaText, FontSize = 11, FontWeight = neutralSub ? FontWeights.Normal : FontWeights.SemiBold,
            Foreground = neutralSub ? ModernUi.MutedBrush : (deltaPositive ? ModernUi.SuccessBrush : ModernUi.WarnBrush),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (extraNote is not null)
            stack.Children.Add(new TextBlock { Text = extraNote, FontSize = 10.5, Foreground = ModernUi.MutedBrush, Margin = new Thickness(0, 1, 0, 0) });

        return new Border
        {
            Background = Brushes.White, BorderBrush = ModernUi.LineBrush, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(11, 9, 11, 9), Margin = new Thickness(4, 0, 4, 0),
            Child = stack,
        };
    }

    private static TextBlock BulletLine(string text) => new()
    {
        Text = "• " + text, FontSize = 12.5, Foreground = ModernUi.InkBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2),
    };

    private static string FormatPctDelta(double? pct, int diff, string unit)
    {
        if (pct is { } p) return $"{(p >= 0 ? "▲" : "▼")} {Math.Abs(Math.Round(p))}%";
        if (diff == 0) return "변동 없음";
        return $"{(diff > 0 ? "▲" : "▼")} {Math.Abs(diff)}{unit}";
    }
}
