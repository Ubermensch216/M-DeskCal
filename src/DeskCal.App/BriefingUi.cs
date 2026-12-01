using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DeskCal.Ai;
using DeskCal.Ai.Llm;
using DeskCal.Core;
using DeskCal.Data;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using ComboBox = System.Windows.Controls.ComboBox;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;

namespace DeskCal.App;

internal enum BriefingTab { Today = 0, Weekly = 1, Period = 2 }

/// <summary>What the unified briefing window needs from the app.</summary>
internal sealed record BriefingHost(
    Func<DateOnly> Today,
    Func<DateOnly, DateOnly, Briefing> Build,
    Func<DateOnly, WeeklyReview> Review,
    Func<AiSettings> Ai,
    Func<AiSettings, ILlmClient> ClientFactory,
    BriefingBackoff Backoff,
    Action<DateOnly> GoTo,
    Func<int>? OverdueCount = null,
    Action? OpenRollover = null,
    Func<PeriodRange, CompareMode, string?, PeriodReport>? BuildPeriod = null,
    Func<IReadOnlyList<Tag>>? ListTags = null,
    SettingsStore? Settings = null,
    Action? OpenTagSettings = null,
    Action<string?>? OpenTagDetail = null,
    Func<IReadOnlyList<TagSuggestion>>? SuggestUncategorized = null,
    Action<IReadOnlyList<(string Entity, string EntityId, string TagId)>>? ApplyTagSuggestions = null);

/// <summary>
/// Unified Briefing window: "오늘 브리핑", "지난 7일 돌아보기", and "기간 리포트" (monthly / quarterly / half-yearly / yearly / custom)
/// in a single window that resizes smoothly between compact briefing tabs and the wide period dashboard.
/// </summary>
internal static class BriefingWindow
{
    private const double CompactDefaultW = 620, CompactDefaultH = 640;
    private const double ReportDefaultW = 980, ReportDefaultH = 760;

    private static Window? _open;
    private static Action<BriefingTab>? _selectTab;
    internal static Window? CurrentWindow => _open;

    /// <param name="auto">Opened by the schedule, not by the user: do not take keyboard focus, and ask the model only if enabled.</param>
    public static void Show(BriefingHost host, bool auto = false, bool polishAutomatically = false, BriefingTab initialTab = BriefingTab.Today)
    {
        if (_open is not null)
        {
            _selectTab?.Invoke(initialTab);
            if (!auto) _open.Activate();
            return;
        }
        var win = Build(host, out var polish, out var selectTab, initialTab);
        _open = win;
        _selectTab = selectTab;
        win.Closed += (_, _) => { _open = null; _selectTab = null; };
        win.ShowActivated = !auto;
        win.Show();
        if (!auto) win.Activate();
        if (polishAutomatically && initialTab == BriefingTab.Today && host.Backoff.MayTry()) polish(false);
    }

    internal static Window Build(BriefingHost host, out Action<bool> polish) =>
        Build(host, out polish, out _, BriefingTab.Today);

    /// <summary>The unified window, wired but not shown.</summary>
    internal static Window Build(BriefingHost host, out Action<bool> polish, out Action<BriefingTab> selectTab, BriefingTab initialTab = BriefingTab.Today)
    {
        double compactW = LoadDim(host.Settings, "briefing.compact_w", CompactDefaultW, 560, 1200);
        double compactH = LoadDim(host.Settings, "briefing.compact_h", CompactDefaultH, 520, 1000);
        double reportW = LoadDim(host.Settings, "briefing.report_w", ReportDefaultW, 760, 1600);
        double reportH = LoadDim(host.Settings, "briefing.report_h", ReportDefaultH, 580, 1200);

        bool startWide = initialTab == BriefingTab.Period && host.BuildPeriod is not null;
        var win = new Window();
        ModernUi.ConfigureWindow(win, "브리핑", startWide ? reportW : compactW, startWide ? reportH : compactH);
        win.ResizeMode = ResizeMode.CanResize;
        win.MinWidth = 560;
        win.MinHeight = 520;

        bool resizingProgrammatically = false;
        bool inReportMode = startWide;

        void ApplyModeSize(bool reportMode)
        {
            inReportMode = reportMode;
            var wa = SystemParameters.WorkArea;
            double targetW = Math.Min(reportMode ? reportW : compactW, Math.Max(560, wa.Width - 36));
            double targetH = Math.Min(reportMode ? reportH : compactH, Math.Max(520, wa.Height - 36));
            resizingProgrammatically = true;
            try
            {
                win.Width = targetW;
                win.Height = targetH;
                if (win.IsLoaded)
                {
                    if (win.Left + win.Width > wa.Right) win.Left = Math.Max(wa.Left, wa.Right - win.Width);
                    if (win.Top + win.Height > wa.Bottom) win.Top = Math.Max(wa.Top, wa.Bottom - win.Height);
                    if (win.Left < wa.Left) win.Left = wa.Left;
                    if (win.Top < wa.Top) win.Top = wa.Top;
                }
            }
            finally { resizingProgrammatically = false; }
        }

        win.SizeChanged += (_, _) =>
        {
            if (resizingProgrammatically || !win.IsLoaded || win.WindowState != WindowState.Normal) return;
            if (inReportMode)
            {
                reportW = win.Width; reportH = win.Height;
                host.Settings?.SetInt("briefing.report_w", (int)Math.Round(reportW));
                host.Settings?.SetInt("briefing.report_h", (int)Math.Round(reportH));
            }
            else
            {
                compactW = win.Width; compactH = win.Height;
                host.Settings?.SetInt("briefing.compact_w", (int)Math.Round(compactW));
                host.Settings?.SetInt("briefing.compact_h", (int)Math.Round(compactH));
            }
        };

        // ---- Tab 1: Today Briefing ----
        var day = host.Today();
        Briefing? current = null;
        var dateText = new TextBlock { FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.InkBrush, VerticalAlignment = VerticalAlignment.Center, MinWidth = 220, TextAlignment = TextAlignment.Center };
        var polished = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14, Foreground = ModernUi.InkBrush };
        var polishedNote = new TextBlock { Foreground = ModernUi.MutedBrush, FontSize = 11.5, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
        var polishedBox = new Border
        {
            Child = new StackPanel { Children = { polished, polishedNote } }, Padding = new Thickness(14, 12, 14, 12), CornerRadius = new CornerRadius(10),
            Background = ModernUi.AccentSoftBrush, BorderBrush = ModernUi.AccentBorderBrush, BorderThickness = new Thickness(1.5),
            Margin = new Thickness(0, 0, 0, 10), Visibility = Visibility.Collapsed,
        };
        var lines = new StackPanel();
        var status = new TextBlock { Foreground = ModernUi.MutedBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        CancellationTokenSource? cts = null;

        void Refresh()
        {
            cts?.Cancel();
            current = host.Build(day, host.Today());
            dateText.Text = current.Header;
            polishedBox.Visibility = Visibility.Collapsed;
            lines.Children.Clear();
            foreach (var section in Sections(current))
                lines.Children.Add(section);
            status.Text = "";
        }

        async void Polish(bool manual)
        {
            if (current is null) return;
            var ai = host.Ai();
            if (!ai.Enabled || ai.Model.Length == 0) { if (manual) status.Text = "설정 → AI 에서 AI 를 켜고 모델을 고르면 문장을 다듬어 줍니다. 아래 목록은 그대로 읽을 수 있습니다."; return; }
            cts?.Cancel();
            cts = new CancellationTokenSource();
            var token = cts.Token;
            var shown = current;
            status.Text = "AI 가 문장을 다듬는 중… (처음에는 모델을 불러오느라 시간이 걸릴 수 있습니다)";
            try
            {
                var (text, rejected) = await BriefingNarrator.PolishAsync(shown, host.ClientFactory(ai), token);
                if (token.IsCancellationRequested || !ReferenceEquals(shown, current)) return;
                if (text is not null)
                {
                    polished.Text = text;
                    polishedNote.Text = "AI 가 다듬은 문장입니다. 일정·시각은 아래 원본 목록과 같은지 확인하세요.";
                    polishedBox.Visibility = Visibility.Visible;
                    status.Text = "";
                    host.Backoff.Succeeded();
                }
                else { status.Text = (rejected ?? "") + " 아래의 원본 목록을 그대로 보여 드립니다."; host.Backoff.Failed(); }
            }
            catch (LlmException ex) { status.Text = ex.Message; host.Backoff.Failed(); }
            catch (OperationCanceledException) { }
        }
        polish = Polish;

        void Move(int delta) { day = delta == 0 ? host.Today() : day.AddDays(delta); Refresh(); }
        var navStack = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        var prevBtn = ModernUi.ChipBtn("◀", (_, _) => Move(-1));
        var nextBtn = ModernUi.ChipBtn("▶", (_, _) => Move(1));
        var todayBtn = ModernUi.ChipBtn("오늘", (_, _) => Move(0));
        todayBtn.Margin = new Thickness(8, 0, 0, 0);
        navStack.Children.Add(prevBtn); navStack.Children.Add(dateText); navStack.Children.Add(nextBtn); navStack.Children.Add(todayBtn);
        var navCard = ModernUi.Card(navStack, new Thickness(12, 9, 12, 9));

        var rawCard = ModernUi.Card(new StackPanel
        {
            Children =
            {
                ModernUi.FieldLabel("원본 (달력에서 읽은 그대로)", new Thickness(0, 0, 0, 12)),
                lines,
            }
        }, new Thickness(16, 14, 16, 10));

        var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        actions.Children.Add(ModernUi.PrimaryBtn("AI 로 문장 다듬기", (_, _) => Polish(true)));
        actions.Children.Add(ModernUi.SecondaryBtn("달력에서 보기", (_, _) => host.GoTo(day)));
        if (host.OpenRollover is { } openRollover)
        {
            int overdue = host.OverdueCount?.Invoke() ?? 0;
            actions.Children.Add(ModernUi.SecondaryBtn(overdue > 0 ? $"미완료 정리 ({overdue}건)" : "미완료 정리", (_, _) => openRollover()));
        }
        var todayPanel = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };
        foreach (var e in new UIElement[] { navCard, polishedBox, rawCard, status, actions })
            todayPanel.Children.Add(e);

        // ---- Tab 2: Last 7 Days ----
        var tabs = new TabControl { Margin = new Thickness(12, 10, 12, 12), Background = ModernUi.BgBrush, BorderThickness = new Thickness(0) };
        var todayTab = new TabItem { Header = "오늘 브리핑", Content = new ScrollViewer { Content = todayPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };

        var reviewItems = new StackPanel();
        TabItem? periodTab = null;

        void RefreshReview()
        {
            reviewItems.Children.Clear();
            var r = host.Review(host.Today());
            int n = 0;
            foreach (var l in r.Lines())
                reviewItems.Children.Add(new TextBlock
                {
                    Text = (n++ == 0 ? "" : "• ") + l, FontWeight = n == 1 ? FontWeights.SemiBold : FontWeights.Normal, FontSize = n == 1 ? 15 : 13.5,
                    Foreground = ModernUi.InkBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
                });
            reviewItems.Children.Add(new TextBlock
            {
                Text = "끝낸 것·미룬 것의 기록은 이 기능이 켜진 날부터 쌓입니다. '미룸'은 할 일을 다른 날(더 뒤)로 옮긴 경우입니다.",
                Foreground = ModernUi.MutedBrush, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0),
            });
            if (periodTab is not null)
            {
                var linkBtn = ModernUi.SecondaryBtn("월간 · 분기 · 연간 기간 리포트 보기 →", (_, _) => tabs.SelectedItem = periodTab);
                linkBtn.Margin = new Thickness(0, 12, 0, 0);
                linkBtn.HorizontalAlignment = HorizontalAlignment.Left;
                reviewItems.Children.Add(linkBtn);
            }
        }
        var reviewCard = ModernUi.Card(reviewItems, new Thickness(16, 14, 16, 12), new Thickness(16, 14, 16, 14));
        var reviewTab = new TabItem { Header = "지난 7일 돌아보기", Content = new ScrollViewer { Content = reviewCard, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };

        tabs.Items.Add(todayTab);
        tabs.Items.Add(reviewTab);

        // ---- Tab 3: Period Report Dashboard ----
        Action? refreshPeriod = null;
        if (host.BuildPeriod is not null)
        {
            var periodContent = BuildPeriodTab(win, host, out refreshPeriod);
            periodTab = new TabItem { Header = "기간 리포트", Content = periodContent };
            tabs.Items.Add(periodTab);
        }

        void Select(BriefingTab tab)
        {
            TabItem target = tab switch
            {
                BriefingTab.Weekly => reviewTab,
                BriefingTab.Period when periodTab is not null => periodTab,
                _ => todayTab,
            };
            tabs.SelectedItem = target;
        }
        selectTab = Select;

        tabs.SelectionChanged += (_, e) =>
        {
            if (e.OriginalSource != tabs) return;
            bool wantWide = tabs.SelectedItem == periodTab;
            if (wantWide != inReportMode) ApplyModeSize(wantWide);
            if (tabs.SelectedItem == reviewTab) RefreshReview();
            else if (tabs.SelectedItem == periodTab) refreshPeriod?.Invoke();
        };

        var header = ModernUi.Header(ModernUi.Icons.Briefing, "브리핑 · 기간 리포트", "오늘 일정 요약, 지난 7일 돌아보기, 월간·분기·반기·연간 일정 분석을 한 창에서 확인합니다");
        var closeBtn = ModernUi.SecondaryBtn("닫기", (_, _) => win.Close());
        var footer = ModernUi.ActionFooter([], closeBtn);
        win.Content = ModernUi.PageShell(header, footer, tabs);
        win.PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) win.Close(); };
        win.Closed += (_, _) => cts?.Cancel();

        Refresh();
        RefreshReview();
        Select(initialTab);
        if (initialTab == BriefingTab.Period) refreshPeriod?.Invoke();
        return win;
    }

    // ---- Tab 3: Period Report Dashboard UI ------------------------------------------------------

    private static UIElement BuildPeriodTab(Window win, BriefingHost host, out Action refresh)
    {
        var kind = PeriodKind.Month;
        var range = PeriodRange.Of(PeriodKind.Month, host.Today(), host.Today());
        var compareMode = CompareMode.Previous;
        string? filterTagId = null;
        bool topicByCount = false;
        bool trendByTodo = false;
        PeriodReport? lastReport = null;

        var periodButtons = new List<(Button Btn, PeriodKind Kind)>();
        var periodLabel = new TextBlock { FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.InkBrush, VerticalAlignment = VerticalAlignment.Center, MinWidth = 150, TextAlignment = TextAlignment.Center };
        var progressSub = new TextBlock { FontSize = 11.5, Foreground = ModernUi.MutedBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };

        var customRow = new StackPanel { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
        var fromPicker = new DatePicker { Width = 128, SelectedDate = range.From.ToDateTime(TimeOnly.MinValue) };
        var toPicker = new DatePicker { Width = 128, SelectedDate = range.To.ToDateTime(TimeOnly.MinValue) };
        customRow.Children.Add(new TextBlock { Text = "기간: ", VerticalAlignment = VerticalAlignment.Center, Foreground = ModernUi.MutedBrush });
        customRow.Children.Add(fromPicker);
        customRow.Children.Add(new TextBlock { Text = "  ~  ", VerticalAlignment = VerticalAlignment.Center, Foreground = ModernUi.MutedBrush });
        customRow.Children.Add(toPicker);

        var compareBox = new ComboBox { Width = 110 };
        compareBox.Items.Add("직전 기간");
        compareBox.Items.Add("전년 동기");
        compareBox.SelectedIndex = 0;

        var tagBox = new ComboBox { Width = 140 };
        var tagIds = new List<string?> { null };

        var bodyStack = new StackPanel { Margin = new Thickness(0, 8, 0, 12) };
        var aiSummaryText = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13.5, Foreground = ModernUi.InkBrush };
        var aiSummaryNote = new TextBlock { Foreground = ModernUi.MutedBrush, FontSize = 11, Margin = new Thickness(0, 5, 0, 0), TextWrapping = TextWrapping.Wrap };
        var aiSummaryBox = new Border
        {
            Child = new StackPanel { Children = { aiSummaryText, aiSummaryNote } },
            Padding = new Thickness(14, 10, 14, 10), CornerRadius = new CornerRadius(10),
            Background = ModernUi.AccentSoftBrush, BorderBrush = ModernUi.AccentBorderBrush, BorderThickness = new Thickness(1.5),
            Margin = new Thickness(0, 8, 0, 4), Visibility = Visibility.Collapsed,
        };
        CancellationTokenSource? periodAiCts = null;
        win.Closed += (_, _) => periodAiCts?.Cancel();

        void ReloadTagDropdown()
        {
            string? keep = filterTagId;
            tagBox.Items.Clear();
            tagIds.Clear();
            tagBox.Items.Add("전체 주제");
            tagIds.Add(null);
            if (host.ListTags is not null)
            {
                foreach (var t in host.ListTags())
                {
                    tagBox.Items.Add((string.IsNullOrEmpty(t.Icon) ? "" : t.Icon + " ") + "#" + t.Name);
                    tagIds.Add(t.Id);
                }
            }
            int idx = keep is null ? 0 : tagIds.IndexOf(keep);
            tagBox.SelectedIndex = idx >= 0 ? idx : 0;
        }

        void StyleKindButtons()
        {
            foreach (var (b, k) in periodButtons)
            {
                bool on = k == kind;
                b.Background = on ? ModernUi.AccentSoftBrush : Brushes.White;
                b.BorderBrush = on ? ModernUi.AccentBrush : ModernUi.LineBrush;
                b.Foreground = on ? ModernUi.AccentBrush : ModernUi.InkBrush;
                b.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
            }
            customRow.Visibility = kind == PeriodKind.Custom ? Visibility.Visible : Visibility.Collapsed;
        }

        void RenderReport()
        {
            periodAiCts?.Cancel();
            aiSummaryBox.Visibility = Visibility.Collapsed;
            StyleKindButtons();
            var report = host.BuildPeriod!(range, compareMode, filterTagId);
            lastReport = report;
            periodLabel.Text = report.Range.Label;
            progressSub.Text = report.Range.ProgressLabel;

            bodyStack.Children.Clear();
            var cur = report.Current;
            var delta = report.Delta;

            // A. KPI Cards (6-column UniformGrid)
            var kpiGrid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 6, Margin = new Thickness(-4, 0, -4, 10) };
            kpiGrid.Children.Add(KpiCard("일정", $"{cur.EventCount}건", FormatPctDelta(delta.EventPct, delta.EventDiff, "건")));
            kpiGrid.Children.Add(KpiCard("일정 시간", PeriodStatsCalculator.FormatDuration(cur.TimedEventMinutes), FormatPctDelta(delta.MinutesPct, delta.MinutesDiff / 60, "시간"),
                cur.HasOverlapDelta ? $"순수 {PeriodStatsCalculator.FormatDuration(cur.UnionBusyMinutes)}" : null));
            kpiGrid.Children.Add(KpiCard("종일·다일", $"{cur.AllDaySpanDays}일", cur.AllDayOrMultiDayCount > 0 ? $"{cur.AllDayOrMultiDayCount}건" : "없음", neutralSub: true));
            kpiGrid.Children.Add(KpiCard("할 일 완료율", cur.TodoCompletionRate is { } r ? $"{Math.Round(r * 100)}%" : "—",
                delta.TodoRateDiffPt is { } pt ? $"{(pt >= 0 ? "▲" : "▼")} {Math.Abs(Math.Round(pt))}%p" : $"{cur.TodoDone}/{cur.TodoTotal}",
                cur.TodoTotal > 0 ? $"{cur.TodoDone}/{cur.TodoTotal}개" : null,
                deltaPositive: delta.TodoRateDiffPt is >= 0));
            kpiGrid.Children.Add(KpiCard("미룬 횟수", $"{cur.PutOffCount}회",
                delta.PutOffDiff == 0 ? "변동 없음" : $"{(delta.PutOffDiff > 0 ? "▲" : "▼")} {Math.Abs(delta.PutOffDiff)}회",
                deltaPositive: delta.PutOffDiff <= 0));
            kpiGrid.Children.Add(KpiCard("업무 여유율", $"{Math.Round(cur.Rhythm.FreeRatio * 100)}%",
                $"평균 빈 시간 {PeriodStatsCalculator.FormatDuration(cur.Rhythm.AvgLongestFreeMinutes)}", neutralSub: true));
            bodyStack.Children.Add(kpiGrid);

            // Annual "올해의 기록" highlight banner (M5)
            if (report.Range.Kind == PeriodKind.Year)
            {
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
                if (delta.MinutesPct is { } mp) YirBadge($"전년 대비 {(mp >= 0 ? "+" : "")}{Math.Round(mp)}%");
                yirStack.Children.Add(yirGrid);
                bodyStack.Children.Add(new Border
                {
                    Background = ModernUi.AccentSoftBrush, BorderBrush = ModernUi.AccentBorderBrush, BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 8), Margin = new Thickness(0, 0, 0, 10),
                    Child = yirStack,
                });
            }

            // B + C: Two-column row — Topic Breakdown (Donut) + Trend Stacked Bars
            var rowBC = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            rowBC.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowBC.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            rowBC.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });

            // Section B: Topic Breakdown
            var bPanel = new StackPanel();
            var bHead = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var toggleTopicMode = ModernUi.ChipBtn(topicByCount ? "건수 기준" : "시간 기준", (_, _) => { topicByCount = !topicByCount; RenderReport(); });
            DockPanel.SetDock(toggleTopicMode, Dock.Right);
            bHead.Children.Add(toggleTopicMode);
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
                        if (TagCleanupDialog.Show(win, sugs, host.ApplyTagSuggestions) > 0) RenderReport();
                    });
                    cleanBtn.Margin = new Thickness(8, 0, 0, 0);
                    uncRow.Children.Add(cleanBtn);
                }
                bPanel.Children.Add(uncRow);
            }

            var bCard = ModernUi.Card(bPanel, new Thickness(14, 12, 14, 12), new Thickness(0));
            Grid.SetColumn(bCard, 0);
            rowBC.Children.Add(bCard);

            // Section C: Trend Stacked Bars
            var cPanel = new StackPanel();
            var cHead = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var toggleTrend = ModernUi.ChipBtn(trendByTodo ? "할 일 완료" : "일정 시간", (_, _) => { trendByTodo = !trendByTodo; RenderReport(); });
            DockPanel.SetDock(toggleTrend, Dock.Right);
            cHead.Children.Add(toggleTrend);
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
            bodyStack.Children.Add(rowBC);

            // Section E: Calendar Heatmap
            var heatPanel = new StackPanel();
            heatPanel.Children.Add(new TextBlock
            {
                Text = report.Range.Kind == PeriodKind.Year ? "연간 활동 히트맵" : "달력 활동 히트맵",
                FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.InkBrush, Margin = new Thickness(0, 0, 0, 8),
            });
            string? heatColor = filterTagId is null ? null : host.ListTags?.Invoke().FirstOrDefault(t => t.Id == filterTagId)?.Color;
            heatPanel.Children.Add(Charts.CalendarHeatmap(report.Range, cur.DailyHeat, d => host.GoTo(d), heatColor));
            bodyStack.Children.Add(ModernUi.Card(heatPanel, new Thickness(14, 12, 14, 12), new Thickness(0, 0, 0, 10)));

            // Section D + F: Rhythm & To-Do Execution
            var rowDF = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            rowDF.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
            rowDF.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            rowDF.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // D. Rhythm & Pattern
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

            // F. To-Do Execution
            var fPanel = new StackPanel();
            var fHead = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            if (host.OpenRollover is { } openRoll && cur.RemainingOpen > 0)
            {
                var rb = ModernUi.ChipBtn($"미완료 정리 ({cur.RemainingOpen})", (_, _) => openRoll());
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
            bodyStack.Children.Add(rowDF);

            // Section H: Topic Journal (M4)
            if (cur.Journal is { } js)
            {
                var hPanel = new StackPanel();
                var hHead = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
                if (host.OpenTagDetail is { } openDetail)
                {
                    var dBtn = ModernUi.ChipBtn("주제 모아보기 →", (_, _) => openDetail(filterTagId));
                    DockPanel.SetDock(dBtn, Dock.Right);
                    hHead.Children.Add(dBtn);
                }
                hHead.Children.Add(new TextBlock { Text = "주제 일지", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.InkBrush, VerticalAlignment = VerticalAlignment.Center });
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
                bodyStack.Children.Add(ModernUi.Card(hPanel, new Thickness(14, 12, 14, 12), new Thickness(0, 0, 0, 10)));
            }

            // Section G + I: Highlights + Next Period Preview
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
                iPanel.Children.Add(BulletLine("다가오는 D-day: " + string.Join(" · ", np.UpcomingCountdowns.Select(c => $"{c.Label} {c.Title}"))));
            var iCard = ModernUi.Card(iPanel, new Thickness(14, 12, 14, 12), new Thickness(0));
            Grid.SetColumn(iCard, 2);
            rowGI.Children.Add(iCard);
            bodyStack.Children.Add(rowGI);
        }

        // Toolbar row
        var kindWrap = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (lbl, pk) in new[] { ("월간", PeriodKind.Month), ("분기", PeriodKind.Quarter), ("반기", PeriodKind.HalfYear), ("연간", PeriodKind.Year), ("직접", PeriodKind.Custom) })
        {
            var captured = pk;
            var btn = ModernUi.ChipBtn(lbl, (_, _) =>
            {
                kind = captured;
                range = kind == PeriodKind.Custom
                    ? PeriodRange.Custom(
                        fromPicker.SelectedDate is { } fd ? DateOnly.FromDateTime(fd) : host.Today().AddDays(-29),
                        toPicker.SelectedDate is { } td ? DateOnly.FromDateTime(td) : host.Today(),
                        host.Today())
                    : PeriodRange.Of(kind, host.Today(), host.Today());
                RenderReport();
            });
            btn.Margin = new Thickness(0, 0, 4, 0);
            periodButtons.Add((btn, pk));
            kindWrap.Children.Add(btn);
        }

        fromPicker.SelectedDateChanged += (_, _) =>
        {
            if (kind == PeriodKind.Custom && fromPicker.SelectedDate is { } fd && toPicker.SelectedDate is { } td)
            { range = PeriodRange.Custom(DateOnly.FromDateTime(fd), DateOnly.FromDateTime(td), host.Today()); RenderReport(); }
        };
        toPicker.SelectedDateChanged += (_, _) =>
        {
            if (kind == PeriodKind.Custom && fromPicker.SelectedDate is { } fd && toPicker.SelectedDate is { } td)
            { range = PeriodRange.Custom(DateOnly.FromDateTime(fd), DateOnly.FromDateTime(td), host.Today()); RenderReport(); }
        };

        var navRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        navRow.Children.Add(ModernUi.ChipBtn("◀", (_, _) => { range = range.Shift(-1, host.Today()); RenderReport(); }));
        navRow.Children.Add(periodLabel);
        navRow.Children.Add(ModernUi.ChipBtn("▶", (_, _) => { range = range.Shift(1, host.Today()); RenderReport(); }));
        var nowBtn = ModernUi.ChipBtn("이번", (_, _) => { range = PeriodRange.Of(kind, host.Today(), host.Today()); RenderReport(); });
        nowBtn.Margin = new Thickness(6, 0, 0, 0);
        navRow.Children.Add(nowBtn);
        navRow.Children.Add(progressSub);

        var line1 = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        line1.Children.Add(kindWrap);
        line1.Children.Add(navRow);

        compareBox.SelectionChanged += (_, _) =>
        {
            compareMode = compareBox.SelectedIndex == 1 ? CompareMode.YearOverYear : CompareMode.Previous;
            RenderReport();
        };
        tagBox.SelectionChanged += (_, _) =>
        {
            if (tagBox.SelectedIndex >= 0 && tagBox.SelectedIndex < tagIds.Count)
            {
                filterTagId = tagIds[tagBox.SelectedIndex];
                RenderReport();
            }
        };

        // Export actions (PNG / Excel / Print)
        var pngBtn = ModernUi.ChipBtn("PNG 저장", (_, _) =>
        {
            if (lastReport is null) return;
            var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "PNG 이미지|*.png", FileName = $"M-DeskCal-리포트-{lastReport.Range.From:yyyyMMdd}.png" };
            if (dlg.ShowDialog(win) != true) return;
            SaveElementAsPng(bodyStack, dlg.FileName);
        });
        var xlsxBtn = ModernUi.ChipBtn("Excel 저장", (_, _) =>
        {
            if (lastReport is null) return;
            var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "Excel 통합 문서|*.xlsx", FileName = $"M-DeskCal-리포트-{lastReport.Range.From:yyyyMMdd}.xlsx" };
            if (dlg.ShowDialog(win) != true) return;
            using var fs = File.Create(dlg.FileName);
            PeriodStatsCalculator.ExportXlsx(fs, lastReport.Range.Label, lastReport.Current);
        });
        var printBtn = ModernUi.ChipBtn("인쇄", (_, _) =>
        {
            var pd = new System.Windows.Controls.PrintDialog();
            if (pd.ShowDialog() == true) pd.PrintVisual(bodyStack, "M-DeskCal 기간 리포트");
        });
        var aiBtn = ModernUi.ChipBtn("AI 회고 요약", async (_, _) =>
        {
            if (lastReport is null) return;
            var ai = host.Ai();
            if (!ai.Enabled || ai.Model.Length == 0)
            {
                aiSummaryText.Text = string.Join("  ·  ", PeriodNarrator.BuildFacts(lastReport));
                aiSummaryNote.Text = "설정 → AI 에서 로컬 모델을 켜면 자연스러운 회고 문장으로 다듬어 줍니다. 지금은 사실 요약만 표시합니다.";
                aiSummaryBox.Visibility = Visibility.Visible;
                return;
            }
            periodAiCts?.Cancel();
            periodAiCts = new CancellationTokenSource();
            var tok = periodAiCts.Token;
            var snap = lastReport;
            aiSummaryText.Text = "AI 가 기간 리포트를 요약하는 중…";
            aiSummaryNote.Text = "";
            aiSummaryBox.Visibility = Visibility.Visible;
            try
            {
                var (txt, rejected) = await PeriodNarrator.PolishAsync(snap, host.ClientFactory(ai), tok);
                if (tok.IsCancellationRequested || !ReferenceEquals(snap, lastReport)) return;
                if (txt is not null)
                {
                    aiSummaryText.Text = txt;
                    aiSummaryNote.Text = "사실 대조 검증을 통과한 AI 회고 요약입니다.";
                }
                else
                {
                    aiSummaryText.Text = string.Join("\n", PeriodNarrator.BuildFacts(snap));
                    aiSummaryNote.Text = (rejected ?? "검증 실패") + " 원본 사실 요약을 대신 보여 드립니다.";
                }
            }
            catch (LlmException ex) { aiSummaryText.Text = ex.Message; aiSummaryNote.Text = ""; }
            catch (OperationCanceledException) { }
        });
        aiBtn.Margin = new Thickness(4, 0, 0, 0);
        pngBtn.Margin = new Thickness(4, 0, 0, 0);
        xlsxBtn.Margin = new Thickness(4, 0, 0, 0);
        printBtn.Margin = new Thickness(4, 0, 0, 0);

        var line2 = new DockPanel();
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
        rightBtns.Children.Add(aiBtn); rightBtns.Children.Add(pngBtn); rightBtns.Children.Add(xlsxBtn); rightBtns.Children.Add(printBtn);
        DockPanel.SetDock(rightBtns, Dock.Right);
        line2.Children.Add(rightBtns);

        var filterLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        filterLeft.Children.Add(new TextBlock { Text = "주제 ", FontSize = 12, Foreground = ModernUi.MutedBrush, VerticalAlignment = VerticalAlignment.Center });
        filterLeft.Children.Add(tagBox);
        filterLeft.Children.Add(new TextBlock { Text = "   비교 ", FontSize = 12, Foreground = ModernUi.MutedBrush, VerticalAlignment = VerticalAlignment.Center });
        filterLeft.Children.Add(compareBox);
        line2.Children.Add(filterLeft);

        var controlsCard = ModernUi.Card(new StackPanel { Children = { line1, line2, customRow } }, new Thickness(12, 10, 12, 10), new Thickness(0, 0, 0, 4));

        var outer = new StackPanel { Margin = new Thickness(14, 10, 14, 14) };
        outer.Children.Add(controlsCard);
        outer.Children.Add(aiSummaryBox);
        outer.Children.Add(bodyStack);

        refresh = () => { ReloadTagDropdown(); RenderReport(); };
        ReloadTagDropdown();
        return new ScrollViewer { Content = outer, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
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

    private static void SaveElementAsPng(FrameworkElement el, string path)
    {
        int w = Math.Max(1, (int)Math.Ceiling(el.ActualWidth));
        int h = Math.Max(1, (int)Math.Ceiling(el.ActualHeight));
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(ModernUi.BgBrush, null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new VisualBrush(el), null, new Rect(0, 0, w, h));
        }
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    private static double LoadDim(SettingsStore? store, string key, double fallback, double min, double max) =>
        store is null ? fallback : Math.Clamp(store.GetInt(key, (int)fallback), min, max);

    // ---- Today briefing sections (preserved from existing UI) -----------------------------------

    private const double TimeColumn = 96;

    internal static IEnumerable<UIElement> Sections(Briefing b)
    {
        var list = new List<UIElement>();
        string day = b.IsToday ? "오늘" : $"{b.Day.Month}월 {b.Day.Day}일";

        List<UIElement> evRows = b.Events.Count == 0
            ? [Note($"{day}은 일정이 없습니다.")]
            : [.. b.Events.Select(e => e.Time == "종일"
                ? Row(Lead("종일", ModernUi.MutedBrush, FontWeights.Normal), Body(e.Title))
                : Row(Lead(e.Time, ModernUi.AccentBrush, FontWeights.SemiBold), Body(e.Title)))];
        list.Add(Section("📅", "일정", b.Events.Count > 0 ? $"{b.Events.Count}건" : null, evRows, list.Count == 0));

        if (b.Items.Count > 0)
        {
            int done = b.Items.Count(i => i.Done);
            var rows = b.Items.Where(i => !i.Done).Select(i => Row(Lead("☐", ModernUi.MutedBrush, FontWeights.Normal, narrow: true), Body(i.Content)))
                .Concat(b.Items.Where(i => i.Done).Select(i => Row(Lead("✓", ModernUi.SuccessBrush, FontWeights.Bold, narrow: true), Body(i.Content, done: true))))
                .ToList();
            list.Add(Section("✅", "할 일", $"완료 {done}/{b.Items.Count}", rows, list.Count == 0));
        }

        if (b.Unfinished.Count > 0)
            list.Add(Section("↩", $"{(b.IsToday ? "어제" : "전날")} 끝내지 못한 할 일", $"{b.Unfinished.Count}개",
                b.Unfinished.Select(u => Row(Lead("•", ModernUi.WarnBrush, FontWeights.Bold, narrow: true), Body(u))).ToList(), list.Count == 0));

        if (b.BestFree is { } f)
            list.Add(Section("⏳", "가장 긴 빈 시간", null,
                [Row(Lead($"{f.Start}~{f.End}", ModernUi.SuccessBrush, FontWeights.SemiBold), Body(Duration(f.Minutes), muted: true))], list.Count == 0));

        if (b.Countdowns.Count > 0)
            list.Add(Section("🎯", "다가오는 디데이", null,
                b.Countdowns.Select(c => Row(Lead(c.Label, ModernUi.AccentBrush, FontWeights.Bold), Body(c.Title))).ToList(), list.Count == 0));

        if (b.Journals is { Count: > 0 })
            list.Add(Section("📝", "오늘 일지", $"{b.Journals.Count}건",
                b.Journals.Select(j => Row(Lead("•", ModernUi.AccentBrush, FontWeights.Bold, narrow: true), Body(j))).ToList(), list.Count == 0));

        if (b.OnThisDay is { Count: > 0 })
            list.Add(Section("🕰️", "지난 해 오늘", $"{b.OnThisDay.Count}건",
                b.OnThisDay.Select(o => Row(Lead($"{o.Year}년", ModernUi.MutedBrush, FontWeights.SemiBold), Body((o.IsJournal ? "📝 " : "") + o.Content))).ToList(), list.Count == 0));

        if (b.Clashes.Count > 0)
            list.Add(new Border
            {
                Background = ModernUi.WarnSoftBrush, CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 4), Margin = new Thickness(0, 12, 0, 0),
                Child = new StackPanel
                {
                    Children = { new ItemsControl { ItemsSource = b.Clashes.Select(c => new TextBlock
                    {
                        Text = "⚠ " + c, TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = ModernUi.WarnBrush, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4),
                    }).ToList() } },
                },
            });
        return list;
    }

    private static UIElement Section(string icon, string title, string? badge, IReadOnlyList<UIElement> rows, bool first)
    {
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        head.Children.Add(new TextBlock { Text = icon, FontSize = 13, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.InkBrush, VerticalAlignment = VerticalAlignment.Center });
        if (badge is not null)
        {
            var pill = ModernUi.Pill(badge, ModernUi.AccentBrush, ModernUi.AccentSoftBrush, ModernUi.AccentBorderBrush);
            pill.Margin = new Thickness(8, 0, 0, 0);
            pill.VerticalAlignment = VerticalAlignment.Center;
            head.Children.Add(pill);
        }
        var body = new StackPanel { Margin = new Thickness(2, 0, 0, 0) };
        foreach (var r in rows) body.Children.Add(r);
        return new Border
        {
            BorderBrush = ModernUi.LineBrush, BorderThickness = new Thickness(0, first ? 0 : 1, 0, 0),
            Padding = new Thickness(0, first ? 0 : 10, 0, 6),
            Child = new StackPanel { Children = { head, body } },
        };
    }

    private static Grid Row(TextBlock lead, TextBlock body)
    {
        var g = new Grid { Margin = new Thickness(0, 2, 0, 4) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(body, 1);
        g.Children.Add(lead); g.Children.Add(body);
        return g;
    }

    private static TextBlock Lead(string text, Brush fg, FontWeight weight, bool narrow = false) => new()
    {
        Text = text, Foreground = fg, FontWeight = weight, FontSize = 13, Width = narrow ? 22 : TimeColumn,
        FontFamily = narrow ? new FontFamily("Segoe UI Symbol") : new FontFamily("Segoe UI, Malgun Gothic"),
    };

    private static TextBlock Body(string text, bool done = false, bool muted = false) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13.5,
        Foreground = done || muted ? ModernUi.MutedBrush : ModernUi.InkBrush,
        TextDecorations = done ? TextDecorations.Strikethrough : null,
    };

    private static string Duration(int m) => m % 60 == 0 ? $"{m / 60}시간" : m < 60 ? $"{m}분" : $"{m / 60}시간 {m % 60}분";

    private static TextBlock Note(string text) => new() { Text = text, Foreground = ModernUi.MutedBrush, FontSize = 13, Margin = new Thickness(0, 2, 0, 4) };
}
