using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DeskCal.Ai;
using DeskCal.Ai.Llm;
using DeskCal.Core;
using DeskCal.Data;
using Brushes = System.Windows.Media.Brushes;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;

namespace DeskCal.App;

internal enum BriefingTab { Today = 0, Weekly = 1, Period = 2 }

/// <summary>What the unified briefing & dashboard window needs from the app.</summary>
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
    Action<IReadOnlyList<(string Entity, string EntityId, string TagId)>>? ApplyTagSuggestions = null,
    TagRepository? Tags = null,
    ItemRepository? Items = null,
    EventRepository? Events = null,
    Func<DateOnly, bool>? IsDayOff = null,
    Action? OnDataChanged = null);

/// <summary>
/// Unified Briefing & Dashboard window: "오늘 브리핑", "지난 7일 돌아보기", and "대시보드"
/// (period analytics, AI insights, topic timeline & journal) in a single window that resizes smoothly
/// between compact briefing tabs and the wide dashboard.
/// </summary>
internal static class BriefingWindow
{
    private const double CompactDefaultW = 620, CompactDefaultH = 640;
    private const double ReportDefaultW = 1020, ReportDefaultH = 780;

    private sealed record OpenSession(Window Window, Action<BriefingTab> SelectTab, Action RefreshDashboard, DashboardController? Dashboard);
    private static OpenSession? _session;
    internal static Window? CurrentWindow => Volatile.Read(ref _session)?.Window;

    /// <summary>Refresh the open dashboard tab after calendar edits, completion toggles, or sync/import.</summary>
    public static void RefreshDashboardIfOpen()
    {
        if (Volatile.Read(ref _session) is not { } session) return;
        var dispatcher = session.Window.Dispatcher;
        if (dispatcher.HasShutdownStarted) return;
        void Run()
        {
            if (ReferenceEquals(Volatile.Read(ref _session), session) && !dispatcher.HasShutdownStarted)
                session.RefreshDashboard();
        }
        if (dispatcher.CheckAccess()) Run();
        else dispatcher.BeginInvoke(Run);
    }

    /// <summary>Close the open briefing/dashboard window (e.g., when content lock is engaged).</summary>
    public static void CloseIfOpen()
    {
        if (Volatile.Read(ref _session) is not { } session) return;
        var dispatcher = session.Window.Dispatcher;
        if (dispatcher.HasShutdownStarted) return;
        void Run()
        {
            if (ReferenceEquals(Volatile.Read(ref _session), session) && !dispatcher.HasShutdownStarted)
                session.Window.Close();
        }
        if (dispatcher.CheckAccess()) Run();
        else dispatcher.BeginInvoke(Run);
    }

    /// <param name="auto">Opened by the schedule, not by the user: do not take keyboard focus, and ask the model only if enabled.</param>
    public static void Show(
        BriefingHost host,
        bool auto = false,
        bool polishAutomatically = false,
        BriefingTab initialTab = BriefingTab.Today,
        string? initialTagId = null,
        bool openTimeline = false)
    {
        if (Volatile.Read(ref _session) is { } existing)
        {
            if (auto) return;
            if (initialTab == BriefingTab.Period && existing.Dashboard is { } d)
                d.SelectScope(initialTagId, openTimeline ? DashboardSubView.Timeline : DashboardSubView.Overview, openTimeline);
            existing.SelectTab(initialTab);
            existing.Window.Activate();
            return;
        }
        var win = Build(host, out var polish, out var selectTab, out var refreshDashboard, out var dashboard, initialTab, initialTagId, openTimeline);
        var session = new OpenSession(win, selectTab, refreshDashboard, dashboard);
        Volatile.Write(ref _session, session);
        win.Closed += (_, _) => Interlocked.CompareExchange(ref _session, null, session);
        win.ShowActivated = !auto;
        win.Show();
        if (!auto) win.Activate();
        if (polishAutomatically && initialTab == BriefingTab.Today && host.Backoff.MayTry()) polish(false);
    }

    internal static Window Build(BriefingHost host, out Action<bool> polish) =>
        Build(host, out polish, out _, out _, out _, BriefingTab.Today);

    internal static Window Build(
        BriefingHost host,
        out Action<bool> polish,
        out Action<BriefingTab> selectTab,
        out DashboardController? dashboard,
        BriefingTab initialTab = BriefingTab.Today,
        string? initialTagId = null,
        bool openTimeline = false) =>
        Build(host, out polish, out selectTab, out _, out dashboard, initialTab, initialTagId, openTimeline);

    /// <summary>The unified window, wired but not shown.</summary>
    private static Window Build(
        BriefingHost host,
        out Action<bool> polish,
        out Action<BriefingTab> selectTab,
        out Action refreshDashboard,
        out DashboardController? dashboard,
        BriefingTab initialTab = BriefingTab.Today,
        string? initialTagId = null,
        bool openTimeline = false)
    {
        double compactW = LoadDim(host.Settings, "briefing.compact_w", CompactDefaultW, 560, 1200);
        double compactH = LoadDim(host.Settings, "briefing.compact_h", CompactDefaultH, 520, 1000);
        double reportW = LoadDim(host.Settings, "briefing.report_w", ReportDefaultW, 760, 1600);
        double reportH = LoadDim(host.Settings, "briefing.report_h", ReportDefaultH, 580, 1200);

        bool startWide = initialTab == BriefingTab.Period && host.BuildPeriod is not null;
        var win = new Window();
        ModernUi.ConfigureWindow(win, startWide ? "대시보드" : "브리핑 · 대시보드", startWide ? reportW : compactW, startWide ? reportH : compactH);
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
            var myCts = new CancellationTokenSource();
            var prev = Interlocked.Exchange(ref cts, myCts);
            prev?.Cancel();
            var token = myCts.Token;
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
            catch (LlmException ex)
            {
                if (token.IsCancellationRequested || !ReferenceEquals(shown, current)) return;
                status.Text = ex.Message;
                host.Backoff.Failed();
            }
            catch (OperationCanceledException) { }
            finally
            {
                Interlocked.CompareExchange(ref cts, null, myCts);
                myCts.Dispose();
            }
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
                var linkBtn = ModernUi.SecondaryBtn("대시보드 (분석 · 인사이트 · 타임라인) 보기 →", (_, _) => tabs.SelectedItem = periodTab);
                linkBtn.Margin = new Thickness(0, 12, 0, 0);
                linkBtn.HorizontalAlignment = HorizontalAlignment.Left;
                reviewItems.Children.Add(linkBtn);
            }
        }
        var reviewCard = ModernUi.Card(reviewItems, new Thickness(16, 14, 16, 12), new Thickness(16, 14, 16, 14));
        var reviewTab = new TabItem { Header = "지난 7일 돌아보기", Content = new ScrollViewer { Content = reviewCard, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };

        tabs.Items.Add(todayTab);
        tabs.Items.Add(reviewTab);

        // ---- Tab 3: Unified Dashboard ----
        DashboardController? dashCtrl = null;
        if (host.BuildPeriod is not null)
        {
            var periodContent = DashboardView.Build(win, host, out dashCtrl);
            periodTab = new TabItem { Header = "대시보드", Content = periodContent };
            tabs.Items.Add(periodTab);
        }
        dashboard = dashCtrl;

        bool dashboardDirty = true;
        bool suppressTabRefresh = false;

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

        refreshDashboard = () =>
        {
            if (dashCtrl is null) return;
            if (tabs.SelectedItem == periodTab)
            {
                dashboardDirty = false;
                dashCtrl.Refresh();
            }
            else
            {
                dashboardDirty = true;
            }
        };

        tabs.SelectionChanged += (_, e) =>
        {
            if (e.OriginalSource != tabs) return;
            bool wantWide = tabs.SelectedItem == periodTab;
            if (wantWide != inReportMode) ApplyModeSize(wantWide);
            if (suppressTabRefresh) return;
            if (tabs.SelectedItem == reviewTab) RefreshReview();
            else if (tabs.SelectedItem == periodTab && dashCtrl is not null && dashboardDirty)
            {
                dashboardDirty = false;
                dashCtrl.Refresh();
            }
        };

        var header = ModernUi.Header(ModernUi.Icons.Briefing, "브리핑 · 대시보드", "오늘 브리핑, 지난 7일 돌아보기, 기간 분석·AI 인사이트·주제 타임라인·일지를 한 창에서 확인합니다");
        var closeBtn = ModernUi.SecondaryBtn("닫기", (_, _) => win.Close());
        var footer = ModernUi.ActionFooter([], closeBtn);
        win.Content = ModernUi.PageShell(header, footer, tabs);
        win.PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) win.Close(); };
        win.Closed += (_, _) => cts?.Cancel();

        Refresh();
        RefreshReview();
        suppressTabRefresh = true;
        try
        {
            Select(initialTab);
            if (initialTab == BriefingTab.Period && dashCtrl is not null)
            {
                dashboardDirty = false;
                dashCtrl.SelectScope(initialTagId, openTimeline ? DashboardSubView.Timeline : DashboardSubView.Overview, openTimeline);
            }
        }
        finally { suppressTabRefresh = false; }
        return win;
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
