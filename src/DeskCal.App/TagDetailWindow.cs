using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DeskCal.Core;
using DeskCal.Data;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using TextBox = System.Windows.Controls.TextBox;

namespace DeskCal.App;

/// <summary>Compact modal to edit an item's journal rating (1-5) and numeric metric value, or add a one-line journal on completion.</summary>
internal static class JournalMetaDialog
{
    public static (string Content, int? Rating, double? Value)? ShowQuickAdd(Window? owner, string title, Tag? tag)
    {
        var win = new Window();
        ModernUi.ConfigureWindow(win, title, 440, 290);
        if (owner is not null) { win.Owner = owner; win.WindowStartupLocation = WindowStartupLocation.CenterOwner; }

        var text = new TextBox { Padding = new Thickness(8, 6, 8, 6), FontSize = 13.5, AcceptsReturn = false };
        var ratingBox = new ComboBox { Width = 110 };
        ratingBox.Items.Add("평점 없음");
        for (int i = 1; i <= 5; i++) ratingBox.Items.Add(new string('★', i) + $" ({i})");
        ratingBox.SelectedIndex = 0;

        var valBox = new TextBox { Width = 90, Padding = new Thickness(6, 5, 6, 5), ToolTip = tag?.Journal?.Unit ?? "수치" };
        var metaRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        metaRow.Children.Add(ratingBox);
        if (!string.IsNullOrWhiteSpace(tag?.Journal?.Unit))
        {
            metaRow.Children.Add(new TextBlock { Text = $"  {tag.Journal.Unit}: ", VerticalAlignment = VerticalAlignment.Center, Foreground = ModernUi.MutedBrush });
            metaRow.Children.Add(valBox);
        }

        var body = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };
        body.Children.Add(ModernUi.FieldLabel(tag?.Journal?.Prompt ?? "한 줄 일지 남기기"));
        body.Children.Add(text);
        body.Children.Add(metaRow);

        (string, int?, double?)? res = null;
        void Save()
        {
            string c = text.Text.Trim();
            if (c.Length == 0) return;
            int? rt = ratingBox.SelectedIndex > 0 ? ratingBox.SelectedIndex : null;
            double? mv = double.TryParse(valBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : null;
            res = (c, rt, mv);
            win.DialogResult = true;
        }
        text.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Save(); } };

        var header = ModernUi.Header(ModernUi.Icons.FileText, title, tag is not null ? $"#{tag.Name} 주제 일지로 저장됩니다" : "날짜 칸 일지 항목으로 저장됩니다");
        var footer = ModernUi.ActionFooter([], ModernUi.SecondaryBtn("건너뛰기", (_, _) => win.Close()), ModernUi.PrimaryBtn("저장", (_, _) => Save()));
        win.Content = ModernUi.PageShell(header, footer, body);
        win.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) win.Close(); };
        text.Focus();
        win.ShowDialog();
        return res;
    }

    public static (int? Rating, double? Value)? ShowEditMeta(Window? owner, Item item, string? unit)
    {
        var win = new Window();
        ModernUi.ConfigureWindow(win, "일지 평점 · 수치", 380, 250);
        if (owner is not null) { win.Owner = owner; win.WindowStartupLocation = WindowStartupLocation.CenterOwner; }

        var ratingBox = new ComboBox { Width = 130 };
        ratingBox.Items.Add("평점 없음");
        for (int i = 1; i <= 5; i++) ratingBox.Items.Add(new string('★', i) + $" ({i})");
        ratingBox.SelectedIndex = item.Rating is >= 1 and <= 5 ? item.Rating.Value : 0;

        var valBox = new TextBox
        {
            Width = 110, Padding = new Thickness(6, 5, 6, 5),
            Text = item.MetricValue?.ToString(CultureInfo.InvariantCulture) ?? "",
        };

        var body = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };
        body.Children.Add(new TextBlock { Text = item.Content, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(ratingBox);
        row.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(unit) ? "   수치: " : $"   {unit}: ", VerticalAlignment = VerticalAlignment.Center, Foreground = ModernUi.MutedBrush });
        row.Children.Add(valBox);
        body.Children.Add(row);

        (int?, double?)? res = null;
        var header = ModernUi.Header(ModernUi.Icons.FileText, "일지 평점 · 수치", "기간 리포트와 주제 모아보기 통계에 반영됩니다");
        var footer = ModernUi.ActionFooter([], ModernUi.SecondaryBtn("취소", (_, _) => win.Close()), ModernUi.PrimaryBtn("저장", (_, _) =>
        {
            int? rt = ratingBox.SelectedIndex > 0 ? ratingBox.SelectedIndex : null;
            double? mv = double.TryParse(valBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : null;
            res = (rt, mv);
            win.DialogResult = true;
        }));
        win.Content = ModernUi.PageShell(header, footer, body);
        win.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) win.Close(); };
        win.ShowDialog();
        return res;
    }
}

/// <summary>
/// Topic timeline & journal detail view ("주제 모아보기"): shows yearly grass heatmap, streaks, goal progress,
/// quick journal entry input, chronological timeline (all / journal / todo / event), and Markdown export.
/// </summary>
internal static class TagDetailWindow
{
    private sealed record OpenSession(
        Window Window,
        Action Refresh,
        Func<IReadOnlyList<(string KindMark, string Text, bool Struck)>> ReadRows);

    private static OpenSession? _session;
    internal static bool DevOffscreen;
    internal static Window? DevOpenWindow => Volatile.Read(ref _session)?.Window;

    internal static IReadOnlyList<(string KindMark, string Text, bool Struck)> DevTimelineRows() =>
        Volatile.Read(ref _session)?.ReadRows() ?? [];

    private enum FilterMode { All, Journal, Todo, Event }

    internal enum TimelineKind { Todo, Event, Journal }

    /// <summary>Refresh the open topic detail window after calendar edits, completion toggles, or sync/import.</summary>
    public static void RefreshIfOpen()
    {
        if (Volatile.Read(ref _session) is not { } session) return;
        var dispatcher = session.Window.Dispatcher;
        if (dispatcher.HasShutdownStarted) return;
        void Run()
        {
            if (ReferenceEquals(Volatile.Read(ref _session), session) && !dispatcher.HasShutdownStarted)
                session.Refresh();
        }
        if (dispatcher.CheckAccess()) Run();
        else dispatcher.BeginInvoke(Run);
    }

    /// <summary>Close the open topic detail window (for example, when content lock is engaged).</summary>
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

    internal static bool IsRowCompleted(TimelineKind kind, bool done) =>
        done && kind is TimelineKind.Todo or TimelineKind.Event;

    internal static string KindMarker(TimelineKind kind, bool done) => kind switch
    {
        TimelineKind.Journal => "📝",
        TimelineKind.Event => done ? "📅 ✓" : "📅",
        TimelineKind.Todo => done ? "✓" : "☐",
        _ => "☐",
    };

    internal static string KindTooltip(TimelineKind kind, bool done) => kind switch
    {
        TimelineKind.Journal => "일지",
        TimelineKind.Event => done ? "완료된 일정" : "일정",
        TimelineKind.Todo => done ? "완료된 할 일" : "할 일",
        _ => "할 일",
    };

    internal static string MarkdownPrefix(TimelineKind kind, bool done) => kind switch
    {
        TimelineKind.Journal => "- 📝",
        TimelineKind.Event => done ? "- [x] 📅" : "- 📅",
        TimelineKind.Todo => done ? "- [x]" : "- [ ]",
        _ => "- [ ]",
    };

    private static string TagLabel(Tag t) => (string.IsNullOrEmpty(t.Icon) ? "" : t.Icon + " ") + "#" + t.Name;

    public static void Show(
        TagRepository tags,
        ItemRepository items,
        EventRepository events,
        Action<DateOnly> goTo,
        Action onChanged,
        string? initialTagId = null,
        Func<DateOnly, bool>? isDayOff = null)
    {
        if (Volatile.Read(ref _session) is { } prev) { prev.Window.Close(); }
        var allTags = tags.List(includeArchived: true).ToList();
        if (allTags.Count == 0)
        {
            System.Windows.MessageBox.Show("등록된 주제가 없습니다. 설정 → 주제 탭에서 주제를 먼저 만들어 주세요.", "주제 모아보기", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var win = new Window();
        var wa = SystemParameters.WorkArea;
        double initW = Math.Min(900, Math.Max(680, wa.Width - 48));
        double initH = Math.Min(740, Math.Max(540, wa.Height - 48));
        ModernUi.ConfigureWindow(win, "주제 모아보기 · 일지", initW, initH);
        win.ResizeMode = ResizeMode.CanResize;
        win.MinWidth = 640;
        win.MinHeight = 520;
        bool closed = false;
        bool syncingTags = false;
        bool suppressActivatedRefresh = false;
        if (DevOffscreen)
        {
            win.WindowStartupLocation = WindowStartupLocation.Manual;
            win.Left = -20000;
            win.Top = -20000;
            win.ShowActivated = false;
        }

        var tagBox = new ComboBox { Width = 180 };
        foreach (var t in allTags) tagBox.Items.Add(TagLabel(t));
        int startIdx = initialTagId is not null ? allTags.FindIndex(t => t.Id == initialTagId) : 0;
        tagBox.SelectedIndex = startIdx >= 0 ? startIdx : 0;

        var mode = FilterMode.All;
        var modeBtns = new List<(Button Btn, FilterMode Mode)>();
        var statsStrip = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var heatmapHost = new ContentControl();
        var timelinePanel = new StackPanel();
        var quickBox = new TextBox { Padding = new Thickness(8, 6, 8, 6), FontSize = 13 };
        var ratingBox = new ComboBox { Width = 96 };
        ratingBox.Items.Add("평점 없음");
        for (int i = 1; i <= 5; i++) ratingBox.Items.Add(new string('★', i));
        ratingBox.SelectedIndex = 0;
        var valBox = new TextBox { Width = 72, Padding = new Thickness(6, 5, 6, 5), ToolTip = "수치" };
        var unitLbl = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Foreground = ModernUi.MutedBrush, FontSize = 12, Margin = new Thickness(4, 0, 6, 0) };

        bool SyncTags()
        {
            string? selectedId = tagBox.SelectedIndex >= 0 && tagBox.SelectedIndex < allTags.Count
                ? allTags[tagBox.SelectedIndex].Id
                : initialTagId;
            var fresh = tags.List(includeArchived: true).ToList();
            if (fresh.Count == 0)
            {
                allTags = fresh;
                return false;
            }

            bool labelsChanged = fresh.Count != allTags.Count
                || !fresh.Select(t => (t.Id, Label: TagLabel(t))).SequenceEqual(allTags.Select(t => (t.Id, Label: TagLabel(t))));
            allTags = fresh;
            if (labelsChanged)
            {
                syncingTags = true;
                try
                {
                    tagBox.Items.Clear();
                    foreach (var t in allTags) tagBox.Items.Add(TagLabel(t));
                    int idx = selectedId is not null ? allTags.FindIndex(t => t.Id == selectedId) : 0;
                    tagBox.SelectedIndex = idx >= 0 ? idx : 0;
                }
                finally { syncingTags = false; }
            }
            return true;
        }

        Tag? CurrentTag()
        {
            if (allTags.Count == 0) return null;
            var selected = allTags[Math.Clamp(tagBox.SelectedIndex, 0, allTags.Count - 1)];
            var fresh = tags.Get(selected.Id);
            return fresh is { Deleted: false } ? fresh : null;
        }

        List<(DateOnly Day, TimelineKind Kind, string Text, bool Done, int? Rating, double? Val)> GatherTimeline(Tag tag)
        {
            var list = new List<(DateOnly, TimelineKind, string, bool, int?, double?)>();
            var itemIds = tags.GetEntityIdsByTag(EntityNames.Item, tag.Id);
            if (itemIds.Count > 0)
            {
                foreach (var it in items.GetMany(itemIds).Values.Where(i => !i.Deleted))
                {
                    if (!CountdownCalc.TryParseDate(it.Day, out var d)) continue;
                    list.Add((d, it.IsJournal ? TimelineKind.Journal : TimelineKind.Todo, it.Content, it.Done, it.Rating, it.MetricValue));
                }
            }
            var evIds = tags.GetEntityIdsByTag(EntityNames.Event, tag.Id);
            if (evIds.Count > 0)
            {
                var today = DateOnly.FromDateTime(DateTime.Today);
                var evs = events.GetAllActive().Where(e => evIds.Contains(e.Id)).ToList();
                var occs = EventOccurrences.Expand(evs, events.GetExceptions(), today.AddYears(-2), today.AddMonths(3), isDayOff);
                foreach (var o in occs)
                {
                    string tPrefix = o.StartTime is { } t ? $"{t:HH:mm} " : "";
                    list.Add((o.Date, TimelineKind.Event, tPrefix + o.Event.Title, o.Event.Done, null, null));
                }
            }
            return list.OrderByDescending(x => x.Item1).ToList();
        }

        void Refresh()
        {
            if (closed) return;
            if (!SyncTags() || CurrentTag() is not { } tag)
            {
                win.Close();
                return;
            }
            unitLbl.Text = tag.Journal?.Unit ?? "";
            valBox.Visibility = string.IsNullOrWhiteSpace(tag.Journal?.Unit) ? Visibility.Collapsed : Visibility.Visible;

            foreach (var (b, m) in modeBtns)
            {
                bool on = m == mode;
                b.Background = on ? ModernUi.AccentSoftBrush : Brushes.White;
                b.BorderBrush = on ? ModernUi.AccentBrush : ModernUi.LineBrush;
                b.Foreground = on ? ModernUi.AccentBrush : ModernUi.InkBrush;
            }

            var all = GatherTimeline(tag);
            var today = DateOnly.FromDateTime(DateTime.Today);
            var yearRange = PeriodRange.Of(PeriodKind.Year, today, today);
            var dayHeat = new Dictionary<DateOnly, DayHeat>();
            foreach (var g in all.Where(x => x.Day >= yearRange.From && x.Day <= yearRange.To).GroupBy(x => x.Day))
            {
                int ev = g.Count(x => x.Kind == TimelineKind.Event), td = g.Count(x => x.Kind == TimelineKind.Todo && x.Done), tt = g.Count(x => x.Kind == TimelineKind.Todo), j = g.Count(x => x.Kind == TimelineKind.Journal);
                int sc = ev * 2 + td + j * 2;
                int lvl = sc == 0 ? 0 : sc <= 1 ? 1 : sc <= 3 ? 2 : sc <= 5 ? 3 : 4;
                dayHeat[g.Key] = new DayHeat(g.Key, ev, 0, tt, td, j, lvl);
            }
            heatmapHost.Content = Charts.CalendarHeatmap(yearRange, dayHeat, d => goTo(d), tag.Color);

            var (curStreak, longStreak) = PeriodStatsCalculator.ComputeStreaks(all.Select(x => x.Day), today);
            var ratings = all.Where(x => x.Rating is >= 1 and <= 5).Select(x => x.Rating!.Value).ToList();
            var vals = all.Where(x => x.Val.HasValue).Select(x => x.Val!.Value).ToList();

            statsStrip.Children.Clear();
            void Pill(string txt)
            {
                var p = ModernUi.Pill(txt, ModernUi.InkBrush, ModernUi.HoverBrush, ModernUi.LineBrush);
                p.Margin = new Thickness(0, 0, 6, 4);
                statsStrip.Children.Add(p);
            }
            Pill($"전체 {all.Count}건");
            Pill($"일지 {all.Count(x => x.Kind == TimelineKind.Journal)}건");
            Pill($"연속 {curStreak}일 (최장 {longStreak}일)");
            if (ratings.Count > 0) Pill($"평균 ★{ratings.Average():0.0}");
            if (vals.Count > 0) Pill($"누적 {vals.Sum():0.#}{tag.Journal?.Unit ?? ""}");
            if (tag.Goal is { IsActive: true } g0) Pill($"🎯 목표 {(g0.Per == TagGoalPeriod.Week ? "매주" : "매월")} {g0.Target}{(g0.Kind == TagGoalKind.Minutes ? "분" : "회")}");

            var shown = all.Where(x => mode switch
            {
                FilterMode.Journal => x.Kind == TimelineKind.Journal,
                FilterMode.Todo => x.Kind == TimelineKind.Todo,
                FilterMode.Event => x.Kind == TimelineKind.Event,
                _ => true,
            }).Take(200).ToList();

            timelinePanel.Children.Clear();
            if (shown.Count == 0)
            {
                timelinePanel.Children.Add(new TextBlock { Text = "해당하는 기록이 아직 없습니다.", Foreground = ModernUi.MutedBrush, FontSize = 12.5, Margin = new Thickness(0, 6, 0, 6) });
                return;
            }
            foreach (var row in shown)
            {
                var g = new Grid { Margin = new Thickness(0, 4, 0, 4) };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(94) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var dBtn = new TextBlock
                {
                    Text = $"{row.Day:yyyy.MM.dd}", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.AccentBrush,
                    Cursor = System.Windows.Input.Cursors.Hand, VerticalAlignment = VerticalAlignment.Center, ToolTip = "달력에서 보기",
                };
                var capDay = row.Day;
                dBtn.MouseLeftButtonUp += (_, _) => goTo(capDay);
                g.Children.Add(dBtn);

                bool isDone = IsRowCompleted(row.Kind, row.Done);

                var kindTxt = new TextBlock
                {
                    Text = KindMarker(row.Kind, row.Done),
                    FontSize = 12.5, Foreground = row.Kind == TimelineKind.Journal ? ModernUi.AccentBrush : ModernUi.MutedBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 6, 0),
                    ToolTip = KindTooltip(row.Kind, row.Done),
                };
                Grid.SetColumn(kindTxt, 1);
                g.Children.Add(kindTxt);

                var bodyTxt = new TextBlock
                {
                    Text = row.Text, FontSize = 13, Foreground = isDone ? ModernUi.MutedBrush : ModernUi.InkBrush,
                    TextWrapping = TextWrapping.Wrap, TextDecorations = isDone ? TextDecorations.Strikethrough : null,
                };
                Grid.SetColumn(bodyTxt, 2);
                g.Children.Add(bodyTxt);

                var rightParts = new List<string>();
                if (row.Rating is >= 1 and <= 5) rightParts.Add($"★{row.Rating}");
                if (row.Val is { } v) rightParts.Add($"{v:0.#}{tag.Journal?.Unit ?? ""}");
                if (rightParts.Count > 0)
                {
                    var rt = new TextBlock { Text = string.Join(" · ", rightParts), FontSize = 11.5, Foreground = ModernUi.MutedBrush, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                    Grid.SetColumn(rt, 3);
                    g.Children.Add(rt);
                }

                timelinePanel.Children.Add(new Border
                {
                    BorderBrush = ModernUi.LineBrush, BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(0, 3, 0, 5), Child = g,
                });
            }
        }

        void AddQuickJournal()
        {
            string txt = quickBox.Text.Trim();
            if (txt.Length == 0) return;
            if (!SyncTags() || CurrentTag() is not { } tag) { win.Close(); return; }
            var todayKey = DateOnly.FromDateTime(DateTime.Today).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            int? rt = ratingBox.SelectedIndex > 0 ? ratingBox.SelectedIndex : null;
            double? mv = double.TryParse(valBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : null;
            var added = items.AddJournal(todayKey, txt, rt, mv);
            tags.SetEntityTags(EntityNames.Item, added.Id, [tag.Id]);
            quickBox.Text = "";
            valBox.Text = "";
            ratingBox.SelectedIndex = 0;
            onChanged();
            Refresh();
        }
        quickBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; AddQuickJournal(); } };

        void ExportMarkdown()
        {
            if (!SyncTags() || CurrentTag() is not { } tag) { win.Close(); return; }
            var entries = GatherTimeline(tag);
            string safeName = string.Concat(tag.Name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
            var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "Markdown 파일|*.md", FileName = $"M-DeskCal-{safeName}-일지.md" };
            bool? saved;
            suppressActivatedRefresh = true;
            try { saved = dlg.ShowDialog(win); }
            finally { suppressActivatedRefresh = false; }
            if (saved != true) return;
            string[] dow = ["일", "월", "화", "수", "목", "금", "토"];
            var sb = new StringBuilder();
            sb.AppendLine($"# #{tag.Name} 기록 모음");
            sb.AppendLine();
            foreach (var g in entries.GroupBy(e => e.Day).OrderByDescending(g => g.Key))
            {
                sb.AppendLine($"## {g.Key:yyyy-MM-dd} ({dow[(int)g.Key.DayOfWeek]})");
                foreach (var e in g)
                {
                    string meta = "";
                    if (e.Rating is >= 1 and <= 5) meta += $" ★{e.Rating}";
                    if (e.Val is { } v) meta += $" ({v:0.#}{tag.Journal?.Unit ?? ""})";
                    string prefix = MarkdownPrefix(e.Kind, e.Done);
                    sb.AppendLine($"{prefix} {e.Text}{meta}");
                }
                sb.AppendLine();
            }
            File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(false));
        }

        // Top controls
        var topBar = new DockPanel();
        var exportBtn = ModernUi.SecondaryBtn("Markdown 내보내기", (_, _) => ExportMarkdown());
        DockPanel.SetDock(exportBtn, Dock.Right);
        topBar.Children.Add(exportBtn);

        var leftTop = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftTop.Children.Add(tagBox);
        foreach (var (lbl, m) in new[] { ("전체", FilterMode.All), ("일지", FilterMode.Journal), ("할 일", FilterMode.Todo), ("일정", FilterMode.Event) })
        {
            var cm = m;
            var b = ModernUi.ChipBtn(lbl, (_, _) => { mode = cm; Refresh(); });
            b.Margin = new Thickness(6, 0, 0, 0);
            modeBtns.Add((b, m));
            leftTop.Children.Add(b);
        }
        topBar.Children.Add(leftTop);
        tagBox.SelectionChanged += (_, _) => { if (!syncingTags) Refresh(); };

        // Quick journal entry bar
        var qGrid = new Grid();
        qGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        qGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        qGrid.Children.Add(quickBox);
        var qRight = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 0) };
        qRight.Children.Add(ratingBox);
        qRight.Children.Add(valBox);
        qRight.Children.Add(unitLbl);
        qRight.Children.Add(ModernUi.PrimaryBtn("오늘 일지 추가", (_, _) => AddQuickJournal()));
        Grid.SetColumn(qRight, 1);
        qGrid.Children.Add(qRight);

        var content = new StackPanel { Margin = new Thickness(16, 12, 16, 16) };
        content.Children.Add(ModernUi.Card(new StackPanel { Children = { topBar, statsStrip } }, new Thickness(14, 10, 14, 10)));
        content.Children.Add(ModernUi.Card(new StackPanel { Children = { ModernUi.FieldLabel("올해 활동 히트맵", new Thickness(0, 0, 0, 6)), heatmapHost } }, new Thickness(14, 10, 14, 10)));
        content.Children.Add(ModernUi.Card(new StackPanel { Children = { ModernUi.FieldLabel("오늘 한 줄 일지 남기기 (날짜 칸 목록과 통합 관리)", new Thickness(0, 0, 0, 6)), qGrid } }, new Thickness(14, 10, 14, 10)));
        content.Children.Add(ModernUi.Card(new StackPanel { Children = { ModernUi.FieldLabel("타임라인", new Thickness(0, 0, 0, 6)), timelinePanel } }, new Thickness(14, 10, 14, 10)));

        var header = ModernUi.Header(ModernUi.Icons.Hash, "주제 모아보기 · 일지", "주제별 일지·할 일·일정 타임라인과 연간 히트맵, 연속 기록을 확인합니다");
        var footer = ModernUi.ActionFooter([], ModernUi.SecondaryBtn("닫기", (_, _) => win.Close()));
        win.Content = ModernUi.PageShell(header, footer, new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        win.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) win.Close(); };

        var session = new OpenSession(
            win,
            Refresh,
            () => timelinePanel.Children
                .OfType<Border>()
                .Select(b => b.Child)
                .OfType<Grid>()
                .Where(g => g.Children.Count >= 3)
                .Select(g =>
                {
                    var k = (g.Children[1] as TextBlock)?.Text ?? "";
                    var body = g.Children[2] as TextBlock;
                    return (k, body?.Text ?? "", body?.TextDecorations is { Count: > 0 });
                })
                .ToList());
        Volatile.Write(ref _session, session);
        win.Closed += (_, _) =>
        {
            closed = true;
            Interlocked.CompareExchange(ref _session, null, session);
        };
        Refresh();
        if (closed) return;
        win.Show();
        if (!DevOffscreen) win.Activate();
        win.Activated += (_, _) => { if (!suppressActivatedRefresh) Refresh(); };
    }
}
