using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using DeskCal.Core;
using DeskCal.Core.Calendars;
using DeskCal.Data;

namespace DeskCal.App;

/// <summary>
/// Developer-only checks run with <c>--snapshot=DIR</c>: renders the board and dialogs offscreen to PNG files and drives
/// the editors through their real code paths, so UI wiring can be verified without touching the screen.
/// </summary>
internal static class DevHarness
{
    public static void Run(MainWindow board, ItemRepository items, EventSeriesService series, EventRepository events,
                           ReminderRepository reminders, KoreanDays days, string dir, bool seed,
                           CountdownRepository countdowns, SearchService search, HistoryRepository history, ExchangeService exchange,
                           NoteRepository notes, TimetableRepository timetable, SettingsStore settings, TagRepository? tags = null, DeskCalDb? db = null)
    {
        Directory.CreateDirectory(dir);
        var report = new StringBuilder();
        board.Left = -20000; board.Top = -20000;
        board.Show();
        var today = DateOnly.FromDateTime(DateTime.Today);
        string D(int offset) => today.AddDays(offset).ToString("yyyy-MM-dd");

        if (seed)
        {
            items.ReplaceDay(D(0), ["기획서 검토", "점심 약속 12:00", "운동", "장보기", "책 반납"]);
            items.ReplaceDay(D(2), ["치과 예약", "세금 신고"]);
            items.ReplaceDay(D(-3), ["보고서 제출", "팀 회식"]);
            items.ReplaceDay(D(5), ["월간 회의 준비"]);
            var day2 = items.GetByDay(D(2));
            items.SetDone(day2[1].Id, true);
            items.SetTextColor(day2[0].Id, "#FFE066");
            items.SetColor(items.GetByDay(D(0))[0].Id, "#74C0FC");
            items.SetDone(items.GetByDay(D(-3))[0].Id, true);
            reminders.Add(ReminderOwner.Item, items.GetByDay(D(0))[1].Id, 0, "09:00");

            series.Create(Draft("팀 회의", today, new TimeOnly(10, 0), new TimeOnly(11, 0), new RecurrenceRule { Kind = RepeatKind.Weekly }, new ReminderSpec(10)));
            series.Create(Draft("스탠드업", today.AddDays(-14), new TimeOnly(9, 30), null, new RecurrenceRule { Kind = RepeatKind.Weekday }));
            series.Create(new EventDraft("출장", "", today.AddDays(1), null, today.AddDays(3), null, RecurrenceRule.None, "#FFA94D", []));
            series.Create(new EventDraft("프로젝트 마감", "", today.AddDays(4), null, null, null, RecurrenceRule.None, "#FF6B6B", [new ReminderSpec(1440, "09:00")]));
            series.Create(new EventDraft("월말 정산", "", new DateOnly(today.Year, today.Month, 1), null, null, null, new RecurrenceRule { Kind = RepeatKind.MonthLastDay }, null, []));
            series.Create(new EventDraft("영단어 복습", "", today.AddDays(-1), null, null, null, new RecurrenceRule { Kind = RepeatKind.Ebbinghaus }, "#69DB7C", []));
        }

        foreach (var mode in Enum.GetValues<DisplayMode>())
        {
            board.ApplySettings(new BoardSettings { Mode = mode, ShowWeekNumbers = true, FirstDayOfWeek = DayOfWeek.Monday, MaxRows = 5 });
            board.SaveSnapshot(Path.Combine(dir, $"{(int)mode}-{mode}.png"));
        }
        board.ApplySettings(new BoardSettings { Mode = DisplayMode.FixedMonth });
        foreach (var (y, m) in new[] { (2026, 2), (2026, 5), (2026, 10), (2025, 10) })
        {
            board.GoTo(new DateOnly(y, m, 1));
            board.SaveSnapshot(Path.Combine(dir, $"m4-{y}-{m:00}.png"));
        }
        board.GoToday();
        board.SaveSnapshot(Path.Combine(dir, "m5-board.png"));
        board.SetSyncResult(new MainWindow.SyncStatusBadgeData(3, 2, 0, 0, "17:40 동기화 완료"));
        board.SaveSnapshot(Path.Combine(dir, "m5-board-sync.png"));
        board.SetSyncResult(null);
        board.ApplySettings(new BoardSettings { Mode = DisplayMode.FixedMonth, Bullet = BulletStyle.Number });
        board.SaveSnapshot(Path.Combine(dir, "m3-numbered.png"));
        board.ApplySettings(new BoardSettings { Mode = DisplayMode.FixedMonth, Bullet = BulletStyle.None, ShowCompleted = false });
        board.SaveSnapshot(Path.Combine(dir, "m3-hide-completed.png"));
        board.ApplySettings(new BoardSettings { Mode = DisplayMode.FixedMonth });
        board.OpenEditor(today);
        board.SaveSnapshot(Path.Combine(dir, "m3-editor.png"));

        SettingsSnapshots(board, settings, dir, report);

        // M6: the tray icon at 16 px (real size) and 64 px (to look at), over the taskbar colours.
        foreach (int px in new[] { 16, 64 })
        {
            using var icon = TrayIcon.Create(px);
            using var bmp = new System.Drawing.Bitmap(px * 2, px * 2);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.Clear(System.Drawing.Color.FromArgb(0x20, 0x20, 0x20));
                g.DrawIcon(icon, new System.Drawing.Rectangle(px / 2, px / 2, px, px));
            }
            bmp.Save(Path.Combine(dir, $"m6-tray-{px}.png"), System.Drawing.Imaging.ImageFormat.Png);
        }

        if (seed)
        {
            // M3: type new text into the day editor and check what reached the database.
            var before = items.GetByDay(D(0));
            board.EditorText = "기획서 검토\r\n새 항목\r\n\r\n운동   ";
            board.CommitEditor();
            var after = items.GetByDay(D(0));
            bool ok3 = after.Select(i => i.Content).SequenceEqual(["기획서 검토", "새 항목", "운동"])
                       && after[0].Id == before[0].Id && after[0].BgColor == "#74C0FC"
                       && after[2].Id == before[2].Id && after[1].Id == before[1].Id;
            report.AppendLine($"{(ok3 ? "PASS" : "FAIL")}: day editor -> {string.Join(" | ", after.Select(i => i.Content))}");
            board.SaveSnapshot(Path.Combine(dir, "m3-after-edit.png"));

            ItemOptionChecks(board, items, settings, countdowns, today, dir, report);

            EventEditorSelfTests(series, events, reminders, countdowns, settings, today, dir, report, tags);
            DragMoveSelfTests(series, events, items, countdowns, today, report);
            BugiScheduleSelfTests(items, events, days, today, dir, report);
            SearchHistoryCountdownChecks(board, items, search, history, countdowns, today, dir, report);
            ExchangeChecks(exchange, dir, report);
            Milestone9Checks(board, items, events, days, notes, history, timetable, settings, exchange, dir, report);
            CellChecks(board, items, series, events, days, tags, today, dir, report);
            if (tags is not null) TagDetailSelfTests(tags, items, series, events, today, dir, report);
            if (tags is not null && db is not null) DashboardSelfTests(db, tags, items, series, events, countdowns, timetable, settings, days, today, dir, report);
        }

        File.WriteAllText(Path.Combine(dir, "selftest.txt"), report.ToString());
    }

    /// <summary>The day editor's option buttons: done / colours through the editor, and the repeat, reminder, countdown dialogs and the palette as PNGs.</summary>
    private static void ItemOptionChecks(MainWindow board, ItemRepository items, SettingsStore settings, CountdownRepository countdowns, DateOnly today, string dir, StringBuilder report)
    {
        string day = today.ToString("yyyy-MM-dd");
        board.OpenEditor(today);
        board.DevCaretToLine(1);
        board.DevDone();                                    // "새 항목" -> done
        board.DevCaretToLine(0);
        board.DevColor("#E53935", "#FFE08A");               // first line: red text on a yellow cell
        var stored = items.GetByDay(day);
        bool ok = stored.Count == 3 && stored[1].Done && !stored[0].Done && !stored[2].Done
                  && stored[0].TextColor == "#E53935" && stored[0].BgColor == "#FFE08A";
        var lines = board.DevLines();
        bool shown = lines.Count == 3 && lines[1].Struck && !lines[0].Struck && lines[0].Foreground == "#FFE53935" && lines[2].Foreground == "#FFFFFFFF";      // untouched lines keep the editor's white
        report.AppendLine($"{(ok ? "PASS" : "FAIL")}: editor done/colour buttons -> {string.Join(" | ", stored.Select(i => $"{i.Content}[done={i.Done},fg={i.TextColor},bg={i.BgColor}]"))}");
        report.AppendLine($"{(shown ? "PASS" : "FAIL")}: editor lines show the state -> {string.Join(" | ", lines.Select(l => $"{l.Text}[struck={l.Struck},fg={l.Foreground}]"))}");
        board.SaveSnapshot(Path.Combine(dir, "opt-editor.png"));
        board.DevCaretToLine(1);
        board.DevDone();                                    // and back
        bool undone = !items.GetByDay(day)[1].Done;
        report.AppendLine($"{(undone ? "PASS" : "FAIL")}: editor done button toggles back");
        board.CommitEditor();

        var white = System.Windows.Media.Colors.White;
        const string sample = "★2026 공공 AI 대전환 챌린지 (본 제출)";
        void Snap(string file, Action show)
        {
            ItemDialog.Preview = win => RenderToPng((FrameworkElement)win.Content, Path.Combine(dir, file), win.Width, 0, white);
            try { show(); } finally { ItemDialog.Preview = null; }
        }
        Snap("opt-repeat.png", () => RepeatDialog.Show(null, sample, today, new RecurrenceRule { Kind = RepeatKind.Weekly }));
        Snap("opt-reminder.png", () => ReminderDialog.Show(null, sample, today, [new Reminder("r", ReminderOwner.Item, "i", 0, "09:15", null, null), new Reminder("r2", ReminderOwner.Item, "i", 1440, "09:15", null, null)]));
        Snap("opt-countdown.png", () => ItemCountdownDialog.Show(null, sample, today.AddDays(30), null));

        settings.SetString("editor.recent_text_colors", "#E53935,#4CAF50");
        settings.SetString("editor.recent_cell_colors", "#FFE08A");
        RenderToPng(ColorPickerPopup.BuildContent(settings, "#E53935", "#FFE08A", (_, _) => { }, _ => { }), Path.Combine(dir, "opt-colors.png"), 0, 0, white);
        settings.Remove("editor.recent_text_colors");
        settings.Remove("editor.recent_cell_colors");
        report.AppendLine("PASS: option dialogs and palette rendered (opt-*.png)");

        var third = items.GetByDay(day)[2];
        board.DevMakeMarks(third.Id);
        var nextWeek = items.GetByDay(today.AddDays(7).ToString("yyyy-MM-dd")).FirstOrDefault(i => i.Content == third.Content);
        bool repeated = nextWeek is not null && nextWeek.SeriesId == items.Get(third.Id)!.SeriesId && items.Get(third.Id)!.CountdownId is not null;
        board.SaveSnapshot(Path.Combine(dir, "opt-board-marks.png"));
        report.AppendLine($"{(repeated ? "PASS" : "FAIL")}: repeat + countdown marks on the board (opt-board-marks.png)");
        foreach (var cd in countdowns.List().Where(c => c.Id == items.Get(third.Id)!.CountdownId)) countdowns.Delete(cd.Id);   // the later countdown checks expect their own list
        items.SetCountdown(third.Id, null);
    }

    /// <summary>The settings window, one PNG per tab, plus a check that a change made through it reaches the board and the database.</summary>
    private static void SettingsSnapshots(MainWindow board, SettingsStore store, string dir, StringBuilder report)
    {
        var boardStore = new BoardSettingsStore(store);
        var host = new SettingsHost(
            Get: () => board.Settings,
            Update: change => { board.ApplySettings(change(board.Settings)); boardStore.Save(board.Settings); },
            ResetDefaults: () => { boardStore.ResetToDefaults(); board.ApplySettings(boardStore.Load()); },
            GetPrefs: () => new AppPreferences(), SetPrefs: _ => { },
            GetAutoStart: () => false, SetAutoStart: _ => { },
            GetTimetableWidget: () => false, SetTimetableWidget: _ => { },
            OpenCountdowns: () => { }, OpenTimetable: () => { },
            EditHolidays: () => { }, ReloadHolidays: () => { }, OpenDataFolder: () => { }, ShowDiagnostics: () => { });

        board.ApplySettings(new BoardSettings());
        for (int tab = 0; tab < SettingsWindow.TabCount; tab++)
        {
            var win = SettingsWindow.CreateForSnapshot(host, tab);
            RenderToPng(win.Surface, Path.Combine(dir, $"settings-{tab}.png"), 800, 680, System.Windows.Media.Color.FromRgb(0xEE, 0xF1, 0xF6));
        }

        var before = board.Settings;
        host.Update(s => s with { Mode = DisplayMode.FloatingMonth, PastWeeks = 1, LineGap = 3, MoveDoneToBottom = false });
        var saved = boardStore.Load();
        bool ok = board.Settings.Mode == DisplayMode.FloatingMonth && saved.PastWeeks == 1 && saved.LineGap == 3 && !saved.MoveDoneToBottom;
        report.AppendLine($"{(ok ? "PASS" : "FAIL")}: settings window change reaches the board and the database");
        board.SaveSnapshot(Path.Combine(dir, "settings-applied-floating.png"));
        host.ResetDefaults();
        report.AppendLine($"{(board.Settings == new BoardSettings() && before == new BoardSettings() ? "PASS" : "FAIL")}: settings reset to defaults");
        board.ApplySettings(new BoardSettings { Mode = DisplayMode.FixedMonth });
    }

    /// <summary>Flat-background offscreen render of any element (the board's own snapshot has its own copy).</summary>
    internal static void RenderToPng(FrameworkElement root, string path, double w = 0, double h = 0, System.Windows.Media.Color? bg = null)
    {
        root.Measure(new Size(w > 0 ? w : double.PositiveInfinity, h > 0 ? h : double.PositiveInfinity));
        double rw = w > 0 ? w : root.DesiredSize.Width, rh = h > 0 ? h : root.DesiredSize.Height;
        root.Arrange(new Rect(0, 0, rw, rh));
        root.UpdateLayout();
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(bg ?? System.Windows.Media.Color.FromRgb(0x3A, 0x5F, 0x7A)), null, new Rect(0, 0, rw, rh));
            dc.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, rw, rh));
        }
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(rw), (int)Math.Ceiling(rh), 96, 96, PixelFormats.Pbgra32);
        bmp.Render(dv);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    private static void SearchHistoryCountdownChecks(MainWindow board, ItemRepository items, SearchService search, HistoryRepository history,
                                                    CountdownRepository countdowns, DateOnly today, string dir, StringBuilder report)
    {
        void Check(string name, bool ok, string detail = "") => report.AppendLine($"{(ok ? "PASS" : "FAIL")}: {name}{(detail.Length > 0 ? " -> " + detail : "")}");

        // history: edit a seeded line twice, look at the list, restore the oldest
        var target = items.GetByDay(today.ToString("yyyy-MM-dd"))[2];            // "운동"
        items.UpdateContent(target.Id, "운동 30분");
        items.UpdateContent(target.Id, "운동 1시간");
        var versions = history.List(EntityNames.Item, target.Id);
        Check("history lists earlier versions newest first", versions.Count == 2 && versions[0].Content == "운동 30분" && versions[1].Content == "운동", string.Join(" | ", versions.Select(v => v.Content)));
        items.RestoreFromHistory(versions[1].Id);
        Check("restore brings the old text back and keeps the replaced one", items.Get(target.Id)!.Content == "운동" && history.List(EntityNames.Item, target.Id).Count == 3);

        // search over the seeded data
        var hits = search.Run(new SearchQuery("회의"));
        Check("search finds 회의 in a to-do line and an event", hits.Any(h => h.Kind == SearchKind.Item) && hits.Any(h => h.Kind == SearchKind.Event), string.Join(", ", hits.Select(h => $"{h.Kind}:{h.Text}")));
        var done = search.Run(new SearchQuery("", Done: DoneFilter.Done));
        Check("done filter", done.Count == 2 && done.All(h => h.Done), done.Count.ToString());
        var yellow = search.Run(new SearchQuery("", TextColor: "#FFE066"));
        Check("colour filter", yellow.Count == 1 && yellow[0].Text == "치과 예약", yellow.Count.ToString());

        // countdowns: card + strip under the calendar
        countdowns.Add("기말시험", today.AddDays(12).ToString("yyyy-MM-dd"), CountdownType.Exam, showCard: true, showBottom: true);
        var bday = new DateOnly(1990, today.Month, Math.Min(today.Day, 28)).AddDays(30);
        countdowns.Add("민수 생일", bday.ToString("yyyy-MM-dd"), CountdownType.Birthday, showCard: true, showBottom: true);
        countdowns.Add("만난 날", today.AddDays(-99).ToString("yyyy-MM-dd"), CountdownType.Memorial, showCard: true);
        countdowns.Add("설날", "2000-01-01", CountdownType.Festival, showBottom: true, lunar: true);
        var ordered = CountdownCalc.Ordered(countdowns.List(), today);
        Check("countdowns computed", ordered.Count == 4 && ordered[0].Status.Label == "D-12", string.Join(", ", ordered.Select(o => CountdownCalc.Summary(o.Countdown, o.Status))));

        board.ApplySettings(new BoardSettings { Mode = DisplayMode.FixedMonth });
        board.GoToday();
        board.Refresh();
        board.SaveSnapshot(Path.Combine(dir, "m7-board-with-countdowns.png"));

        var cards = new CountdownCardsWindow();
        cards.Rebuild(CountdownCalc.Ordered(countdowns.List().Where(c => c.ShowCard), today), new BoardSettings());
        cards.SaveSnapshot(Path.Combine(dir, "m7-cards.png"));

        SearchWindow.Snapshot(search, items, history, "회의", Path.Combine(dir, "m7-search.png"));
        Check("snapshots written", File.Exists(Path.Combine(dir, "m7-search.png")) && File.Exists(Path.Combine(dir, "m7-cards.png")));
    }

    /// <summary>Write the seeded data as JSON / CSV / ICS next to the snapshots (so the files can be inspected) and read each back.</summary>
    private static void ExchangeChecks(ExchangeService exchange, string dir, StringBuilder report)
    {
        var bundle = exchange.Collect();
        foreach (var format in Enum.GetValues<ExchangeFormat>().Where(f => f != ExchangeFormat.Xlsx))
        {
            string path = Path.Combine(dir, "m8-export" + ExchangeFiles.Extension(format));
            ExchangeFiles.WriteFile(path, format, bundle, DateTimeOffset.Now);
            var read = ExchangeFiles.ReadFile(path);
            bool ok = read.Bundle.Items.Count == bundle.Items.Count && read.Bundle.Events.Count == bundle.Events.Count && read.Warnings.Count == 0;
            report.AppendLine($"{(ok ? "PASS" : "FAIL")}: export {format} -> {new FileInfo(path).Length} bytes, read back items={read.Bundle.Items.Count}/{bundle.Items.Count} events={read.Bundle.Events.Count}/{bundle.Events.Count} warnings={read.Warnings.Count}");
        }
    }

    /// <summary>M9: notes, timetable (editor + widget), background photos, content lock, print page, Excel file.</summary>
    private static void Milestone9Checks(MainWindow board, ItemRepository items, EventRepository events, KoreanDays days, NoteRepository notes,
                                         HistoryRepository history, TimetableRepository timetable, SettingsStore settings, ExchangeService exchange,
                                         string dir, StringBuilder report)
    {
        void Check(string name, bool ok, string detail = "") => report.AppendLine($"{(ok ? "PASS" : "FAIL")}: {name}{(detail.Length > 0 ? " -> " + detail : "")}");
        var today = DateOnly.FromDateTime(DateTime.Today);

        // --- notes
        var n1 = notes.Add("장보기", "우유\n빵\n달걀"); notes.SetColor(n1.Id, "#FFE066"); notes.SetPinned(n1.Id, true);
        notes.Update(n1.Id, "장보기", "우유\n빵\n달걀\n치즈");
        var n2 = notes.Add("회의 메모", "안건 1. 일정 점검\n안건 2. 예산");
        var folders = new NoteFolders(settings, notes);
        NotesWindow.Snapshot(notes, history, folders, new NoteOrder(settings, notes), Path.Combine(dir, "m9-notes.png"));
        Check("notes written and rendered", File.Exists(Path.Combine(dir, "m9-notes.png")) && notes.List().Count == 2 && history.List(EntityNames.Note, n1.Id).Count == 1);

        string editDb = Path.Combine(dir, $"m9-notes-edit-{Guid.NewGuid():N}.db");      // its own notes, away from the counts above
        var scratch = new DeskCalDb(editDb); scratch.Migrate();
        var (scratchNotes, scratchHistory) = (new NoteRepository(scratch, new SystemClock()), new HistoryRepository(scratch, new SystemClock()));
        var scratchFolders = new NoteFolders(new SettingsStore(scratch), scratchNotes);
        var scratchOrder = new NoteOrder(new SettingsStore(scratch), scratchNotes);
        foreach (var (name, ok, detail) in NotesWindow.EditCheck(scratchNotes, scratchHistory, scratchFolders, scratchOrder).Concat(NotesWindow.OpenCheck(board, notes)))
            Check("notes: " + name, ok, detail.ReplaceLineEndings(" "));

        // the window with folders, long titles and several selected notes, also at its smallest
        scratchFolders.Add("업무"); scratchFolders.Add("빈 폴더");
        foreach (var (title, text, folder, pin) in new[]
        {
            ("장보기", "우유, 빵, 달걀", null, true), ("아주 긴 제목은 목록에서 줄임표로 잘리고 핀은 그대로 보인다", "내용도 길면 한 줄에서 잘리고 가로 스크롤은 생기지 않는다", "업무", true),
            ("회의 안건", "일정 점검", "업무", false), ("읽을 책", "소설 두 권", "폰에서 만든 폴더", false),
        })
        {
            var n = scratchNotes.Add(title, text);
            scratchNotes.SetFolder(n.Id, folder); scratchNotes.SetPinned(n.Id, pin);
        }
        NotesWindow.Snapshot(scratchNotes, scratchHistory, scratchFolders, scratchOrder, Path.Combine(dir, "notes-folders.png"), selected: 3);
        NotesWindow.Snapshot(scratchNotes, scratchHistory, scratchFolders, scratchOrder, Path.Combine(dir, "notes-folder-view.png"), folder: "업무");
        NotesWindow.Snapshot(scratchNotes, scratchHistory, scratchFolders, scratchOrder, Path.Combine(dir, "notes-small.png"), 564, 441);
        NotesWindow.Snapshot(scratchNotes, scratchHistory, scratchFolders, scratchOrder, Path.Combine(dir, "notes-small-empty.png"), 564, 441, folder: "빈 폴더", selected: 0);
        NotesWindow.Snapshot(scratchNotes, scratchHistory, scratchFolders, scratchOrder, Path.Combine(dir, "notes-drag.png"), selected: 2, dragTo: 150);
        NotesWindow.SnapshotNameDialog(Path.Combine(dir, "notes-folder-name.png"));
        NotePanelChecks(board, notes, dir, Check);

        // --- timetable: a week, widget + editor
        timetable.SetCell(DayOfWeek.Monday, 1, "수학", "301호", "#74C0FC");
        timetable.SetCell(DayOfWeek.Monday, 2, "영어", "", "#FFE066");
        timetable.SetCell(DayOfWeek.Tuesday, 1, "국어", "201호", "#69DB7C");
        timetable.SetCell(DayOfWeek.Wednesday, 3, "체육", "운동장", "#FFA94D");
        timetable.SetCell(DayOfWeek.Thursday, 5, "과학", "실험실", "#B197FC");
        timetable.SetCell(DayOfWeek.Friday, 7, "동아리");
        var widget = new TimetableWidgetWindow();
        widget.Rebuild(timetable.LoadConfig(settings), timetable.GetCells(), new BoardSettings());
        widget.SaveSnapshot(Path.Combine(dir, "m9-timetable-widget.png"));
        TimetableWindow.Snapshot(timetable, settings, Path.Combine(dir, "m9-timetable-editor.png"));
        Check("timetable cells stored", timetable.GetCells().Count == 6);

        // --- background photos: three generated pictures, each fit mode
        string skinDir = Path.Combine(dir, "skin-photos");
        Directory.CreateDirectory(skinDir);
        for (int i = 0; i < 3; i++) MakePicture(Path.Combine(skinDir, $"photo{i + 1}.png"), 900, 600, i);
        File.WriteAllText(Path.Combine(skinDir, "broken.png"), "not a picture");        // must be skipped, not crash
        foreach (var fit in new[] { SkinFit.Fill, SkinFit.Fit, SkinFit.Tile })
        {
            board.ApplySettings(new BoardSettings { Mode = DisplayMode.FixedMonth, SkinFolder = skinDir, SkinFit = fit, BackgroundOpacity = 0.8 });
            board.SaveSnapshot(Path.Combine(dir, $"m9-skin-{fit}.png"));
        }
        Check("skin: unreadable picture is skipped", MainWindow.LoadPicture(Path.Combine(skinDir, "broken.png")) is null && MainWindow.LoadPicture(Path.Combine(skinDir, "photo1.png")) is { PixelWidth: 900 });
        board.ApplySettings(new BoardSettings { Mode = DisplayMode.FixedMonth });

        // --- content lock
        board.SetContentHidden(true);
        board.SaveSnapshot(Path.Combine(dir, "m9-locked.png"));
        board.SetContentHidden(false);
        Check("content lock render", File.Exists(Path.Combine(dir, "m9-locked.png")) && !board.ContentHidden);

        // --- print page
        var page = PrintableMonth.Gather(new DateOnly(today.Year, today.Month, 1), DayOfWeek.Sunday, items, events, d => days.Holidays.IsDayOff(d), days);
        RenderToPng(PrintableMonth.Build(page, 1050, 740), Path.Combine(dir, "m9-print.png"), 1050, 740, System.Windows.Media.Colors.White);
        Check("print page rendered", File.Exists(Path.Combine(dir, "m9-print.png")));

        // --- Excel
        string xlsx = Path.Combine(dir, "m9-export.xlsx");
        ExchangeFiles.WriteFile(xlsx, ExchangeFormat.Xlsx, exchange.Collect(), DateTimeOffset.Now, d => days.Holidays.IsDayOff(d),
            new XlsxOptions(null, null, DayOfWeek.Sunday, d => days.Get(d).HolidayName));
        Check("xlsx written", new FileInfo(xlsx).Length > 2000, new FileInfo(xlsx).Length + " bytes");
    }

    /// <summary>The memo panel: the notes, the tooltip and an unfolded memo as PNGs, and unfolding / folding through the real click handler.</summary>
    private static void NotePanelChecks(MainWindow board, NoteRepository notes, string dir, Action<string, bool, string> check)
    {
        List<Note> samples =
        [
            new("p1", "여행 준비", "제주 ==항공권==은 **금요일**까지 예매\n- [ ] 숙소 예약\n- [x] 렌터카 예약\n- [ ] **비상약**과 ==충전기== 챙기기\n\n공항에는 두 시간 전에 도착", "#74C0FC", 0, 1, 1),
            new("p2", "", "- [ ] ==우유== 2개\n- [x] 달걀", "#FFE066", 0, 1, 1),
            new("p3", "제목이 길어서 두 줄을 넘어가는 메모는 줄임표로 보인다", "내용", null, 0, 1, 1),
            .. MainWindow.Palette.Where(c => c.Hex is not null).Select((c, i) => new Note($"c{i}", c.Name + " 메모", c.Name, c.Hex, 0, 1, 1)),
            new("long", "긴 메모", string.Join('\n', Enumerable.Range(1, 60).Select(i => $"{i}번째 줄")), "#B197FC", 0, 1, 1),
        ];
        int pinned = samples.Count;
        samples = [.. samples.Select(n => n with { Pinned = true }).Append(new("off", "핀 없는 메모", "보이면 안 됨", null, 0, 1, 1)).Where(NotePanel.Shows)];
        check("memo panel leaves out a memo without a pin", samples.Count == pinned && samples.All(n => n.Id != "off"), $"{samples.Count}/{pinned}");
        var wall = System.Windows.Media.Color.FromRgb(0x3A, 0x5F, 0x7A);
        var panel = new NotePanelView();
        panel.SetNotes(samples, new BoardSettings());
        RenderToPng(panel.TipContent(samples[0]), Path.Combine(dir, "notes-panel-tip.png"), 0, 0, Colors.White);
        RenderToPng(panel.Unfolded(samples[0]), Path.Combine(dir, "notes-panel-open.png"), 0, 0, wall);
        RenderToPng(panel.Unfolded(samples[^1]), Path.Combine(dir, "notes-panel-open-long.png"), 0, 0, wall);

        // the calendar window with the panel's column in it, over a bright-to-dark wallpaper
        var paper = new LinearGradientBrush(System.Windows.Media.Color.FromRgb(0xF2, 0xE6, 0xD0), System.Windows.Media.Color.FromRgb(0x1E, 0x4E, 0x6E), 25);
        var plain = new BoardSettings { ShowLunar = false };
        var light = plain with { BackgroundColor = "#F7F7F5", TextColor = "#22262B", OffDayColor = "#C62828" };
        (double w0, double h0) = (board.Width, board.Height);
        (board.Width, board.Height) = (1120, 700);        // the window's real size: it lays its content out itself
        void Shot(string name, BoardSettings s, int count = 10, bool right = false, double scale = 1)
        {
            board.ApplySettings(s);
            board.DevNotes(samples.Concat(samples).Take(count).ToList(), right);
            board.SaveSnapshot(Path.Combine(dir, $"panel-{name}.png"), 1120, 700, scale, paper);
        }
        Shot("dark", plain);
        Shot("many", plain, count: 20);
        check("memo panel scrolls when the memos do not fit", board.Notes.Scroller.ScrollableHeight > 0, "");
        check("memo panel notes are twice the 102 they were", board.Notes.DevNoteWidth == 204, $"{board.Notes.DevNoteWidth}");
        double one = NotePanel.NoteHeight(NotePanel.TitleSize(15), 1), two = NotePanel.NoteHeight(NotePanel.TitleSize(15), 2);
        check("memo panel notes are as high as their titles need", board.Notes.DevHeights.Take(4).SequenceEqual([one, one, two, one]), string.Join(",", board.Notes.DevHeights.Take(4)));
        Shot("dark-125", plain, scale: 1.25);
        Shot("dark-150", plain, scale: 1.5);
        Shot("few", plain, count: 2);
        Shot("right", plain, right: true);
        Shot("light", light);
        Shot("clear", plain with { BackgroundOpacity = 0.2 });
        Shot("no-shadow", plain with { Shadow = false, BackgroundOpacity = 1 });
        string photos = Path.Combine(dir, "panel-photo");
        Directory.CreateDirectory(photos);
        MakePicture(Path.Combine(photos, "photo.png"), 900, 600, 0);
        Shot("photo", plain with { SkinFolder = photos, BackgroundOpacity = 0.8 });
        Shot("photo-150", plain with { SkinFolder = photos, BackgroundOpacity = 0.8 }, scale: 1.5);
        var photo = plain with { SkinFolder = photos, BackgroundOpacity = 0.8 };
        foreach (var (name, s) in new[] { ("dark", plain), ("light", light), ("photo", photo) })
            foreach (int pct in new[] { 0, 30, 50, 70, 100 })
                Shot($"{name}-note{pct}", s with { NoteOpacity = 1 - pct / 100.0 });
        Shot("font10", plain with { FontSize = 10 });
        Shot("font24", plain with { FontSize = 24 });
        Shot("font30-150", plain with { FontSize = 30 }, scale: 1.5);
        board.DevNotes([]);
        Shot("none", plain, count: 0);
        (board.Width, board.Height) = (w0, h0);
        board.ApplySettings(new BoardSettings { Mode = DisplayMode.FixedMonth });

        var seen = new List<string?>();
        void Step(Action act) { act(); seen.Add(panel.OpenNoteId); }
        Step(() => panel.DevClick(0));                                                                  // unfold
        Step(() => panel.DevClick(1));                                                                  // another one replaces it
        Step(() => panel.SetNotes([samples[1] with { Content = "바뀜" }, samples[0]], new BoardSettings()));   // changed while unfolded: stays
        Step(() => panel.DevClick(0));                                                                  // same one again: fold
        Step(() => panel.DevClick(1));
        Step(() => panel.SetNotes([samples[1]], new BoardSettings()));                                  // deleted while unfolded: folds
        check("memo panel unfolds and folds", seen.SequenceEqual(["p1", "p2", "p2", null, "p1", null]), string.Join(",", seen.Select(s => s ?? "-")));
        panel.SetNotes(samples, new BoardSettings());
        var asked = new List<string>();
        panel.OpenRequested += asked.Add;
        panel.DevClick(0); panel.DevClick(0); panel.DevClick(1); panel.DevClick(0, soon: true);      // clicks apart from each other, and quick ones on two memos
        check("memo panel: single clicks open no window", asked.Count == 0 && panel.OpenNoteId == "p1", panel.OpenNoteId ?? "-");
        panel.DevClick(1); panel.DevClickUnfolded();                                                  // the second click is on the unfolded memo
        panel.DevClick(0); panel.DevClick(0, soon: true);                                             // or still on the note
        check("memo panel: a double-click asks for the memo and folds it", asked.SequenceEqual(["p2", "p1"]) && panel.OpenNoteId is null, string.Join(",", asked));
        panel.SetNotes([], new BoardSettings());
        check("memo panel is empty without memos (hidden, also while locked)", !panel.HasNotes, "");
        var shown = notes.List().Where(NotePanel.Shows).Select(n => n.Title).ToList();
        check("memo panel shows the pinned stored memo only", shown.SequenceEqual(["장보기"]), string.Join(",", shown));
    }

    /// <summary>Overfull day cells: what is left out is counted right for every window size, font, order and filter, and the full list has it all.</summary>
    private static void CellChecks(MainWindow board, ItemRepository items, EventSeriesService series, EventRepository events, KoreanDays days, TagRepository? tags, DateOnly today, string dir, StringBuilder report)
    {
        void Check(string name, bool ok, string detail = "") => report.AppendLine($"{(ok ? "PASS" : "FAIL")}: {name}{(detail.Length > 0 ? " -> " + detail : "")}");
        string key = today.ToString("yyyy-MM-dd");
        items.ReplaceDay(key, [.. Enumerable.Range(1, 14).Select(i => $"할 일 {i}")]);
        foreach (var i in items.GetByDay(key).Where((_, n) => n % 3 == 0)) items.SetDone(i.Id, true);
        var stored = items.GetByDay(key).Select(i => i.Id).ToList();
        int total = stored.Count + EventOccurrences.Expand(events.GetAllActive(), events.GetExceptions(), today, today, days.Holidays.IsDayOff).Count();
        var plain = new BoardSettings { Mode = DisplayMode.FixedMonth };
        (double w0, double h0) = (board.Width, board.Height);
        board.GoToday();

        var bad = new List<string>();
        int most = 0, least = int.MaxValue;
        foreach (var (w, h) in new[] { (1650, 1022), (1428, 1022), (1100, 681), (640, 480), (512, 384) })
            foreach (double f in new[] { 10.0, 15, 24 })
            {
                (board.Width, board.Height) = (w, h);
                board.ApplySettings(plain with { FontSize = f });
                board.UpdateLayout();
                var cells = board.DevCells();
                bad.AddRange(cells.Where(c => !c.Value.Whole).Select(c => $"{w}x{h} f{f} {c.Key:M/d}"));
                if (cells[today].Lines != total) bad.Add($"{w}x{h} f{f}: {cells[today].Lines} lines of {total}");
                (most, least) = (Math.Max(most, cells[today].Hidden), Math.Min(least, cells[today].Hidden));
            }
        Check("cells show whole lines and count the rest", bad.Count == 0 && least < most && most == total, bad.Count == 0 ? $"left out {least}-{most} of {total}" : string.Join(", ", bad.Take(5)));

        (board.Width, board.Height) = (1100, 681);
        board.ApplySettings(plain);
        board.UpdateLayout();
        var before = board.DevCells()[today];
        board.ShowDayList(today);
        board.UpdateLayout();
        var list = board.DevDayList() ?? [];
        board.SaveSnapshot(Path.Combine(dir, "cell-list.png"), 1100, 681);
        Check("the day's list has every line", before.Hidden > 0 && list.Count == total && before.Texts.All(t => list.Any(l => l.TrimStart('↳', ' ') == t.Replace("이어짐", ""))), $"{list.Count}/{total}");
        var doneFlags = list.Where(t => t.Contains("할 일")).Select(t => items.GetByDay(key).OrderByDescending(i => i.Content.Length).First(i => t.Contains(i.Content)).Done).ToList();
        Check("done lines come last, the stored order stays", doneFlags.SequenceEqual(doneFlags.Order()) && items.GetByDay(key).Select(i => i.Id).SequenceEqual(stored));

        var ask = board.EnsureUnlocked;
        board.EnsureUnlocked = () => false;
        board.SetContentHidden(true);
        bool closed = board.DevDayList() is null;
        board.ShowDayList(today);
        board.UpdateLayout();
        Check("locking closes the list and keeps it closed", closed && board.DevDayList() is null && board.DevCells().Values.All(c => c.Lines == 0 && c.Hidden == 0));
        board.SetContentHidden(false);
        board.EnsureUnlocked = ask;

        if (tags is not null)
        {
            var tag = tags.GetOrCreate("넘침점검");
            tags.SetEntityTags(EntityNames.Item, stored[1], [tag.Id]);
            board.SetTopicFilter(tag.Id);
            board.UpdateLayout();
            var only = board.DevCells()[today];
            board.SetTopicFilter(tag.Id, dimMode: true);
            board.UpdateLayout();
            Check("the topic filter counts too", only is { Lines: 1, Hidden: 0 } && board.DevCells()[today].Lines == total, $"{only.Lines}, {board.DevCells()[today].Lines}");
            board.SetTopicFilter(null);
        }

        // weekly modes: 2 rows x 7 columns (14 days), exact date range and every shown line whole
        foreach (var weekMode in new[] { plain with { Mode = DisplayMode.FixedWeek }, plain with { Mode = DisplayMode.FloatingWeek } })
        {
            var expectedStart = weekMode.Mode == DisplayMode.FixedWeek ? BoardLayout.StartOfWeek(today, weekMode.FirstDayOfWeek) : today;
            bool ok = true;
            foreach (var (w, h) in new[] { (640, 480), (1650, 1022) })
                foreach (var look in new[] { weekMode, weekMode with { ShowWeekNumbers = true }, weekMode with { FontSize = 24 }, weekMode with { CellGap = 8 } })
                {
                    (board.Width, board.Height) = (w, h);
                    board.ApplySettings(look);
                    board.UpdateLayout();
                    var weekCells = board.DevCells();
                    ok &= weekCells.Count == 14 && weekCells.Keys.Min() == expectedStart && weekCells.Keys.Max() == expectedStart.AddDays(13) && weekCells.Values.All(c => c.Whole);
                }
            Check($"{weekMode.Mode} shows 14 days from {expectedStart:yyyy-MM-dd} with whole lines", ok);
        }

        // a snapshot of a smaller window after a larger one, with the day's list closed in between, is not shrunk
        (board.Width, board.Height) = (640, 480);
        board.ApplySettings(plain);
        string first = Path.Combine(dir, "shot-first.png"), again = Path.Combine(dir, "shot-again.png");
        board.SaveSnapshot(first);
        board.SaveSnapshot(Path.Combine(dir, "shot-large.png"), 1100, 681);
        board.ShowDayList(today);
        board.SaveSnapshot(Path.Combine(dir, "shot-large.png"), 1100, 681);
        board.CloseDayList();
        board.SaveSnapshot(again);
        Check("a snapshot keeps its scale after a larger one", File.ReadAllBytes(first).SequenceEqual(File.ReadAllBytes(again)));

        // events of several days: one bar a week, over all their days
        items.ReplaceDay(key, ["할 일"]);
        var trip = series.Create(new EventDraft("막대 긴 일정", "", today.AddDays(-1), null, today.AddDays(8), null, RecurrenceRule.None, null, []));
        var other = series.Create(new EventDraft("막대 겹친 일정", "", today, new TimeOnly(9, 0), today.AddDays(1), new TimeOnly(18, 0), RecurrenceRule.None, null, []));
        (board.Width, board.Height) = (1650, 1022);
        board.ApplySettings(plain);
        board.UpdateLayout();
        List<(DateOnly From, DateOnly To, string Text, double Opacity)> Bars(string title) => [.. board.DevBars().Where(b => b.Text.Contains(title))];
        var shownDays = board.DevCells();
        var covered = Bars("긴 일정").SelectMany(b => Enumerable.Range(0, b.To.DayNumber - b.From.DayNumber + 1).Select(b.From.AddDays)).ToList();
        var expected = Enumerable.Range(-1, 10).Select(today.AddDays).Where(shownDays.ContainsKey).ToList();
        board.SaveSnapshot(Path.Combine(dir, "bars.png"), 1650, 1022);
        Check("a bar covers each of its days once", covered.SequenceEqual(expected) && Bars("겹친").Count > 0 && shownDays.Values.All(c => c.Whole), $"{Bars("긴 일정").Count} parts, {covered.Count} days");
        board.ShowDayList(today);
        board.UpdateLayout();
        Check("the day's list has the bars as lines", board.DevDayList() is { } l && l.Count(t => t.Contains("막대")) == 2 && l.Count == shownDays[today].Lines);
        board.CloseDayList();
        if (tags is not null)
        {
            var tag = tags.GetOrCreate("막대점검");
            tags.SetEntityTags(EntityNames.Event, trip.Id, [tag.Id]);
            board.SetTopicFilter(tag.Id);
            board.UpdateLayout();
            bool only = Bars("긴 일정").Count > 0 && Bars("겹친").Count == 0;
            board.SetTopicFilter(tag.Id, dimMode: true);
            board.UpdateLayout();
            Check("the topic filter hides or dims the other bars", only && Bars("겹친").All(b => b.Opacity == 0.25) && Bars("겹친").Count > 0 && Bars("긴 일정").Any(b => b.Opacity == 1));
            board.SetTopicFilter(null);
        }
        board.EnsureUnlocked = () => false;
        board.SetContentHidden(true);
        board.UpdateLayout();
        Check("locking takes the bars away", board.DevBars().Count == 0);
        board.SetContentHidden(false);
        board.EnsureUnlocked = ask;

        // the keyboard and what a screen reader is told
        using (var source = new System.Windows.Interop.HwndSource(0, 0, 0, 0, 0, "", IntPtr.Zero))
        {
            string? name = board.DevCellName(today);
            board.DevKey(System.Windows.Input.Key.Right, source);
            var start = board.FocusedDay;
            var visited = new List<DateOnly?>();
            foreach (var k in new[] { System.Windows.Input.Key.Right, System.Windows.Input.Key.Down, System.Windows.Input.Key.Down, System.Windows.Input.Key.Down, System.Windows.Input.Key.Down, System.Windows.Input.Key.Down, System.Windows.Input.Key.Up, System.Windows.Input.Key.Left, System.Windows.Input.Key.PageUp })
            {
                board.DevKey(k, source);
                visited.Add(board.FocusedDay);
            }
            DateOnly[] want = [today.AddDays(1), .. Enumerable.Range(1, 5).Select(i => today.AddDays(1 + 7 * i)), today.AddDays(29), today.AddDays(28), today.AddDays(28).AddMonths(-1)];
            Check("arrows and Page Up go from day to day, over the end of the month", start == today && visited.SequenceEqual(want.Cast<DateOnly?>()), $"{start:M/d} {string.Join(" ", visited.Select(v => $"{v:M/d}"))}");
            // the board really is the active window here: when someone uses the PC meanwhile it closes the list and gives up the focus, as it should, so try again
            bool left = true, listed = false, writing = false, returned = false;
            void Left(object? s, EventArgs e) => left = true;
            board.Deactivated += Left;
            for (int i = 0; i < 5 && left; i++)
            {
                left = false;
                board.GoToday();
                board.FocusDay(today);
                board.DevKey(System.Windows.Input.Key.Space, source);
                listed = board.DevDayList() is not null;
                board.CloseDayList();
                board.DevKey(System.Windows.Input.Key.Enter, source);
                writing = board.DevEditing == today;
                board.CommitEditor();
                returned = board.FocusedDay == today;
            }
            board.Deactivated -= Left;
            Check("Space lists the day, Enter writes on it, the focus comes back", listed && writing && returned, $"{listed} {writing} {returned}{(left ? ", the board kept losing the focus" : "")}");
            Check("a day has a name for screen readers", name is not null && name.Contains("오늘") && name.Contains("일정 ") && name.Contains("할 일 1개"), name ?? "(none)");
        }
        // visual dimming: completed entries and past-day events soften while overdue open to-dos and upcoming events stay crisp
        var pastDay = today.AddDays(-2);
        var pastKey = pastDay.ToString("yyyy-MM-dd");
        var futureDay = today.AddDays(2);
        var prevPastItems = items.GetByDay(pastKey).Select(i => i.Content).ToList();
        items.ReplaceDay(pastKey, ["미처리 할 일", "끝낸 할 일"]);
        var pastDayItems = items.GetByDay(pastKey);
        items.SetDone(pastDayItems[1].Id, true);
        var pastJournal = items.AddJournal(pastKey, "지난 기록", null, null, null);
        var pastEv = series.Create(new EventDraft("과거 미팅", "", pastDay, new TimeOnly(14, 0), null, new TimeOnly(15, 0), RecurrenceRule.None, "#74C0FC", []));
        var pastDoneEv = series.Create(new EventDraft("과거 완료 일정", "", pastDay, null, null, null, RecurrenceRule.None, "#69DB7C", []));
        events.SetDone(pastDoneEv.Id, true);
        var pastBarEv = series.Create(new EventDraft("지난 출장", "", today.AddDays(-6), null, today.AddDays(-4), null, RecurrenceRule.None, "#FFA94D", []));
        var todayDoneEv = series.Create(new EventDraft("오늘 완료 일정", "", today, new TimeOnly(11, 0), null, null, RecurrenceRule.None, "#B197FC", []));
        events.SetDone(todayDoneEv.Id, true);
        var upcomingEv = series.Create(new EventDraft("다가오는 발표", "", futureDay, new TimeOnly(15, 0), null, null, RecurrenceRule.None, "#FF6B6B", []));

        var toneSettings = new BoardSettings { Mode = DisplayMode.FloatingMonth, PastWeeks = 1, MaxRows = 4 };
        (board.Width, board.Height) = (1100, 681);
        board.GoToday();
        board.ApplySettings(toneSettings);
        board.UpdateLayout();
        var tones = board.DevCellTones();
        double? LineOp(DateOnly d, string substr) => tones.TryGetValue(d, out var cell) ? cell.Lines.FirstOrDefault(l => l.Text.Contains(substr)).Opacity : null;
        var pastBarOp = Bars("지난 출장").FirstOrDefault().Opacity;
        var ongoingBarOp = Bars("긴 일정").FirstOrDefault().Opacity;
        bool darkToneOk = tones.TryGetValue(pastDay, out var pastCell)
            && pastCell.HeadOpacity == CellVisualTone.PastHeadOpacityDark
            && tones[today].HeadOpacity == 1.0
            && tones[futureDay].HeadOpacity == 1.0
            && LineOp(pastDay, "미처리 할 일") == 1.0
            && LineOp(pastDay, "끝낸 할 일") == CellVisualTone.DoneOpacityDark
            && LineOp(pastDay, "지난 기록") == CellVisualTone.PastJournalOpacityDark
            && LineOp(pastDay, "과거 미팅") == CellVisualTone.PastEventOpacityDark
            && LineOp(pastDay, "과거 완료 일정") == CellVisualTone.DoneOpacityDark
            && LineOp(today, "오늘 완료 일정") == CellVisualTone.DoneOpacityDark
            && LineOp(futureDay, "다가오는 발표") == 1.0
            && pastBarOp == CellVisualTone.PastEventOpacityDark
            && ongoingBarOp == 1.0;
        Check("done entries and past events are dimmed while open overdue to-dos and upcoming events stay crisp (dark)", darkToneOk,
            $"head={tones.GetValueOrDefault(pastDay).HeadOpacity:0.##} open={LineOp(pastDay, "미처리 할 일"):0.##} done={LineOp(pastDay, "끝낸 할 일"):0.##} pastEv={LineOp(pastDay, "과거 미팅"):0.##} pastBar={pastBarOp:0.##} todayDone={LineOp(today, "오늘 완료 일정"):0.##} upcoming={LineOp(futureDay, "다가오는 발표"):0.##}");
        board.SaveSnapshot(Path.Combine(dir, "tone-dark.png"), 1100, 681);

        board.ApplySettings(toneSettings with { BackgroundColor = "#F7F7F5", TextColor = "#22262B", BackgroundOpacity = 0.85 });
        board.UpdateLayout();
        var lightTones = board.DevCellTones();
        double? LightOp(DateOnly d, string substr) => lightTones.TryGetValue(d, out var cell) ? cell.Lines.FirstOrDefault(l => l.Text.Contains(substr)).Opacity : null;
        bool lightToneOk = lightTones[pastDay].HeadOpacity == CellVisualTone.PastHeadOpacityLight
            && LightOp(pastDay, "미처리 할 일") == 1.0
            && LightOp(pastDay, "끝낸 할 일") == CellVisualTone.DoneOpacityLight
            && LightOp(pastDay, "과거 미팅") == CellVisualTone.PastEventOpacityLight
            && LightOp(futureDay, "다가오는 발표") == 1.0;
        Check("done and past dimming adjusts cleanly on light board", lightToneOk);
        board.SaveSnapshot(Path.Combine(dir, "tone-light.png"), 1100, 681);

        items.SoftDelete(pastJournal.Id);
        items.ReplaceDay(pastKey, prevPastItems);
        foreach (var e in new[] { pastEv, pastDoneEv, pastBarEv, todayDoneEv, upcomingEv, trip, other }) events.SoftDelete(e.Id);
        board.ApplySettings(plain);
        board.Refresh();
        (board.Width, board.Height) = (w0, h0);
    }

    private static void MakePicture(string path, int w, int h, int variant)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var colors = variant switch
            {
                0 => (System.Windows.Media.Color.FromRgb(0x1E, 0x3C, 0x72), System.Windows.Media.Color.FromRgb(0x2A, 0x9D, 0x8F)),
                1 => (System.Windows.Media.Color.FromRgb(0x6A, 0x1B, 0x4D), System.Windows.Media.Color.FromRgb(0xF4, 0xA2, 0x61)),
                _ => (System.Windows.Media.Color.FromRgb(0x26, 0x4D, 0x2E), System.Windows.Media.Color.FromRgb(0xE9, 0xC4, 0x6A)),
            };
            dc.DrawRectangle(new LinearGradientBrush(colors.Item1, colors.Item2, 35), null, new Rect(0, 0, w, h));
            for (int i = 0; i < 12; i++)
                dc.DrawEllipse(new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, 255, 255, 255)), null, new Point(w * (i + 1) / 13.0, h * (0.2 + 0.6 * ((i * 7) % 5) / 5.0)), 40 + i * 6, 40 + i * 6);
            dc.DrawText(new FormattedText($"photo {variant + 1}", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 64, Brushes.White, 1.0), new Point(30, 20));
        }
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(dv);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    private static EventDraft Draft(string title, DateOnly date, TimeOnly start, TimeOnly? end, RecurrenceRule rule, params ReminderSpec[] r) =>
        new(title, "", date, start, null, end, rule, null, r);

    // ---- event editor driven through its real controls ---------------------------------------

    private static void EventEditorSelfTests(EventSeriesService series, EventRepository events, ReminderRepository reminders,
                                             CountdownRepository countdowns, SettingsStore settings, DateOnly today, string dir, StringBuilder report,
                                             TagRepository? tags = null)
    {
        var d1 = today.AddDays(1);

        // 1. a new weekly event typed into the form
        var w = new EventEditorWindow(series, null, d1, countdowns, settings);
        RenderWindow(w, Path.Combine(dir, "m5-editor-new.png"), keepOpen: true);
        w.TitleBox.Text = "UI 자체점검 스터디";
        w.StartTime.Text = "14:00"; w.EndTime.Text = "15:30";
        w.RepeatBox.SelectedIndex = 2;                                   // 매주
        w.IntervalBox.Text = "2";
        foreach (var b in w.WeekdayBoxes) b.IsChecked = false;
        w.WeekdayBoxes[(int)DayOfWeek.Monday].IsChecked = true;
        w.WeekdayBoxes[(int)DayOfWeek.Wednesday].IsChecked = true;
        w.EndKindBox.SelectedIndex = 1; w.CountBox.Text = "6";            // 6회
        w.ReminderBox.SelectedIndex = 5;                                  // 30분 전
        w.DevSetColor("#2F54EB");
        w.DevSetDday(true, CountdownType.Exam, showCard: true, showBottom: false);
        RenderWindow(w, Path.Combine(dir, "m5-editor-options.png"), keepOpen: true);
        // Also capture a clean D-Day + Done preview (without Repeat/Reminder scrolling D-Day down)
        var wDday = new EventEditorWindow(series, null, d1, countdowns, settings);
        wDday.TitleBox.Text = "자격증 시험";
        wDday.DevToggleDone(true);
        wDday.DevSetColor("#E53935");
        wDday.DevSetDday(true, CountdownType.Exam, showCard: true, showBottom: true);
        RenderWindow(wDday, Path.Combine(dir, "m5-editor-dday.png"), keepOpen: false);
        bool saved = w.Save();
        var e1 = events.GetAllActive().FirstOrDefault(e => e.Title == "UI 자체점검 스터디");
        var r1 = e1 is null ? [] : reminders.GetByOwner(ReminderOwner.Event, e1.Id);
        var cd1 = e1?.CountdownId is { } cid ? countdowns.List().FirstOrDefault(c => c.Id == cid) : null;
        bool ok1 = saved && e1 is not null && e1.RRule == "FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE;COUNT=6"
                   && e1.Start == $"{d1:yyyy-MM-dd}T14:00" && e1.End == $"{d1:yyyy-MM-dd}T15:30"
                   && e1.Color == "#2F54EB" && cd1 is { Type: CountdownType.Exam }
                   && r1.Count == 1 && r1[0].OffsetMinutes == 30;
        if (cd1 is not null) countdowns.Delete(cd1.Id);                  // keep later countdown-count assertions clean
        report.AppendLine($"{(ok1 ? "PASS" : "FAIL")}: new weekly event -> {e1?.RRule} {e1?.Start}-{e1?.End} color={e1?.Color} dday={cd1?.Type} reminders={string.Join(",", r1.Select(r => r.OffsetMinutes))}");

        // 2. all-day, monthly by weekday, reminder the day before at 08:30
        w = new EventEditorWindow(series, null, today);
        w.TitleBox.Text = "UI 자체점검 월례회";
        w.AllDayBox.IsChecked = true;
        w.RepeatBox.SelectedIndex = 3;                                   // 매월
        w.MonthlyModeBox.SelectedIndex = 1;                              // N번째 요일
        w.ReminderBox.SelectedIndex = 8;                                 // 1일 전
        w.ReminderClock.Text = "08:30";
        bool saved2 = w.Save();
        var e2 = events.GetAllActive().FirstOrDefault(e => e.Title == "UI 자체점검 월례회");
        var r2 = e2 is null ? [] : reminders.GetByOwner(ReminderOwner.Event, e2.Id);
        bool ok2 = saved2 && e2 is not null && e2.AllDay && e2.Start == $"{today:yyyy-MM-dd}"
                   && e2.RRule is { } rr && rr.StartsWith("FREQ=MONTHLY;BYDAY=") && rr.EndsWith(RecurrenceExpanderDow(today))
                   && r2.Count == 1 && r2[0].OffsetMinutes == 1440 && r2[0].CustomTime == "08:30";
        report.AppendLine($"{(ok2 ? "PASS" : "FAIL")}: all-day monthly event -> {e2?.RRule} reminders={string.Join(",", r2.Select(r => $"{r.OffsetMinutes}@{r.CustomTime}"))}");

        // 3. bad input is refused with a message and nothing is stored
        int count = events.GetAllActive().Count;
        w = new EventEditorWindow(series, null, today);
        w.TitleBox.Text = "";
        bool refusedTitle = !w.Save() && w.ErrorText.Text.Length > 0;
        w.TitleBox.Text = "시간 오류"; w.StartTime.Text = "25:99";
        bool refusedTime = !w.Save() && w.ErrorText.Text.Contains("HH:mm");
        w.StartTime.Text = "10:00"; w.EndTime.Text = "09:00";
        bool refusedOrder = !w.Save() && w.ErrorText.Text.Contains("종료");
        w.EndTime.Text = ""; w.RepeatBox.SelectedIndex = 1; w.IntervalBox.Text = "0";
        bool refusedInterval = !w.Save() && w.ErrorText.Text.Contains("간격");
        bool nothing = events.GetAllActive().Count == count;
        report.AppendLine($"{(refusedTitle && refusedTime && refusedOrder && refusedInterval && nothing ? "PASS" : "FAIL")}: invalid input refused (title={refusedTitle} time={refusedTime} order={refusedOrder} interval={refusedInterval} stored-nothing={nothing})");
        w.Close();

        // 4. editing a single (non-repeating) event keeps its id; the form shows what was stored
        var single = events.GetAllActive().First(e => e.Title == "프로젝트 마감");
        w = new EventEditorWindow(series, single.Id, DateOnly.Parse(single.Start));
        RenderWindow(w, Path.Combine(dir, "m5-editor-edit.png"), keepOpen: true);
        bool prefilled = w.TitleBox.Text == "프로젝트 마감" && w.AllDayBox.IsChecked == true && w.ReminderClock.Text == "09:00";
        w.TitleBox.Text = "프로젝트 마감(수정)";
        bool saved4 = w.Save();
        bool ok4 = prefilled && saved4 && events.Get(single.Id)!.Title == "프로젝트 마감(수정)";
        report.AppendLine($"{(ok4 ? "PASS" : "FAIL")}: edit single event (prefilled={prefilled}, saved={saved4})");

        // 5. a repeating event opened on a later occurrence shows that occurrence's date
        var weekly = events.GetAllActive().First(e => e.Title == "팀 회의");
        var third = DateOnly.Parse(weekly.Start[..10]).AddDays(14);
        w = new EventEditorWindow(series, weekly.Id, third);
        bool showsOccurrence = w.StartDate.SelectedDate == third.ToDateTime(TimeOnly.MinValue) && w.RepeatBox.SelectedIndex == 2;
        report.AppendLine($"{(showsOccurrence ? "PASS" : "FAIL")}: repeating event shows the occurrence date {third:yyyy-MM-dd}");
        w.Close();

        // 6. compact 6-button bar (with tag), single-row date/time with end date filled, and dynamic height for multi-line memo
        var demoTag = tags?.Create("Petit+", "#F59E0B", "💰");
        var memoDraft = new EventDraft(
            "AI 활용 우수사례 공모전 참석",
            "09minjin@korea.kr\n장소: 본관 3층 대강당\n준비물: 발표 자료 USB, 명찰\n일정:\n- 10:00 등록 및 입장\n- 10:30 개회식 및 기조강연\n- 13:00 우수사례 발표\n- 16:30 시상식 및 마무리",
            d1, new TimeOnly(10, 0), d1, new TimeOnly(17, 0),
            RecurrenceRule.None, null, [], false, null,
            demoTag is not null ? [demoTag.Id] : null);
        var memoEv = series.Create(memoDraft);
        var wShort = new EventEditorWindow(series, null, d1, countdowns, settings, tags: tags);
        RenderWindow(wShort, Path.Combine(dir, "m5-editor-short.png"), keepOpen: true);
        double shortHeight = wShort.ActualHeight;
        wShort.Close();
        var wMemo = new EventEditorWindow(series, memoEv.Id, d1, countdowns, settings, tags: tags);
        RenderWindow(wMemo, Path.Combine(dir, "m5-editor-memo.png"), keepOpen: true);
        double memoHeight = wMemo.ActualHeight;
        bool memoGrew = memoHeight > shortHeight + 40;
        report.AppendLine($"{(memoGrew ? "PASS" : "FAIL")}: multi-line memo expands editor window ({shortHeight:0}px -> {memoHeight:0}px)");
        wMemo.Close();
        series.DeleteAll(memoEv.Id);
        if (demoTag is not null) tags!.SoftDelete(demoTag.Id);

        // reminder pop-up card with sample messages
        var win = new ReminderWindow(new ReminderPresenter());
        var now = DateTime.Now;
        win.Add([
            new ReminderMessage("a", ReminderOwner.Event, "e", "팀 회의", today, new TimeOnly(10, 0), now, 10, null, false),
            new ReminderMessage("b", ReminderOwner.Event, "e", "프로젝트 마감", today.AddDays(1), null, now, 1440, null, true),
            new ReminderMessage("c", ReminderOwner.Item, "i", "점심 약속 12:00", today, null, now, 0, null, false),
        ]);
        RenderWindow(win, Path.Combine(dir, "m5-reminder-popup.png"), keepOpen: false);
    }

    /// <summary>What is shared with deskPet_Bugi: today's and tomorrow's events (repeats expanded) and to-dos; no titles when asked.</summary>
    private static void BugiScheduleSelfTests(ItemRepository items, EventRepository events, KoreanDays days, DateOnly today, string dir, StringBuilder report)
    {
        var occ = EventOccurrences.Expand(events.GetAllActive(), events.GetExceptions(), today, today.AddDays(1), days.Holidays.IsDayOff);
        var todos = items.GetRange(today.ToString("yyyy-MM-dd"), today.AddDays(1).ToString("yyyy-MM-dd")).Where(i => i.Kind == ItemKind.Todo).ToList();
        var noTags = new Dictionary<string, List<Tag>>();
        var now = DateTime.Now;
        string withTitles = BugiSchedule.BuildJson(new BugiSchedule.Input(today, now, occ, noTags, todos, noTags, [("시험", 3)], true, true));
        string noTitles = BugiSchedule.BuildJson(new BugiSchedule.Input(today, now, occ, noTags, todos, noTags, [("시험", 3)], false, false));
        using var a = System.Text.Json.JsonDocument.Parse(withTitles);
        using var b = System.Text.Json.JsonDocument.Parse(noTitles);
        var ea = a.RootElement.GetProperty("events").EnumerateArray().ToList();
        var eb = b.RootElement.GetProperty("events").EnumerateArray().ToList();
        int expected = occ.Sum(o => (o.CoversDay(today) ? 1 : 0) + (o.CoversDay(today.AddDays(1)) ? 1 : 0)) + todos.Count;
        bool dates = ea.All(e => e.GetProperty("date").GetString() == today.ToString("yyyy-MM-dd") || e.GetProperty("date").GetString() == today.AddDays(1).ToString("yyyy-MM-dd"));
        bool timed = ea.Where(e => e.TryGetProperty("start", out _)).All(e => e.GetProperty("start").GetString()!.Length == 5 && !e.GetProperty("allDay").GetBoolean());
        bool titled = ea.Any(e => e.GetProperty("title").GetString()!.Length > 0) || ea.Count == 0;
        bool hidden = eb.All(e => e.GetProperty("title").GetString() == "") && !b.RootElement.GetProperty("titles").GetBoolean()
            && b.RootElement.GetProperty("countdowns")[0].GetProperty("title").GetString() == "" && b.RootElement.GetProperty("countdowns")[0].GetProperty("days").GetInt32() == 3;
        bool noBody = !withTitles.Contains("\"body\"") && occ.Where(o => o.Event.Body.Length > 3).All(o => !withTitles.Contains(o.Event.Body));
        bool ok = ea.Count == expected && dates && timed && titled && hidden && noBody;
        File.WriteAllText(Path.Combine(dir, "bugi-schedule.json"), withTitles, new UTF8Encoding(false));   // deskPet_Bugi --selftest can PUT this (BUGI_SCHEDULE_SAMPLE)
        report.AppendLine($"{(ok ? "PASS" : "FAIL")}: Bugi schedule share (events={ea.Count}/{expected}, dates={dates}, timed={timed}, titles={titled}, withheld={hidden}, noBody={noBody})");
        bool title = BugiSchedule.Title("  첫 줄  \r\n둘째 줄") == "첫 줄" && BugiSchedule.Title(new string('가', 150)).Length == BugiSchedule.MaxTitle;
        report.AppendLine($"{(title ? "PASS" : "FAIL")}: Bugi schedule titles keep the first line, at most {BugiSchedule.MaxTitle} chars");
    }

    private static void DragMoveSelfTests(EventSeriesService series, EventRepository events, ItemRepository items, CountdownRepository countdowns, DateOnly today, StringBuilder report)
    {
        // 1. Timed event: date moves +4 days, start/end clock times stay intact
        var timed = series.Create(Draft("드래그 시간 일정", today, new TimeOnly(14, 30), new TimeOnly(16, 0), RecurrenceRule.None));
        var timedOcc = new EventOccurrence(timed, today, today, new TimeOnly(14, 30), new TimeOnly(16, 0));
        var r1 = CalendarMoveHelper.MoveEvent(series, timedOcc, +4, () => SeriesScope.Cancel);
        var timedAfter = series.Load(timed.Id);
        bool okTimed = r1.Changed && timedAfter is not null
            && timedAfter.StartDate == today.AddDays(4)
            && timedAfter.EndDate == today.AddDays(4)
            && timedAfter.StartTime == new TimeOnly(14, 30)
            && timedAfter.EndTime == new TimeOnly(16, 0);
        report.AppendLine($"{(okTimed ? "PASS" : "FAIL")}: drag move timed event keeps time ({timedAfter?.StartDate} {timedAfter?.StartTime}-{timedAfter?.EndTime})");

        // 2. Multi-day all-day event: preserves 3-day span
        var multi = series.Create(new EventDraft("드래그 다일 일정", "", today, null, today.AddDays(2), null, RecurrenceRule.None, "#FFA94D", []));
        var multiOcc = new EventOccurrence(multi, today, today.AddDays(2), null, null);
        var r2 = CalendarMoveHelper.MoveEvent(series, multiOcc, +5, () => SeriesScope.Cancel);
        var multiAfter = series.Load(multi.Id);
        bool okMulti = r2.Changed && multiAfter is not null
            && multiAfter.StartDate == today.AddDays(5)
            && multiAfter.EndDate == today.AddDays(7)
            && multiAfter.AllDay;
        report.AppendLine($"{(okMulti ? "PASS" : "FAIL")}: drag move multi-day event keeps span ({multiAfter?.StartDate}..{multiAfter?.EndDate})");

        // 3. Repeating weekly event with explicit BYDAY mask: This / All / Future scopes
        int startDowBit = 1 << (int)today.DayOfWeek;
        var weeklyRule = new RecurrenceRule { Kind = RepeatKind.Weekly, WeekdaysMask = startDowBit, Until = today.AddDays(21) };
        var rep = series.Create(Draft("드래그 반복 일정", today, new TimeOnly(9, 0), new TimeOnly(10, 0), weeklyRule));
        var secondOcc = new EventOccurrence(rep, today.AddDays(7), today.AddDays(7), new TimeOnly(9, 0), new TimeOnly(10, 0));
        var rThis = CalendarMoveHelper.MoveEvent(series, secondOcc, +2, () => SeriesScope.This);
        var occAfterThis = EventOccurrences.Expand(events.GetAllActive(), events.GetExceptions(), today, today.AddDays(28))
            .Where(o => o.Event.Title == "드래그 반복 일정").Select(o => o.Date).ToList();
        bool okThis = rThis.Changed
            && !occAfterThis.Contains(today.AddDays(7))
            && occAfterThis.Contains(today.AddDays(9))
            && occAfterThis.Contains(today.AddDays(14));
        report.AppendLine($"{(okThis ? "PASS" : "FAIL")}: drag move repeating event (This) detaches occurrence");

        // Shift All by +1 day: start, BYDAY mask, and Until all shift +1
        var repFresh = events.Get(rep.Id)!;
        var firstOcc = new EventOccurrence(repFresh, today, today, new TimeOnly(9, 0), new TimeOnly(10, 0));
        var rAll = CalendarMoveHelper.MoveEvent(series, firstOcc, +1, () => SeriesScope.All);
        var repAllAfter = series.Load(rep.Id);
        int expectedDowBit = 1 << (int)today.AddDays(1).DayOfWeek;
        bool okAll = rAll.Changed && repAllAfter is not null
            && repAllAfter.StartDate == today.AddDays(1)
            && repAllAfter.Rule.WeekdaysMask == expectedDowBit
            && repAllAfter.Rule.Until == today.AddDays(22);
        report.AppendLine($"{(okAll ? "PASS" : "FAIL")}: drag move repeating event (All) shifts start/BYDAY/until");

        // Shift Future past Until: validates and splits cleanly
        var repFresh2 = events.Get(rep.Id)!;
        var lastOccDate = today.AddDays(15);
        var futOcc = new EventOccurrence(repFresh2, lastOccDate, lastOccDate, new TimeOnly(9, 0), new TimeOnly(10, 0));
        var rFut = CalendarMoveHelper.MoveEvent(series, futOcc, +10, () => SeriesScope.Future);
        bool okFut = rFut.Changed && EventOccurrences.Expand(events.GetAllActive(), events.GetExceptions(), today, today.AddDays(40))
            .Any(o => o.Event.Title == "드래그 반복 일정" && o.Date == lastOccDate.AddDays(10));
        report.AppendLine($"{(okFut ? "PASS" : "FAIL")}: drag move repeating event (Future) past Until splits safely");

        // 4. Item move with linked D-day
        string fromDay = today.AddDays(1).ToString("yyyy-MM-dd");
        string toDay = today.AddDays(6).ToString("yyyy-MM-dd");
        var item = items.Add(fromDay, "드래그 할일");
        var cd = new Countdown(Guid.NewGuid().ToString("N"), item.Content, fromDay, CountdownType.Custom, false, false, false);
        countdowns.Upsert(cd);
        items.SetCountdown(item.Id, cd.Id);
        bool itemMoved = items.Move(item.Id, toDay);
        var itemAfter = items.Get(item.Id);
        var cdAfter = countdowns.List().FirstOrDefault(c => c.Id == cd.Id);
        bool okItem = itemMoved && itemAfter?.Day == toDay && cdAfter?.Date == toDay;
        report.AppendLine($"{(okItem ? "PASS" : "FAIL")}: drag move item updates day and linked D-day");

        // Clean up scratch drag test entities so snapshots stay clean
        series.DeleteAll(timed.Id);
        series.DeleteAll(multi.Id);
        foreach (var e in events.GetAllActive().Where(e => e.Title == "드래그 반복 일정")) series.DeleteAll(e.Id);
        items.SoftDelete(item.Id);
    }

    private static void TagDetailSelfTests(
        TagRepository tags, ItemRepository items, EventSeriesService series, EventRepository events,
        DateOnly today, string dir, StringBuilder report)
    {
        var tag = tags.GetOrCreate("DEV검증");
        string d0 = today.ToString("yyyy-MM-dd");

        var doneTodo = items.Add(d0, "완료된 할 일");
        items.SetDone(doneTodo.Id, true);
        tags.SetEntityTags(EntityNames.Item, doneTodo.Id, [tag.Id]);

        var openTodo = items.Add(d0, "진행중 할 일");
        tags.SetEntityTags(EntityNames.Item, openTodo.Id, [tag.Id]);

        var doneEv = series.Create(new EventDraft("완료된 일정", "", today, null, null, null, RecurrenceRule.None, null, [], Done: true, TagIds: [tag.Id]));
        var openEv = series.Create(new EventDraft("진행중 일정", "", today.AddDays(-1), null, null, null, RecurrenceRule.None, null, [], Done: false, TagIds: [tag.Id]));

        bool prevOff = TagDetailWindow.DevOffscreen;
        TagDetailWindow.DevOffscreen = true;
        try
        {
            TagDetailWindow.Show(tags, items, events, _ => { }, () => { }, tag.Id);
            var rowsBefore = TagDetailWindow.DevTimelineRows();
            bool okDoneEvent = rowsBefore.Any(r => r.Text == "완료된 일정" && r.KindMark == "📅 ✓" && r.Struck);
            bool okOpenEvent = rowsBefore.Any(r => r.Text == "진행중 일정" && r.KindMark == "📅" && !r.Struck);
            bool okDoneTodo = rowsBefore.Any(r => r.Text == "완료된 할 일" && r.KindMark == "✓" && r.Struck);
            bool okOpenTodo = rowsBefore.Any(r => r.Text == "진행중 할 일" && r.KindMark == "☐" && !r.Struck);
            report.AppendLine($"{(okDoneEvent && okOpenEvent && okDoneTodo && okOpenTodo ? "PASS" : "FAIL")}: tag detail renders completed event & todo marks/strikethrough");

            // Render snapshot showing both completed & open events/todos
            if (TagDetailWindow.DevOpenWindow is { } win)
            {
                win.UpdateLayout();
                var el = (FrameworkElement)win.Content;
                RenderToPng(el, Path.Combine(dir, "tag-detail.png"), Math.Max(700, el.ActualWidth), Math.Max(560, el.ActualHeight), ModernUi.BgBrush.Color);
            }

            // Toggle open event & open todo while window stays open, then verify live RefreshIfOpen()
            events.SetDone(openEv.Id, true);
            items.SetDone(openTodo.Id, true);
            TagDetailWindow.RefreshIfOpen();
            var rowsAfter = TagDetailWindow.DevTimelineRows();
            bool okLiveEvent = rowsAfter.Any(r => r.Text == "진행중 일정" && r.KindMark == "📅 ✓" && r.Struck);
            bool okLiveTodo = rowsAfter.Any(r => r.Text == "진행중 할 일" && r.KindMark == "✓" && r.Struck);
            bool okMd = TagDetailWindow.MarkdownPrefix(TagDetailWindow.TimelineKind.Event, true) == "- [x] 📅"
                     && TagDetailWindow.MarkdownPrefix(TagDetailWindow.TimelineKind.Event, false) == "- 📅"
                     && TagDetailWindow.MarkdownPrefix(TagDetailWindow.TimelineKind.Todo, true) == "- [x]"
                     && TagDetailWindow.MarkdownPrefix(TagDetailWindow.TimelineKind.Todo, false) == "- [ ]"
                     && TagDetailWindow.MarkdownPrefix(TagDetailWindow.TimelineKind.Journal, false) == "- 📝";
            report.AppendLine($"{(okLiveEvent && okLiveTodo && okMd ? "PASS" : "FAIL")}: tag detail live RefreshIfOpen and markdown prefixes");
        }
        finally
        {
            TagDetailWindow.DevOpenWindow?.Close();
            TagDetailWindow.DevOffscreen = prevOff;
            series.DeleteAll(doneEv.Id);
            series.DeleteAll(openEv.Id);
            items.SoftDelete(doneTodo.Id);
            items.SoftDelete(openTodo.Id);
            tags.SoftDelete(tag.Id);
        }
    }

    private static void DashboardSelfTests(
        DeskCalDb db, TagRepository tags, ItemRepository items, EventSeriesService series, EventRepository events,
        CountdownRepository countdowns, TimetableRepository timetable, SettingsStore settings, KoreanDays days,
        DateOnly today, string dir, StringBuilder report)
    {
        var devTag = tags.GetOrCreate("DEV");
        var readTag = tags.GetOrCreate("독서");
        tags.Update(devTag with { Color = "#FF9500", Goal = new TagGoal(TagGoalKind.Count, 4, TagGoalPeriod.Week) });
        tags.Update(readTag with { Color = "#34C759", Journal = new TagJournalConfig(Unit: "쪽", UseRating: true) });

        string d0 = today.ToString("yyyy-MM-dd");
        string d1 = today.AddDays(-1).ToString("yyyy-MM-dd");

        var t1 = items.Add(d0, "대시보드 UX 개선");
        items.SetDone(t1.Id, true);
        tags.SetEntityTags(EntityNames.Item, t1.Id, [devTag.Id]);

        var t2 = items.Add(d1, "테스트 커버리지 점검");
        tags.SetEntityTags(EntityNames.Item, t2.Id, [devTag.Id]);

        var j1 = items.AddJournal(d0, "설계 원칙 3장 완독", rating: 5, metricValue: 42);
        tags.SetEntityTags(EntityNames.Item, j1.Id, [readTag.Id]);

        var e1 = series.Create(new EventDraft("아키텍처 리뷰", "", today, new TimeOnly(10, 0), today, new TimeOnly(11, 30), RecurrenceRule.None, null, [], Done: true, TagIds: [devTag.Id]));
        var e2 = series.Create(new EventDraft("스프린트 회고", "", today, new TimeOnly(11, 0), today, new TimeOnly(12, 0), RecurrenceRule.None, null, [], Done: false, TagIds: [devTag.Id]));

        try
        {
            var clock = new SystemClock();
            var actRepo = new ActivityRepository(db, clock);
            var briefHost = new BriefingHost(
                () => today,
                (d, t) => new DeskCal.Ai.BriefingBuilder(events, items, countdowns, timetable, settings, days).Build(d, t),
                last => new DeskCal.Ai.WeeklyReviewBuilder(events, items, actRepo).Build(last),
                () => new DeskCal.Ai.AiSettings(),
                s => DeskCal.Ai.Llm.LlmClientFactory.Create(s),
                new DeskCal.Ai.BriefingBackoff(settings, clock),
                _ => { },
                Settings: settings,
                OpenDashboard: () => { });
            var briefWin = BriefingWindow.Build(briefHost, out _);
            RenderToPng((FrameworkElement)briefWin.Content, Path.Combine(dir, "briefing-window.png"), 620, 640, ModernUi.BgBrush.Color);

            var dashHost = new DashboardHost(
                Today: () => today,
                BuildPeriod: (range, cmp, tid) => new DeskCal.Ai.PeriodReportBuilder(events, items, tags, actRepo, countdowns, timetable, settings, days).Build(range, cmp, tid),
                Ai: () => new DeskCal.Ai.AiSettings(),
                ClientFactory: s => DeskCal.Ai.Llm.LlmClientFactory.Create(s),
                GoTo: _ => { },
                ListTags: () => tags.List(includeArchived: false),
                Settings: settings,
                Tags: tags,
                Items: items,
                Events: events,
                IsDayOff: d => days.Holidays.IsDayOff(d));

            var win = DashboardWindow.Build(dashHost, out var ctrl);
            RenderToPng((FrameworkElement)win.Content, Path.Combine(dir, "dashboard-overview.png"), 1020, 1260, ModernUi.BgBrush.Color);

            ctrl.SelectScope(devTag.Id, DashboardSubView.Timeline, true);
            var rows = ctrl.ReadTimelineRows();
            bool okDoneEv = rows.Any(r => r.Text.Contains("아키텍처 리뷰") && r.KindMark == "📅 ✓" && r.Struck);
            bool okOpenEv = rows.Any(r => r.Text.Contains("스프린트 회고") && r.KindMark == "📅" && !r.Struck);
            bool okDoneTodo = rows.Any(r => r.Text == "대시보드 UX 개선" && r.KindMark == "✓" && r.Struck);
            bool okOpenTodo = rows.Any(r => r.Text == "테스트 커버리지 점검" && r.KindMark == "☐" && !r.Struck);
            RenderToPng((FrameworkElement)win.Content, Path.Combine(dir, "dashboard-timeline.png"), 1020, 760, ModernUi.BgBrush.Color);

            events.SetDone(e2.Id, true);
            ctrl.Refresh();
            var rowsAfter = ctrl.ReadTimelineRows();
            bool okRefreshed = rowsAfter.Any(r => r.Text.Contains("스프린트 회고") && r.KindMark == "📅 ✓" && r.Struck);
            bool okSeparate = briefWin.Title == "오늘 브리핑" && win.Title == "대시보드";
            report.AppendLine($"{(okSeparate && okDoneEv && okOpenEv && okDoneTodo && okOpenTodo && okRefreshed ? "PASS" : "FAIL")}: separate briefing & dashboard windows, timeline, and live refresh");
        }
        finally
        {
            series.DeleteAll(e1.Id);
            series.DeleteAll(e2.Id);
            items.SoftDelete(t1.Id);
            items.SoftDelete(t2.Id);
            items.SoftDelete(j1.Id);
            tags.SoftDelete(devTag.Id);
            tags.SoftDelete(readTag.Id);
        }
    }

    private static string RecurrenceExpanderDow(DateOnly d) => new[] { "SU", "MO", "TU", "WE", "TH", "FR", "SA" }[(int)d.DayOfWeek];

    /// <summary>Show a window far off-screen, lay it out, and save what it draws.</summary>
    private static void RenderWindow(Window w, string path, bool keepOpen)
    {
        w.WindowStartupLocation = WindowStartupLocation.Manual;
        w.Left = -20000; w.Top = -20000; w.ShowActivated = false;
        w.Show();
        w.UpdateLayout();
        var el = (FrameworkElement)w.Content;
        int width = Math.Max(1, (int)Math.Ceiling(el.ActualWidth)), height = Math.Max(1, (int)Math.Ceiling(el.ActualHeight));

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x3A, 0x5F, 0x7A)), null, new Rect(0, 0, width, height));
            dc.DrawRectangle(w.Background is { } bg && bg != Brushes.Transparent ? bg : Brushes.Transparent, null, new Rect(0, 0, width, height));
            dc.DrawRectangle(new VisualBrush(el), null, new Rect(0, 0, width, height));
        }
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(dv);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using (var fs = File.Create(path)) enc.Save(fs);
        if (!keepOpen) w.Close();
    }
}
