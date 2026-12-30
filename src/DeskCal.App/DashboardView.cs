using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
using TextBox = System.Windows.Controls.TextBox;

namespace DeskCal.App;

internal enum DashboardSubView { Overview = 0, Timeline = 1 }

/// <summary>Live control surface for an open unified Dashboard tab.</summary>
internal sealed class DashboardController
{
    public required Action Refresh { get; init; }
    public required Action<string?, DashboardSubView?, bool?> SelectScope { get; init; }
    public required Func<IReadOnlyList<(string KindMark, string Text, bool Struck)>> ReadTimelineRows { get; init; }
    public required FrameworkElement BodyElement { get; init; }
}

/// <summary>
/// Unified "대시보드" combining Period Analytics, AI Insights/Coaching, and Topic Timeline &amp; Journal
/// under a shared Period + Topic filter bar with two focused sub-views ("분석 · 인사이트" and "타임라인 · 일지").
/// </summary>
internal static class DashboardView
{
    private sealed record TimelineEntry(
        string Id,
        DateOnly Day,
        TagDetailWindow.TimelineKind Kind,
        string Text,
        bool Done,
        int? Rating,
        double? Val,
        Tag? PrimaryTag);

    public static UIElement Build(Window win, BriefingHost host, out DashboardController controller)
    {
        var kind = PeriodKind.Month;
        var range = PeriodRange.Of(PeriodKind.Month, host.Today(), host.Today());
        var compareMode = CompareMode.Previous;
        var subView = DashboardSubView.Overview;
        string? filterTagId = null;
        bool topicByCount = false;
        bool trendByTodo = false;
        bool timelineAllHistory = false;
        TagDetailWindow.TimelineKind? timelineKindFilter = null;
        bool timelineOnlyOpen = false;
        string timelineSearch = "";
        bool syncingDropdown = false;

        PeriodReport? lastReport = null;
        IReadOnlyList<DashboardInsight> lastInsights = [];
        AiDashboardBrief? lastAiBrief = null;
        string? lastAiError = null;
        bool aiLoading = false;
        List<TimelineEntry> cachedEntries = [];

        CancellationTokenSource? aiCts = null;
        win.Closed += (_, _) => aiCts?.Cancel();

        var subViewBtns = new List<(Button Btn, DashboardSubView View)>();
        var periodButtons = new List<(Button Btn, PeriodKind Kind)>();
        var periodLabel = new TextBlock
        {
            FontSize = 14.5, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.InkBrush,
            VerticalAlignment = VerticalAlignment.Center, MinWidth = 116, TextAlignment = TextAlignment.Center,
        };
        var progressSub = new TextBlock
        {
            FontSize = 11.5, Foreground = ModernUi.MutedBrush,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0),
        };

        var customRow = new StackPanel { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
        var fromPicker = new DatePicker { Width = 128, SelectedDate = range.From.ToDateTime(TimeOnly.MinValue) };
        var toPicker = new DatePicker { Width = 128, SelectedDate = range.To.ToDateTime(TimeOnly.MinValue) };
        customRow.Children.Add(new TextBlock { Text = "기간: ", VerticalAlignment = VerticalAlignment.Center, Foreground = ModernUi.MutedBrush });
        customRow.Children.Add(fromPicker);
        customRow.Children.Add(new TextBlock { Text = "  ~  ", VerticalAlignment = VerticalAlignment.Center, Foreground = ModernUi.MutedBrush });
        customRow.Children.Add(toPicker);

        var compareBox = new ComboBox { Width = 104 };
        compareBox.Items.Add("직전 기간");
        compareBox.Items.Add("전년 동기");
        compareBox.SelectedIndex = 0;

        var tagBox = new ComboBox { Width = 148 };
        var tagIds = new List<string?> { null };
        var allTagsCache = new List<Tag>();

        // Permanently mounted containers so TextBox/ComboBox never lose focus or Korean IME composition
        var overviewStack = new StackPanel();
        var timelineContainer = new StackPanel { Visibility = Visibility.Collapsed };
        var timelineSummaryHost = new ContentControl();
        var timelineChipsHost = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        var timelineRowsPanel = new StackPanel();
        var displayedTimelineRows = new List<(string KindMark, string Text, bool Struck)>();

        // Quick journal card (permanently mounted inside timelineContainer)
        var quickPromptLbl = ModernUi.FieldLabel("오늘 한 줄 일지 남기기 (날짜 칸 목록과 통합 관리)", new Thickness(0, 0, 0, 6));
        var quickBox = new TextBox { Padding = new Thickness(8, 6, 8, 6), FontSize = 13 };
        var quickRatingBox = new ComboBox { Width = 92 };
        quickRatingBox.Items.Add("평점 없음");
        for (int i = 1; i <= 5; i++) quickRatingBox.Items.Add(new string('★', i));
        quickRatingBox.SelectedIndex = 0;
        var quickValBox = new TextBox { Width = 68, Padding = new Thickness(6, 5, 6, 5), ToolTip = "수치" };
        var quickUnitLbl = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Foreground = ModernUi.MutedBrush, FontSize = 12, Margin = new Thickness(4, 0, 6, 0) };
        var quickTagBox = new ComboBox { Width = 120, Margin = new Thickness(0, 0, 6, 0) };
        var quickTagIds = new List<string?> { null };
        var searchBox = new TextBox { Width = 154, Padding = new Thickness(7, 4, 7, 4), FontSize = 12, ToolTip = "타임라인 키워드 검색" };

        void ReloadTagDropdowns()
        {
            allTagsCache = host.Tags?.List(includeArchived: true).ToList()
                ?? host.ListTags?.Invoke().ToList()
                ?? [];

            syncingDropdown = true;
            try
            {
                string? keep = filterTagId;
                tagBox.Items.Clear();
                tagIds.Clear();
                tagBox.Items.Add("전체 주제");
                tagIds.Add(null);
                foreach (var t in allTagsCache.Where(x => !x.Archived || x.Id == keep))
                {
                    tagBox.Items.Add(TagLabel(t));
                    tagIds.Add(t.Id);
                }
                int idx = keep is null ? 0 : tagIds.IndexOf(keep);
                if (idx < 0) { filterTagId = null; idx = 0; }
                tagBox.SelectedIndex = idx;

                string? keepQuick = quickTagBox.SelectedIndex >= 0 && quickTagBox.SelectedIndex < quickTagIds.Count
                    ? quickTagIds[quickTagBox.SelectedIndex] : null;
                quickTagBox.Items.Clear();
                quickTagIds.Clear();
                quickTagBox.Items.Add("주제 없음");
                quickTagIds.Add(null);
                foreach (var t in allTagsCache.Where(x => !x.Archived))
                {
                    quickTagBox.Items.Add(TagLabel(t));
                    quickTagIds.Add(t.Id);
                }
                int qIdx = keepQuick is null ? 0 : quickTagIds.IndexOf(keepQuick);
                quickTagBox.SelectedIndex = qIdx >= 0 ? qIdx : 0;
            }
            finally { syncingDropdown = false; }
        }

        Tag? SelectedTag() => filterTagId is null ? null : allTagsCache.FirstOrDefault(t => t.Id == filterTagId && !t.Deleted);

        void UpdateQuickJournalHeader()
        {
            var selTag = SelectedTag();
            Tag? targetJournalTag = selTag ?? (quickTagBox.SelectedIndex >= 0 && quickTagBox.SelectedIndex < quickTagIds.Count && quickTagIds[quickTagBox.SelectedIndex] is { } qid
                ? allTagsCache.FirstOrDefault(t => t.Id == qid && !t.Deleted) : null);

            quickTagBox.Visibility = selTag is null ? Visibility.Visible : Visibility.Collapsed;
            string? unit = targetJournalTag?.Journal?.Unit;
            quickUnitLbl.Text = unit ?? "";
            bool showVal = !string.IsNullOrWhiteSpace(unit);
            quickValBox.Visibility = showVal ? Visibility.Visible : Visibility.Collapsed;
            quickUnitLbl.Visibility = showVal ? Visibility.Visible : Visibility.Collapsed;

            quickPromptLbl.Text = selTag?.Journal?.Prompt is { Length: > 0 } pr
                ? $"오늘 한 줄 일지 — #{selTag.Name} ({pr})"
                : selTag is not null ? $"오늘 한 줄 일지 — #{selTag.Name}" : "오늘 한 줄 일지 남기기 (날짜 칸 목록과 통합 관리)";
        }

        void StyleControls()
        {
            foreach (var (b, v) in subViewBtns)
            {
                bool on = v == subView;
                b.Background = on ? ModernUi.AccentBrush : Brushes.White;
                b.BorderBrush = on ? ModernUi.AccentBrush : ModernUi.LineBrush;
                b.Foreground = on ? Brushes.White : ModernUi.InkBrush;
                b.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
            }
            foreach (var (b, k) in periodButtons)
            {
                bool on = k == kind;
                b.Background = on ? ModernUi.AccentSoftBrush : Brushes.White;
                b.BorderBrush = on ? ModernUi.AccentBrush : ModernUi.LineBrush;
                b.Foreground = on ? ModernUi.AccentBrush : ModernUi.InkBrush;
                b.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
            }
            customRow.Visibility = kind == PeriodKind.Custom ? Visibility.Visible : Visibility.Collapsed;
            overviewStack.Visibility = subView == DashboardSubView.Overview ? Visibility.Visible : Visibility.Collapsed;
            timelineContainer.Visibility = subView == DashboardSubView.Timeline ? Visibility.Visible : Visibility.Collapsed;
        }

        List<TimelineEntry> GatherTimeline(DateOnly fromDate, DateOnly toDate, string? tagId)
        {
            var list = new List<TimelineEntry>();
            if (host.Items is null || host.Events is null || host.Tags is null) return list;

            var itemTagMap = host.Tags.GetAllEntityTags(EntityNames.Item);
            var eventTagMap = host.Tags.GetAllEntityTags(EntityNames.Event);

            if (tagId is not null)
            {
                var itemIds = host.Tags.GetEntityIdsByTag(EntityNames.Item, tagId);
                if (itemIds.Count > 0)
                {
                    foreach (var it in host.Items.GetMany(itemIds).Values.Where(i => !i.Deleted))
                    {
                        if (!CountdownCalc.TryParseDate(it.Day, out var d) || d < fromDate || d > toDate) continue;
                        var pt = itemTagMap.TryGetValue(it.Id, out var tl) && tl.Count > 0 ? tl[0] : SelectedTag();
                        list.Add(new TimelineEntry(it.Id, d,
                            it.IsJournal ? TagDetailWindow.TimelineKind.Journal : TagDetailWindow.TimelineKind.Todo,
                            it.Content, it.Done, it.Rating, it.MetricValue, pt));
                    }
                }
            }
            else
            {
                foreach (var it in host.Items.GetRange(PeriodRange.Key(fromDate), PeriodRange.Key(toDate)).Where(i => !i.Deleted))
                {
                    if (!CountdownCalc.TryParseDate(it.Day, out var d)) continue;
                    var pt = itemTagMap.TryGetValue(it.Id, out var tl) && tl.Count > 0 ? tl[0] : null;
                    list.Add(new TimelineEntry(it.Id, d,
                        it.IsJournal ? TagDetailWindow.TimelineKind.Journal : TagDetailWindow.TimelineKind.Todo,
                        it.Content, it.Done, it.Rating, it.MetricValue, pt));
                }
            }

            var activeEvents = host.Events.GetAllActive();
            IEnumerable<EventEntry> evCandidates = activeEvents;
            if (tagId is not null)
            {
                var evIds = host.Tags.GetEntityIdsByTag(EntityNames.Event, tagId);
                evCandidates = evIds.Count == 0 ? [] : activeEvents.Where(e => evIds.Contains(e.Id));
            }
            var occs = EventOccurrences.Expand(evCandidates, host.Events.GetExceptions(), fromDate, toDate, host.IsDayOff);
            foreach (var o in occs)
            {
                string tPrefix = o.StartTime is { } t ? $"{t:HH:mm} " : "";
                var pt = eventTagMap.TryGetValue(o.Event.Id, out var tl) && tl.Count > 0 ? tl[0] : SelectedTag();
                list.Add(new TimelineEntry(o.Event.Id, o.Date, TagDetailWindow.TimelineKind.Event,
                    tPrefix + o.Event.Title, o.Event.Done, null, null, pt));
            }

            return list
                .OrderByDescending(x => x.Day)
                .ThenBy(x => x.Kind)
                .ThenBy(x => x.Text, StringComparer.CurrentCulture)
                .ToList();
        }

        void RenderTimelineRowsOnly()
        {
            var selTag = SelectedTag();
            timelineRowsPanel.Children.Clear();
            displayedTimelineRows.Clear();

            string kw = timelineSearch.Trim();
            var filtered = cachedEntries.Where(e =>
            {
                if (timelineKindFilter is { } kf && e.Kind != kf) return false;
                if (timelineOnlyOpen && (e.Kind == TagDetailWindow.TimelineKind.Journal || e.Done)) return false;
                if (kw.Length > 0 && !e.Text.Contains(kw, StringComparison.OrdinalIgnoreCase)
                    && !(e.PrimaryTag?.Name.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false)) return false;
                return true;
            }).Take(250).ToList();

            if (filtered.Count == 0)
            {
                timelineRowsPanel.Children.Add(new TextBlock
                {
                    Text = "조건에 해당하는 기록이 없습니다.",
                    Foreground = ModernUi.MutedBrush, FontSize = 12.5, Margin = new Thickness(0, 8, 0, 8),
                });
                return;
            }

            foreach (var row in filtered)
            {
                bool isDone = TagDetailWindow.IsRowCompleted(row.Kind, row.Done);
                string mark = TagDetailWindow.KindMarker(row.Kind, row.Done);
                displayedTimelineRows.Add((mark, row.Text, isDone));

                var g = new Grid { Margin = new Thickness(0, 4, 0, 4) };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var dBtn = new TextBlock
                {
                    Text = $"{row.Day:yyyy.MM.dd}", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.AccentBrush,
                    Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center, ToolTip = "달력에서 보기",
                };
                var capDay = row.Day;
                dBtn.MouseLeftButtonUp += (_, _) => host.GoTo(capDay);
                g.Children.Add(dBtn);

                bool canToggle = row.Kind != TagDetailWindow.TimelineKind.Journal && host.Items is not null && host.Events is not null;
                var kindTxt = new TextBlock
                {
                    Text = mark, FontSize = 12.5,
                    Foreground = row.Kind == TagDetailWindow.TimelineKind.Journal ? ModernUi.AccentBrush : ModernUi.MutedBrush,
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0),
                    Cursor = canToggle ? Cursors.Hand : Cursors.Arrow,
                    ToolTip = canToggle ? $"{TagDetailWindow.KindTooltip(row.Kind, row.Done)} (클릭하여 완료 전환)" : TagDetailWindow.KindTooltip(row.Kind, row.Done),
                };
                if (canToggle)
                {
                    var capRow = row;
                    kindTxt.MouseLeftButtonUp += (_, _) =>
                    {
                        bool changed = capRow.Kind == TagDetailWindow.TimelineKind.Event
                            ? host.Events!.SetDone(capRow.Id, !capRow.Done)
                            : host.Items!.SetDone(capRow.Id, !capRow.Done);
                        if (changed)
                        {
                            host.OnDataChanged?.Invoke();
                            Render();
                        }
                    };
                }
                Grid.SetColumn(kindTxt, 1);
                g.Children.Add(kindTxt);

                var bodyTxt = new TextBlock
                {
                    Text = row.Text, FontSize = 13,
                    Foreground = isDone ? ModernUi.MutedBrush : ModernUi.InkBrush,
                    TextWrapping = TextWrapping.Wrap,
                    TextDecorations = isDone ? TextDecorations.Strikethrough : null,
                };
                Grid.SetColumn(bodyTxt, 2);
                g.Children.Add(bodyTxt);

                var rightMeta = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
                if (selTag is null && row.PrimaryTag is { } pt)
                {
                    var tc = UiColors.Parse(pt.Color, ModernUi.AccentColor);
                    var chip = ModernUi.Pill("#" + pt.Name, UiColors.Frozen(tc),
                        UiColors.Frozen(Color.FromArgb(0x1C, tc.R, tc.G, tc.B)),
                        UiColors.Frozen(Color.FromArgb(0x45, tc.R, tc.G, tc.B)));
                    chip.Cursor = Cursors.Hand;
                    chip.ToolTip = $"#{pt.Name} 주제로 필터";
                    string capTid = pt.Id;
                    chip.MouseLeftButtonUp += (_, _) => FilterToTopic(capTid, DashboardSubView.Timeline);
                    rightMeta.Children.Add(chip);
                }
                var metaParts = new List<string>();
                if (row.Rating is >= 1 and <= 5) metaParts.Add($"★{row.Rating}");
                if (row.Val is { } v) metaParts.Add($"{v:0.#}{row.PrimaryTag?.Journal?.Unit ?? selTag?.Journal?.Unit ?? ""}");
                if (metaParts.Count > 0)
                {
                    rightMeta.Children.Add(new TextBlock
                    {
                        Text = string.Join(" · ", metaParts), FontSize = 11.5, Foreground = ModernUi.MutedBrush,
                        Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                    });
                }
                if (rightMeta.Children.Count > 0)
                {
                    Grid.SetColumn(rightMeta, 3);
                    g.Children.Add(rightMeta);
                }

                timelineRowsPanel.Children.Add(new Border
                {
                    BorderBrush = ModernUi.LineBrush, BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(0, 3, 0, 5), Child = g,
                });
            }
        }

        void RebuildTimelineFilterChips(PeriodReport report)
        {
            timelineChipsHost.Children.Clear();
            Button MakeToggleChip(string text, bool active, Action onClick)
            {
                var b = ModernUi.ChipBtn(text, (_, _) => onClick());
                b.Margin = new Thickness(0, 0, 5, 4);
                if (active)
                {
                    b.Background = ModernUi.AccentSoftBrush;
                    b.BorderBrush = ModernUi.AccentBrush;
                    b.Foreground = ModernUi.AccentBrush;
                    b.FontWeight = FontWeights.SemiBold;
                }
                return b;
            }
            timelineChipsHost.Children.Add(MakeToggleChip($"선택 기간 ({report.Range.Label})", !timelineAllHistory, () => { timelineAllHistory = false; Render(); }));
            timelineChipsHost.Children.Add(MakeToggleChip("전체 기록", timelineAllHistory, () => { timelineAllHistory = true; Render(); }));
            timelineChipsHost.Children.Add(new Border { Width = 1, Height = 18, Background = ModernUi.LineBrush, Margin = new Thickness(4, 0, 9, 4) });
            timelineChipsHost.Children.Add(MakeToggleChip("전체", timelineKindFilter is null, () => { timelineKindFilter = null; RebuildTimelineFilterChips(report); RenderTimelineRowsOnly(); }));
            timelineChipsHost.Children.Add(MakeToggleChip("일지", timelineKindFilter == TagDetailWindow.TimelineKind.Journal, () => { timelineKindFilter = TagDetailWindow.TimelineKind.Journal; RebuildTimelineFilterChips(report); RenderTimelineRowsOnly(); }));
            timelineChipsHost.Children.Add(MakeToggleChip("할 일", timelineKindFilter == TagDetailWindow.TimelineKind.Todo, () => { timelineKindFilter = TagDetailWindow.TimelineKind.Todo; RebuildTimelineFilterChips(report); RenderTimelineRowsOnly(); }));
            timelineChipsHost.Children.Add(MakeToggleChip("일정", timelineKindFilter == TagDetailWindow.TimelineKind.Event, () => { timelineKindFilter = TagDetailWindow.TimelineKind.Event; RebuildTimelineFilterChips(report); RenderTimelineRowsOnly(); }));
            timelineChipsHost.Children.Add(MakeToggleChip("미완료만", timelineOnlyOpen, () => { timelineOnlyOpen = !timelineOnlyOpen; RebuildTimelineFilterChips(report); RenderTimelineRowsOnly(); }));
        }

        void Render()
        {
            StyleControls();
            var report = host.BuildPeriod!(range, compareMode, filterTagId);
            if (lastReport is null || lastReport.Range != report.Range || lastReport.CompareMode != report.CompareMode || lastReport.FilterTag?.Id != report.FilterTag?.Id)
            {
                aiCts?.Cancel();
                aiLoading = false;
                lastAiBrief = null;
                lastAiError = null;
            }
            lastReport = report;
            lastInsights = DashboardInsightEngine.Analyze(report);
            periodLabel.Text = report.Range.Label;
            progressSub.Text = report.Range.ProgressLabel;

            if (subView == DashboardSubView.Overview)
                RenderOverview(report);
            else
                RenderTimeline(report);
        }

        void FilterToTopic(string? tagId, DashboardSubView? targetView = null, bool? allHistory = null)
        {
            filterTagId = tagId;
            if (targetView is { } v) subView = v;
            if (allHistory is { } ah) timelineAllHistory = ah;
            ReloadTagDropdowns();
            Render();
        }

        void SubmitQuickJournal()
        {
            string txt = quickBox.Text.Trim();
            if (txt.Length == 0 || host.Items is null || host.Tags is null) return;

            Tag? chosen = null;
            if (filterTagId is not null)
            {
                chosen = host.Tags.Get(filterTagId) is { Deleted: false } active ? active : null;
                if (chosen is null) { ReloadTagDropdowns(); Render(); return; }
            }
            else if (quickTagBox.SelectedIndex >= 0 && quickTagBox.SelectedIndex < quickTagIds.Count && quickTagIds[quickTagBox.SelectedIndex] is { } tid)
            {
                chosen = host.Tags.Get(tid) is { Deleted: false } fresh ? fresh : null;
            }

            int? rt = quickRatingBox.SelectedIndex > 0 ? quickRatingBox.SelectedIndex : null;
            double? mv = double.TryParse(quickValBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : null;
            var added = host.Items.AddJournal(PeriodRange.Key(host.Today()), txt, rt, mv);
            if (chosen is not null) host.Tags.SetEntityTags(EntityNames.Item, added.Id, [chosen.Id]);
            quickBox.Text = "";
            quickValBox.Text = "";
            quickRatingBox.SelectedIndex = 0;
            host.OnDataChanged?.Invoke();
            Render();
        }

        async void RequestDeepAi()
        {
            if (lastReport is null) return;
            var ai = host.Ai();
            if (!ai.Enabled || ai.Model.Length == 0)
            {
                lastAiBrief = null;
                lastAiError = "설정 → AI 에서 로컬 모델을 켜면 기간 데이터·목표·일지를 종합한 심층 진단과 실행 제안을 생성해 줍니다. 현재는 규칙 기반 즉시 인사이트를 표시합니다.";
                Render();
                return;
            }
            var myCts = new CancellationTokenSource();
            var prev = Interlocked.Exchange(ref aiCts, myCts);
            prev?.Cancel();
            var tok = myCts.Token;
            var snap = lastReport;
            var snapInsights = lastInsights;
            aiLoading = true;
            lastAiError = null;
            Render();
            try
            {
                var (brief, rejected) = await DashboardAiAdvisor.GenerateAsync(snap, snapInsights, host.ClientFactory(ai), tok);
                if (tok.IsCancellationRequested || !ReferenceEquals(snap, lastReport)) return;
                aiLoading = false;
                if (brief is not null) { lastAiBrief = brief; lastAiError = null; }
                else { lastAiBrief = null; lastAiError = (rejected ?? "AI 인사이트 검증에 실패했습니다.") + " 위 규칙 진단 인사이트를 참고해 주세요."; }
                Render();
            }
            catch (LlmException ex)
            {
                if (tok.IsCancellationRequested || !ReferenceEquals(snap, lastReport)) return;
                aiLoading = false;
                lastAiBrief = null;
                lastAiError = ex.Message;
                Render();
            }
            catch (OperationCanceledException) { }
            finally
            {
                Interlocked.CompareExchange(ref aiCts, null, myCts);
                myCts.Dispose();
            }
        }

        void HandleInsightAction(DashboardInsight ins)
        {
            switch (ins.Action)
            {
                case InsightActionKind.OpenRollover:
                    host.OpenRollover?.Invoke();
                    break;
                case InsightActionKind.OpenTagCleanup:
                    if (host.SuggestUncategorized is not null && host.ApplyTagSuggestions is not null)
                    {
                        var sugs = host.SuggestUncategorized();
                        if (TagCleanupDialog.Show(win, sugs, host.ApplyTagSuggestions) > 0) Render();
                    }
                    break;
                case InsightActionKind.OpenTimeline:
                    subView = DashboardSubView.Timeline;
                    Render();
                    break;
                case InsightActionKind.FilterTopic when ins.ActionTargetId is { } tid:
                    FilterToTopic(tid);
                    break;
            }
        }

        void RenderOverview(PeriodReport report)
        {
            var cur = report.Current;
            var selTag = SelectedTag();
            overviewStack.Children.Clear();
            displayedTimelineRows.Clear();

            overviewStack.Children.Add(DashboardCards.BuildInsightsCard(lastInsights, lastAiBrief, lastAiError, aiLoading, RequestDeepAi, HandleInsightAction));
            overviewStack.Children.Add(DashboardCards.BuildKpiStrip(report, selTag));
            if (report.Range.Kind == PeriodKind.Year)
                overviewStack.Children.Add(DashboardCards.BuildYearBanner(report));

            overviewStack.Children.Add(DashboardCards.BuildTopicAndTrendRow(
                win, host, report, filterTagId, topicByCount, trendByTodo,
                () => { topicByCount = !topicByCount; Render(); },
                () => { trendByTodo = !trendByTodo; Render(); },
                tid => FilterToTopic(tid),
                Render));

            var heatPanel = new StackPanel();
            var heatHead = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var toTimelineBtn = ModernUi.ChipBtn("타임라인 · 일지 보기 →", (_, _) => { subView = DashboardSubView.Timeline; Render(); });
            DockPanel.SetDock(toTimelineBtn, Dock.Right);
            heatHead.Children.Add(toTimelineBtn);
            heatHead.Children.Add(new TextBlock
            {
                Text = report.Range.Kind == PeriodKind.Year ? "연간 활동 히트맵" : "달력 활동 히트맵",
                FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.InkBrush, VerticalAlignment = VerticalAlignment.Center,
            });
            heatPanel.Children.Add(heatHead);
            heatPanel.Children.Add(Charts.CalendarHeatmap(report.Range, cur.DailyHeat, d => host.GoTo(d), selTag?.Color));
            overviewStack.Children.Add(ModernUi.Card(heatPanel, new Thickness(14, 12, 14, 12), new Thickness(0, 0, 0, 10)));

            overviewStack.Children.Add(DashboardCards.BuildRhythmAndExecutionRow(cur, host.OpenRollover));

            if (cur.Journal is { } js)
                overviewStack.Children.Add(DashboardCards.BuildJournalSummaryCard(js, () =>
                {
                    timelineKindFilter = TagDetailWindow.TimelineKind.Journal;
                    subView = DashboardSubView.Timeline;
                    Render();
                }));

            overviewStack.Children.Add(DashboardCards.BuildHighlightsAndPreviewRow(report));
        }

        void RenderTimeline(PeriodReport report)
        {
            var today = host.Today();
            var selTag = SelectedTag();
            DateOnly fromDate = timelineAllHistory ? today.AddYears(-2) : report.Range.From;
            DateOnly toDate = timelineAllHistory ? today.AddMonths(3) : report.Range.To;

            cachedEntries = GatherTimeline(fromDate, toDate, selTag?.Id);
            var (curStreak, longStreak) = PeriodStatsCalculator.ComputeStreaks(cachedEntries.Select(x => x.Day), today);
            var ratings = cachedEntries.Where(x => x.Rating is >= 1 and <= 5).Select(x => x.Rating!.Value).ToList();
            var vals = cachedEntries.Where(x => x.Val.HasValue).Select(x => x.Val!.Value).ToList();

            var summaryStack = new StackPanel();
            var pills = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
            void AddPill(string txt, bool accent = false)
            {
                var p = ModernUi.Pill(txt,
                    accent ? ModernUi.AccentBrush : ModernUi.InkBrush,
                    accent ? ModernUi.AccentSoftBrush : ModernUi.HoverBrush,
                    accent ? ModernUi.AccentBorderBrush : ModernUi.LineBrush);
                p.Margin = new Thickness(0, 0, 6, 4);
                pills.Children.Add(p);
            }
            int doneCount = cachedEntries.Count(x => TagDetailWindow.IsRowCompleted(x.Kind, x.Done));
            int completable = cachedEntries.Count(x => x.Kind != TagDetailWindow.TimelineKind.Journal);
            AddPill(selTag is not null ? $"#{selTag.Name}" : "전체 주제", accent: true);
            AddPill($"전체 {cachedEntries.Count}건");
            if (completable > 0) AddPill($"완료 {doneCount}/{completable}건 ({Math.Round(100.0 * doneCount / completable)}%)");
            AddPill($"일지 {cachedEntries.Count(x => x.Kind == TagDetailWindow.TimelineKind.Journal)}건");
            AddPill($"연속 {curStreak}일 (최장 {longStreak}일)");
            if (ratings.Count > 0) AddPill($"평균 ★{ratings.Average():0.0}");
            if (vals.Count > 0) AddPill($"누적 {vals.Sum():0.#}{selTag?.Journal?.Unit ?? ""}");
            summaryStack.Children.Add(pills);

            var goalTopics = report.Current.Topics
                .Where(t => t.GoalTarget is > 0 && t.GoalAchieved.HasValue && (selTag is null || t.Id == selTag.Id))
                .ToList();
            foreach (var gt in goalTopics.Take(selTag is null ? 3 : 1))
                summaryStack.Children.Add(DashboardCards.BuildGoalProgressBar(gt, selTag is null ? () => FilterToTopic(gt.Id, DashboardSubView.Timeline) : null));

            timelineSummaryHost.Content = ModernUi.Card(summaryStack, new Thickness(14, 10, 14, 10), new Thickness(0, 0, 0, 10));
            UpdateQuickJournalHeader();
            RebuildTimelineFilterChips(report);
            RenderTimelineRowsOnly();
        }

        void ExportMarkdown()
        {
            if (lastReport is null) return;
            var today = host.Today();
            var selTag = SelectedTag();
            DateOnly fromD = timelineAllHistory ? today.AddYears(-2) : lastReport.Range.From;
            DateOnly toD = timelineAllHistory ? today.AddMonths(3) : lastReport.Range.To;
            var entries = GatherTimeline(fromD, toD, selTag?.Id);
            string baseLabel = selTag is not null ? selTag.Name : lastReport.Range.Label;
            string safeName = string.Concat(baseLabel.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
            var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "Markdown 파일|*.md", FileName = $"M-DeskCal-대시보드-{safeName}.md" };
            if (dlg.ShowDialog(win) != true) return;

            string[] dow = ["일", "월", "화", "수", "목", "금", "토"];
            var sb = new StringBuilder();
            sb.AppendLine($"# M-DeskCal 대시보드 — {(selTag is not null ? "#" + selTag.Name : lastReport.Range.Label)}");
            sb.AppendLine();
            if (lastInsights.Count > 0)
            {
                sb.AppendLine("## 인사이트 및 진단");
                foreach (var ins in lastInsights) sb.AppendLine($"- **{ins.Title}**: {ins.Detail}");
                sb.AppendLine();
            }
            if (lastAiBrief is { } ab)
            {
                sb.AppendLine("## AI 심층 인사이트");
                if (ab.Summary.Length > 0) sb.AppendLine(ab.Summary);
                foreach (var f in ab.Findings) sb.AppendLine($"- [진단] {f}");
                foreach (var a in ab.Actions) sb.AppendLine($"- [추천] {a}");
                sb.AppendLine();
            }
            sb.AppendLine("## 타임라인 기록");
            foreach (var g in entries.GroupBy(e => e.Day).OrderByDescending(g => g.Key))
            {
                sb.AppendLine($"### {g.Key:yyyy-MM-dd} ({dow[(int)g.Key.DayOfWeek]})");
                foreach (var e in g)
                {
                    string meta = "";
                    if (selTag is null && e.PrimaryTag is { } pt) meta += $" #{pt.Name}";
                    if (e.Rating is >= 1 and <= 5) meta += $" ★{e.Rating}";
                    if (e.Val is { } v) meta += $" ({v:0.#}{e.PrimaryTag?.Journal?.Unit ?? selTag?.Journal?.Unit ?? ""})";
                    sb.AppendLine($"{TagDetailWindow.MarkdownPrefix(e.Kind, e.Done)} {e.Text}{meta}");
                }
                sb.AppendLine();
            }
            File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(false));
        }

        // ---- Mount permanent timeline layout once ----
        timelineContainer.Children.Add(timelineSummaryHost);
        if (host.Items is not null && host.Tags is not null)
        {
            var qGrid = new Grid();
            qGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            qGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            qGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(quickTagBox, 0); qGrid.Children.Add(quickTagBox);
            Grid.SetColumn(quickBox, 1); qGrid.Children.Add(quickBox);
            var qRight = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 0) };
            qRight.Children.Add(quickRatingBox);
            qRight.Children.Add(quickValBox);
            qRight.Children.Add(quickUnitLbl);
            var addBtn = ModernUi.PrimaryBtn("오늘 일지 추가", (_, _) => SubmitQuickJournal());
            addBtn.Margin = new Thickness(6, 0, 0, 0);
            qRight.Children.Add(addBtn);
            Grid.SetColumn(qRight, 2); qGrid.Children.Add(qRight);
            timelineContainer.Children.Add(ModernUi.Card(new StackPanel { Children = { quickPromptLbl, qGrid } },
                new Thickness(14, 10, 14, 10), new Thickness(0, 0, 0, 10)));
        }

        var filterDock = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var rightSearch = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        rightSearch.Children.Add(new TextBlock { Text = "검색 ", FontSize = 11.5, Foreground = ModernUi.MutedBrush, VerticalAlignment = VerticalAlignment.Center });
        rightSearch.Children.Add(searchBox);
        DockPanel.SetDock(rightSearch, Dock.Right);
        filterDock.Children.Add(rightSearch);
        filterDock.Children.Add(timelineChipsHost);
        timelineContainer.Children.Add(ModernUi.Card(new StackPanel { Children = { filterDock, timelineRowsPanel } },
            new Thickness(14, 12, 14, 12), new Thickness(0)));

        // ---- Top Controls Bar ----
        var subViewWrap = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        foreach (var (lbl, sv) in new[] { ("📊 분석 · 인사이트", DashboardSubView.Overview), ("📝 타임라인 · 일지", DashboardSubView.Timeline) })
        {
            var capSv = sv;
            var btn = ModernUi.ChipBtn(lbl, (_, _) => { subView = capSv; Render(); });
            btn.Margin = new Thickness(0, 0, 4, 0);
            btn.Padding = new Thickness(10, 5, 10, 5);
            subViewBtns.Add((btn, sv));
            subViewWrap.Children.Add(btn);
        }

        var kindWrap = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (pk, lbl) in new[]
                 {
                     (PeriodKind.Month, "월간"), (PeriodKind.Quarter, "분기"),
                     (PeriodKind.HalfYear, "반기"), (PeriodKind.Year, "연간"), (PeriodKind.Custom, "직접"),
                 })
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
                Render();
            });
            btn.Margin = new Thickness(0, 0, 3, 0);
            periodButtons.Add((btn, pk));
            kindWrap.Children.Add(btn);
        }

        fromPicker.SelectedDateChanged += (_, _) =>
        {
            if (kind == PeriodKind.Custom && fromPicker.SelectedDate is { } fd && toPicker.SelectedDate is { } td)
            { range = PeriodRange.Custom(DateOnly.FromDateTime(fd), DateOnly.FromDateTime(td), host.Today()); Render(); }
        };
        toPicker.SelectedDateChanged += (_, _) =>
        {
            if (kind == PeriodKind.Custom && fromPicker.SelectedDate is { } fd && toPicker.SelectedDate is { } td)
            { range = PeriodRange.Custom(DateOnly.FromDateTime(fd), DateOnly.FromDateTime(td), host.Today()); Render(); }
        };

        var navRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        navRow.Children.Add(ModernUi.ChipBtn("◀", (_, _) => { range = range.Shift(-1, host.Today()); Render(); }));
        navRow.Children.Add(periodLabel);
        navRow.Children.Add(ModernUi.ChipBtn("▶", (_, _) => { range = range.Shift(1, host.Today()); Render(); }));
        var nowBtn = ModernUi.ChipBtn("이번", (_, _) => { range = PeriodRange.Of(kind, host.Today(), host.Today()); Render(); });
        nowBtn.Margin = new Thickness(4, 0, 0, 0);
        navRow.Children.Add(nowBtn);
        navRow.Children.Add(progressSub);

        var line1 = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        line1.Children.Add(subViewWrap);
        line1.Children.Add(kindWrap);
        line1.Children.Add(navRow);

        compareBox.SelectionChanged += (_, _) =>
        {
            compareMode = compareBox.SelectedIndex == 1 ? CompareMode.YearOverYear : CompareMode.Previous;
            Render();
        };
        tagBox.SelectionChanged += (_, _) =>
        {
            if (syncingDropdown) return;
            if (tagBox.SelectedIndex >= 0 && tagBox.SelectedIndex < tagIds.Count)
            {
                filterTagId = tagIds[tagBox.SelectedIndex];
                Render();
            }
        };
        quickTagBox.SelectionChanged += (_, _) => { if (!syncingDropdown) UpdateQuickJournalHeader(); };
        searchBox.TextChanged += (_, _) =>
        {
            string next = searchBox.Text;
            if (next != timelineSearch)
            {
                timelineSearch = next;
                if (subView == DashboardSubView.Timeline) RenderTimelineRowsOnly();
            }
        };
        quickBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; SubmitQuickJournal(); } };

        FrameworkElement ActiveBody() => subView == DashboardSubView.Overview ? overviewStack : timelineContainer;

        var pngBtn = ModernUi.ChipBtn("PNG", (_, _) =>
        {
            if (lastReport is null) return;
            var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "PNG 이미지|*.png", FileName = $"M-DeskCal-대시보드-{lastReport.Range.From:yyyyMMdd}.png" };
            if (dlg.ShowDialog(win) != true) return;
            SaveElementAsPng(ActiveBody(), dlg.FileName);
        });
        var xlsxBtn = ModernUi.ChipBtn("Excel", (_, _) =>
        {
            if (lastReport is null) return;
            var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "Excel 통합 문서|*.xlsx", FileName = $"M-DeskCal-대시보드-{lastReport.Range.From:yyyyMMdd}.xlsx" };
            if (dlg.ShowDialog(win) != true) return;
            using var fs = File.Create(dlg.FileName);
            PeriodStatsCalculator.ExportXlsx(fs, lastReport.Range.Label, lastReport.Current);
        });
        var mdBtn = ModernUi.ChipBtn("Markdown", (_, _) => ExportMarkdown());
        var printBtn = ModernUi.ChipBtn("인쇄", (_, _) =>
        {
            var pd = new System.Windows.Controls.PrintDialog();
            if (pd.ShowDialog() == true) pd.PrintVisual(ActiveBody(), "M-DeskCal 대시보드");
        });
        foreach (var b in new[] { pngBtn, xlsxBtn, mdBtn, printBtn }) b.Margin = new Thickness(4, 0, 0, 0);

        var line2 = new DockPanel();
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
        rightBtns.Children.Add(pngBtn); rightBtns.Children.Add(xlsxBtn); rightBtns.Children.Add(mdBtn); rightBtns.Children.Add(printBtn);
        DockPanel.SetDock(rightBtns, Dock.Right);
        line2.Children.Add(rightBtns);

        var filterLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        filterLeft.Children.Add(new TextBlock { Text = "주제 ", FontSize = 12, Foreground = ModernUi.MutedBrush, VerticalAlignment = VerticalAlignment.Center });
        filterLeft.Children.Add(tagBox);
        filterLeft.Children.Add(new TextBlock { Text = "   비교 ", FontSize = 12, Foreground = ModernUi.MutedBrush, VerticalAlignment = VerticalAlignment.Center });
        filterLeft.Children.Add(compareBox);
        line2.Children.Add(filterLeft);

        var controlsCard = ModernUi.Card(new StackPanel { Children = { line1, line2, customRow } }, new Thickness(12, 10, 12, 10), new Thickness(0, 0, 0, 4));
        var bodyHost = new StackPanel { Margin = new Thickness(0, 8, 0, 12), Children = { overviewStack, timelineContainer } };
        var outer = new StackPanel { Margin = new Thickness(14, 10, 14, 14), Children = { controlsCard, bodyHost } };

        controller = new DashboardController
        {
            Refresh = () => { ReloadTagDropdowns(); Render(); },
            SelectScope = FilterToTopic,
            ReadTimelineRows = () => [.. displayedTimelineRows],
            BodyElement = outer,
        };
        ReloadTagDropdowns();
        return new ScrollViewer { Content = outer, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private static string TagLabel(Tag t) => (string.IsNullOrEmpty(t.Icon) ? "" : t.Icon + " ") + "#" + t.Name;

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
}
