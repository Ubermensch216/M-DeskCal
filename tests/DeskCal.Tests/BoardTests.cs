using DeskCal.Core;
using DeskCal.Data;

namespace DeskCal.Tests;

public class BoardLayoutTests
{
    // 2026-11-01 is a Sunday (2026-01-01 is a Thursday); November has 30 days.
    private static readonly DateOnly Nov1 = new(2026, 11, 1);
    private static readonly DateOnly Today = new(2026, 11, 8);

    private static BoardGrid Build(DateOnly anchor, BoardSettings s, DateOnly? today = null) =>
        BoardLayout.Build(anchor, today ?? Today, s);

    private static IEnumerable<BoardCell> Cells(BoardGrid g) => g.Rows.SelectMany(r => r.Cells);

    // ---- Fixed month -------------------------------------------------------

    [Fact]
    public void Fixed_month_sunday_start_has_5_rows_and_blank_tail()
    {
        var g = Build(new DateOnly(2026, 11, 15), new BoardSettings { Mode = DisplayMode.FixedMonth });
        Assert.Equal(5, g.Rows.Count);
        Assert.Equal(7, g.Columns);
        Assert.Equal(Nov1, g.Rows[0].Cells[0].Date);
        Assert.Equal(Nov1, g.TitleStart);
        Assert.Equal(new DateOnly(2026, 11, 30), g.TitleEnd);
        var last = g.Rows[4].Cells;
        Assert.False(last[0].IsBlank); Assert.False(last[1].IsBlank);     // Nov 29, 30
        Assert.All(last.Skip(2), c => Assert.True(c.IsBlank));            // spill into December is blank
        Assert.Equal(30, Cells(g).Count(c => !c.IsBlank));
    }

    [Fact]
    public void Fixed_month_monday_start_needs_6_rows_and_starts_in_october()
    {
        var g = Build(Nov1, new BoardSettings { Mode = DisplayMode.FixedMonth, FirstDayOfWeek = DayOfWeek.Monday });
        Assert.Equal(6, g.Rows.Count);                                    // 6 leading + 30 days = 36 cells
        Assert.Equal(new DateOnly(2026, 10, 26), g.Rows[0].Cells[0].Date);
        Assert.Equal(6, g.Rows[0].Cells.Count(c => c.IsBlank));           // Oct 26-31 precede Sunday Nov 1
        Assert.Equal(DayOfWeek.Monday, g.HeaderDays[0]);
        Assert.Equal(DayOfWeek.Sunday, g.HeaderDays[6]);
    }

    [Fact]
    public void Fixed_month_february_2026_is_exactly_4_rows()
    {
        var g = Build(new DateOnly(2026, 2, 10), new BoardSettings { Mode = DisplayMode.FixedMonth });
        Assert.Equal(4, g.Rows.Count);                                    // Feb 1 is a Sunday, 28 days
        Assert.DoesNotContain(Cells(g), c => c.IsBlank);
    }

    // ---- Full month --------------------------------------------------------

    [Fact]
    public void Full_month_is_always_5_rows_with_dimmed_neighbours()
    {
        foreach (var month in new[] { new DateOnly(2026, 2, 1), new DateOnly(2026, 11, 1), new DateOnly(2027, 5, 1) })
        {
            var g = Build(month, new BoardSettings { Mode = DisplayMode.FullMonth });
            Assert.Equal(5, g.Rows.Count);
            Assert.DoesNotContain(Cells(g), c => c.IsBlank);
        }
        var nov = Build(Nov1, new BoardSettings { Mode = DisplayMode.FullMonth });
        Assert.Equal(new DateOnly(2026, 12, 5), nov.Rows[4].Cells[6].Date);
        Assert.False(nov.Rows[4].Cells[6].InAnchorMonth);
        Assert.Equal(DateTime.DaysInMonth(Nov1.Year, Nov1.Month), Cells(nov).Count(c => c.InAnchorMonth));
    }

    // ---- Floating month ----------------------------------------------------

    [Fact]
    public void Floating_month_centers_the_anchors_week_and_flags_month_starts()
    {
        var anchor = new DateOnly(2026, 11, 11);
        var g4 = Build(anchor, new BoardSettings { Mode = DisplayMode.FloatingMonth, MaxRows = 4 });
        Assert.Equal(4, g4.Rows.Count);
        Assert.Equal(new DateOnly(2026, 11, 1), g4.Rows[0].Cells[0].Date);   // 1 week before anchor's week (Nov 8..14 on row 1)
        Assert.Equal(new DateOnly(2026, 11, 8), g4.Rows[1].Cells[0].Date);
        Assert.Equal(new DateOnly(2026, 11, 28), g4.TitleEnd);
        Assert.All(Cells(g4), c => { Assert.True(c.InAnchorMonth); Assert.False(c.IsBlank); });
        Assert.Equal([new DateOnly(2026, 11, 1)], Cells(g4).Where(c => c.IsMonthStart).Select(c => c.Date));

        var g5 = Build(anchor, new BoardSettings { Mode = DisplayMode.FloatingMonth, MaxRows = 5 });
        Assert.Equal(5, g5.Rows.Count);
        Assert.Equal(new DateOnly(2026, 10, 25), g5.Rows[0].Cells[0].Date);  // 2 weeks before anchor's week -> middle row (row 2)
        Assert.Equal(new DateOnly(2026, 11, 8), g5.Rows[2].Cells[0].Date);
        Assert.Equal(new DateOnly(2026, 11, 28), g5.TitleEnd);
        Assert.Equal([new DateOnly(2026, 11, 1)], Cells(g5).Where(c => c.IsMonthStart).Select(c => c.Date));
    }

    // ---- Weekly modes ------------------------------------------------------

    [Fact]
    public void Fixed_week_shows_two_calendar_weeks_from_anchors_week_and_respects_first_day_of_week()
    {
        var sun = Build(new DateOnly(2026, 11, 11), new BoardSettings { Mode = DisplayMode.FixedWeek, FirstDayOfWeek = DayOfWeek.Sunday, ShowWeekNumbers = true });
        Assert.Equal(2, sun.Rows.Count);
        Assert.Equal(7, sun.Columns);
        Assert.Equal(new DateOnly(2026, 11, 8), sun.TitleStart);
        Assert.Equal(new DateOnly(2026, 11, 21), sun.TitleEnd);
        Assert.Equal(DayOfWeek.Sunday, sun.HeaderDays[0]);
        Assert.Equal(DayOfWeek.Saturday, sun.HeaderDays[6]);
        Assert.True(sun.HasWeekNumbers);
        Assert.All(sun.Rows, r => Assert.NotNull(r.WeekNumber));
        Assert.All(Cells(sun), c => { Assert.True(c.InAnchorMonth); Assert.False(c.IsBlank); });

        // Monday start crossing month boundary: Nov 1 (Sun) belongs to Mon Oct 26 .. Sun Nov 1, followed by Nov 2 .. Nov 8.
        var mon = Build(Nov1, new BoardSettings { Mode = DisplayMode.FixedWeek, FirstDayOfWeek = DayOfWeek.Monday });
        Assert.Equal(2, mon.Rows.Count);
        Assert.Equal(new DateOnly(2026, 10, 26), mon.TitleStart);
        Assert.Equal(new DateOnly(2026, 11, 8), mon.TitleEnd);
        Assert.Equal(DayOfWeek.Monday, mon.HeaderDays[0]);
        Assert.Equal([Nov1], Cells(mon).Where(c => c.IsMonthStart).Select(c => c.Date));
        Assert.All(Cells(mon), c => { Assert.True(c.InAnchorMonth); Assert.False(c.IsBlank); });
    }

    [Fact]
    public void Floating_week_starts_on_anchor_and_spans_fourteen_days()
    {
        var wed = new DateOnly(2026, 11, 11);
        var g = Build(wed, new BoardSettings { Mode = DisplayMode.FloatingWeek, FirstDayOfWeek = DayOfWeek.Sunday, ShowWeekNumbers = true }, today: wed);
        Assert.Equal(2, g.Rows.Count);
        Assert.Equal(7, g.Columns);
        Assert.Equal(wed, g.TitleStart);
        Assert.Equal(wed.AddDays(13), g.TitleEnd);
        Assert.Equal(DayOfWeek.Wednesday, g.HeaderDays[0]);
        Assert.Equal(DayOfWeek.Tuesday, g.HeaderDays[6]);
        Assert.True(g.Rows[0].Cells[0].IsToday);
        Assert.False(g.HasWeekNumbers);
        Assert.All(g.Rows, r => Assert.Null(r.WeekNumber));
        Assert.All(Cells(g), c => { Assert.True(c.InAnchorMonth); Assert.False(c.IsBlank); });

        // Crosses year boundary: Dec 28 .. Jan 10
        var cross = Build(new DateOnly(2026, 12, 28), new BoardSettings { Mode = DisplayMode.FloatingWeek });
        Assert.Equal(new DateOnly(2026, 12, 28), cross.TitleStart);
        Assert.Equal(new DateOnly(2027, 1, 10), cross.TitleEnd);
        Assert.Equal([new DateOnly(2027, 1, 1)], Cells(cross).Where(c => c.IsMonthStart).Select(c => c.Date));
        Assert.All(Cells(cross), c => Assert.True(c.InAnchorMonth));
    }

    // ---- Navigation --------------------------------------------------------

    [Fact]
    public void Step_moves_by_month_in_month_modes_and_handles_year_boundaries()
    {
        var s = new BoardSettings { Mode = DisplayMode.FixedMonth };
        Assert.Equal(new DateOnly(2026, 12, 1), BoardLayout.Step(new DateOnly(2026, 11, 15), +1, s));
        Assert.Equal(new DateOnly(2026, 10, 1), BoardLayout.Step(new DateOnly(2026, 11, 15), -1, s));
        Assert.Equal(new DateOnly(2027, 1, 1), BoardLayout.Step(new DateOnly(2026, 12, 31), +1, s));
        Assert.Equal(new DateOnly(2025, 12, 1), BoardLayout.Step(new DateOnly(2026, 1, 31), -1, s));
        Assert.Equal(new DateOnly(2026, 12, 1), BoardLayout.Step(new DateOnly(2026, 11, 15), +50, s)); // only the sign counts
        Assert.Equal(new DateOnly(2026, 11, 15), BoardLayout.Step(new DateOnly(2026, 11, 15), 0, new BoardSettings { Mode = DisplayMode.FloatingMonth }));
    }

    [Fact]
    public void Step_moves_by_page_in_floating_and_week_modes()
    {
        var anchor = new DateOnly(2026, 11, 8);
        Assert.Equal(anchor.AddDays(7 * 5), BoardLayout.Step(anchor, +1, new BoardSettings { Mode = DisplayMode.FloatingMonth, MaxRows = 5 }));
        Assert.Equal(anchor.AddDays(14), BoardLayout.Step(anchor, +1, new BoardSettings { Mode = DisplayMode.FixedWeek }));
        Assert.Equal(anchor.AddDays(-14), BoardLayout.Step(anchor, -1, new BoardSettings { Mode = DisplayMode.FixedWeek }));
        Assert.Equal(anchor.AddDays(14), BoardLayout.Step(anchor, +1, new BoardSettings { Mode = DisplayMode.FloatingWeek }));
        Assert.Equal(anchor.AddDays(-14), BoardLayout.Step(anchor, -1, new BoardSettings { Mode = DisplayMode.FloatingWeek }));
        Assert.Equal(anchor, BoardLayout.Step(anchor, 0, new BoardSettings { Mode = DisplayMode.FloatingWeek }));
    }

    [Fact]
    public void IsAtToday_checks_month_in_month_modes_and_view_start_in_floating_and_week_modes()
    {
        var today = new DateOnly(2026, 11, 23);

        foreach (var mode in new[] { DisplayMode.FixedMonth, DisplayMode.FullMonth })
        {
            var s = new BoardSettings { Mode = mode };
            Assert.True(BoardLayout.IsAtToday(today, today, s));
            Assert.True(BoardLayout.IsAtToday(new DateOnly(2026, 11, 1), today, s));
            Assert.True(BoardLayout.IsAtToday(new DateOnly(2026, 11, 30), today, s));
            Assert.False(BoardLayout.IsAtToday(new DateOnly(2026, 12, 1), today, s));
            Assert.False(BoardLayout.IsAtToday(new DateOnly(2026, 10, 31), today, s));
            Assert.False(BoardLayout.IsAtToday(new DateOnly(2025, 11, 23), today, s));
        }

        // FloatingMonth and FixedWeek: same calendar week (Sunday start: Nov 22..28) is at today; other weeks are not.
        foreach (var mode in new[] { DisplayMode.FloatingMonth, DisplayMode.FixedWeek })
        {
            var s = new BoardSettings { Mode = mode, FirstDayOfWeek = DayOfWeek.Sunday };
            Assert.True(BoardLayout.IsAtToday(new DateOnly(2026, 11, 22), today, s));
            Assert.True(BoardLayout.IsAtToday(new DateOnly(2026, 11, 28), today, s));
            Assert.False(BoardLayout.IsAtToday(new DateOnly(2026, 11, 21), today, s));
            Assert.False(BoardLayout.IsAtToday(new DateOnly(2026, 12, 1), today, s));
        }

        // FloatingWeek: starts on exact anchor day.
        var weekFloat = new BoardSettings { Mode = DisplayMode.FloatingWeek };
        Assert.True(BoardLayout.IsAtToday(today, today, weekFloat));
        Assert.False(BoardLayout.IsAtToday(today.AddDays(1), today, weekFloat));
        Assert.False(BoardLayout.IsAtToday(today.AddDays(-1), today, weekFloat));
    }

    [Fact]
    public void AdvanceAnchorOnDayChange_follows_month_and_year_rollover_when_at_today()
    {
        var nov30 = new DateOnly(2026, 11, 30);
        var dec1 = new DateOnly(2026, 12, 1);

        foreach (var mode in new[] { DisplayMode.FixedMonth, DisplayMode.FullMonth })
        {
            var s = new BoardSettings { Mode = mode };
            // Board was on November (today's month on Nov 30) -> must advance to December on Dec 1.
            var next = BoardLayout.AdvanceAnchorOnDayChange(new DateOnly(2026, 11, 15), nov30, dec1, s);
            Assert.Equal(dec1, next);
            Assert.True(BoardLayout.IsAtToday(next, dec1, s));
            var grid = BoardLayout.Build(next, dec1, s);
            Assert.Equal(new DateOnly(2026, 12, 1), grid.TitleStart);

            // Year rollover: Dec 31 -> Jan 1.
            var dec31 = new DateOnly(2026, 12, 31);
            var jan1 = new DateOnly(2027, 1, 1);
            Assert.Equal(jan1, BoardLayout.AdvanceAnchorOnDayChange(dec31, dec31, jan1, s));

            // User explicitly navigated to another month (Oct 2026 or Feb 2027) -> stay put.
            Assert.Equal(new DateOnly(2026, 10, 1), BoardLayout.AdvanceAnchorOnDayChange(new DateOnly(2026, 10, 1), nov30, dec1, s));
            Assert.Equal(new DateOnly(2027, 2, 1), BoardLayout.AdvanceAnchorOnDayChange(new DateOnly(2027, 2, 1), nov30, dec1, s));

            // First render (previousToday == default) -> never overwrite anchor.
            Assert.Equal(new DateOnly(2026, 11, 1), BoardLayout.AdvanceAnchorOnDayChange(new DateOnly(2026, 11, 1), default, dec1, s));
        }
    }

    [Fact]
    public void AdvanceAnchorOnDayChange_follows_week_and_day_rollover_in_floating_and_week_modes()
    {
        // FloatingMonth & FixedWeek (Sunday start): Saturday Nov 28 -> Sunday Nov 29 crosses into the next week.
        var sat = new DateOnly(2026, 11, 28);
        var sun = new DateOnly(2026, 11, 29);
        foreach (var mode in new[] { DisplayMode.FloatingMonth, DisplayMode.FixedWeek })
        {
            var s = new BoardSettings { Mode = mode, FirstDayOfWeek = DayOfWeek.Sunday };
            Assert.Equal(sun, BoardLayout.AdvanceAnchorOnDayChange(new DateOnly(2026, 11, 23), sat, sun, s));
            // Navigated to a different week -> stay put.
            Assert.Equal(new DateOnly(2026, 11, 8), BoardLayout.AdvanceAnchorOnDayChange(new DateOnly(2026, 11, 8), sat, sun, s));
        }

        // FloatingWeek: advances day by day when anchored at previousToday.
        var weekFloat = new BoardSettings { Mode = DisplayMode.FloatingWeek };
        Assert.Equal(sun, BoardLayout.AdvanceAnchorOnDayChange(sat, sat, sun, weekFloat));
        Assert.Equal(new DateOnly(2026, 11, 20), BoardLayout.AdvanceAnchorOnDayChange(new DateOnly(2026, 11, 20), sat, sun, weekFloat));
    }

    // ---- Week numbers ------------------------------------------------------

    [Fact]
    public void Iso_week_numbers_handle_week_53_and_year_start()
    {
        var s = new BoardSettings { Mode = DisplayMode.FloatingMonth, FirstDayOfWeek = DayOfWeek.Monday, ShowWeekNumbers = true, WeekRule = WeekNumberRule.Iso };
        Assert.Equal(53, BoardLayout.WeekNumber(new DateOnly(2026, 12, 28), s));  // Thursday 2026-12-31 -> W53
        Assert.Equal(1, BoardLayout.WeekNumber(new DateOnly(2027, 1, 4), s));
        Assert.Equal(46, BoardLayout.WeekNumber(new DateOnly(2026, 11, 9), s));
        var g = Build(new DateOnly(2026, 12, 28), s with { MaxRows = 2 });
        Assert.Equal([53, 1], g.Rows.Select(r => r.WeekNumber!.Value));
        Assert.True(g.HasWeekNumbers);
    }

    [Fact]
    public void First_day_of_year_rule_makes_the_row_containing_jan_1_week_1()
    {
        var s = new BoardSettings { FirstDayOfWeek = DayOfWeek.Sunday, WeekRule = WeekNumberRule.FirstDayOfYear };
        Assert.Equal(1, BoardLayout.WeekNumber(new DateOnly(2026, 12, 27), s));   // Dec 27 - Jan 2 contains Jan 1 2027
        Assert.Equal(1, BoardLayout.WeekNumber(new DateOnly(2025, 12, 28), s));   // Dec 28 - Jan 3 contains Jan 1 2026
        Assert.Equal(2, BoardLayout.WeekNumber(new DateOnly(2026, 1, 4), s));
        Assert.Equal(46, BoardLayout.WeekNumber(new DateOnly(2026, 11, 8), s));
    }

    [Fact]
    public void Week_numbers_are_omitted_unless_enabled()
    {
        var off = Build(Nov1, new BoardSettings { Mode = DisplayMode.FixedMonth, ShowWeekNumbers = false });
        Assert.All(off.Rows, r => Assert.Null(r.WeekNumber));
        Assert.False(off.HasWeekNumbers);
        var on = Build(Nov1, new BoardSettings { Mode = DisplayMode.FixedMonth, ShowWeekNumbers = true });
        Assert.All(on.Rows, r => Assert.NotNull(r.WeekNumber));
    }

    // ---- Flags -------------------------------------------------------------

    [Fact]
    public void Today_is_flagged_once_when_visible_and_never_otherwise()
    {
        var inRange = Build(Today, new BoardSettings { Mode = DisplayMode.FixedMonth });
        Assert.Equal([Today], Cells(inRange).Where(c => c.IsToday).Select(c => c.Date));
        var elsewhere = Build(new DateOnly(2027, 3, 1), new BoardSettings { Mode = DisplayMode.FixedMonth });
        Assert.DoesNotContain(Cells(elsewhere), c => c.IsToday);
    }

    [Fact]
    public void Off_days_follow_the_mask()
    {
        var def = Build(Nov1, new BoardSettings());
        Assert.All(Cells(def).Where(c => !c.IsBlank), c =>
            Assert.Equal(c.Date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday, c.IsOffDay));
        var friday = new BoardSettings { OffDaysMask = 1 << (int)DayOfWeek.Friday };
        Assert.All(Cells(Build(Nov1, friday)).Where(c => !c.IsBlank), c =>
            Assert.Equal(c.Date.DayOfWeek == DayOfWeek.Friday, c.IsOffDay));
    }

    // ---- Invariants over many inputs ---------------------------------------

    [Fact]
    public void Every_mode_produces_contiguous_dates_for_many_anchors()
    {
        foreach (var mode in Enum.GetValues<DisplayMode>())
        foreach (var fdow in new[] { DayOfWeek.Sunday, DayOfWeek.Monday, DayOfWeek.Saturday })
        foreach (var anchor in AnchorsAcrossYears())
        {
            var s = new BoardSettings { Mode = mode, FirstDayOfWeek = fdow, ShowWeekNumbers = true };
            var g = Build(anchor, s);
            var all = Cells(g).ToList();
            Assert.All(g.Rows, r => Assert.Equal(g.Columns, r.Cells.Count));
            Assert.Equal(g.Columns, g.HeaderDays.Count);
            for (int i = 1; i < all.Count; i++)
                Assert.Equal(all[i - 1].Date.AddDays(1), all[i].Date);
            Assert.InRange(g.Rows.Count, 1, 8);
            Assert.True(g.TitleStart <= g.TitleEnd);
            if (mode == DisplayMode.FixedMonth)
                Assert.Equal(DateTime.DaysInMonth(anchor.Year, anchor.Month), all.Count(c => !c.IsBlank));
        }
    }

    private static IEnumerable<DateOnly> AnchorsAcrossYears()
    {
        for (var d = new DateOnly(2024, 1, 1); d < new DateOnly(2029, 1, 1); d = d.AddDays(13)) yield return d;
        yield return new DateOnly(2028, 2, 29); yield return new DateOnly(2026, 12, 31); yield return new DateOnly(2026, 1, 1);
    }

    // ---- Settings sanitising -----------------------------------------------

    [Fact]
    public void Sanitized_clamps_out_of_range_values()
    {
        var s = new BoardSettings
        {
            MaxRows = 99, FontSize = 1000, BackgroundOpacity = 5, NoteOpacity = -1, CellGap = -3, OffDaysMask = 0xFFFF,
            Mode = (DisplayMode)42, FirstDayOfWeek = (DayOfWeek)9, WeekRule = (WeekNumberRule)7, Bullet = (BulletStyle)9,
        }.Sanitized();
        Assert.Equal(8, s.MaxRows); Assert.Equal(48, s.FontSize);
        Assert.Equal(1.0, s.BackgroundOpacity); Assert.Equal(0.0, s.NoteOpacity); Assert.Equal(0, s.CellGap); Assert.Equal(0x7F, s.OffDaysMask);
        Assert.Equal(DisplayMode.FixedMonth, s.Mode); Assert.Equal(DayOfWeek.Sunday, s.FirstDayOfWeek);
        Assert.Equal(WeekNumberRule.Iso, s.WeekRule); Assert.Equal(BulletStyle.Dot, s.Bullet);
        // Build must not throw even with garbage input.
        var g = BoardLayout.Build(Nov1Public, Nov1Public, new BoardSettings { MaxRows = -5, Mode = (DisplayMode)42 });
        Assert.NotEmpty(g.Rows);
    }

    private static readonly DateOnly Nov1Public = new(2026, 11, 1);
}

public class BoardSettingsStoreTests
{
    [Fact]
    public void Empty_database_loads_defaults()
    {
        using var f = new DbFixture();
        Assert.Equal(new BoardSettings(), new BoardSettingsStore(f.Settings).Load());
    }

    [Fact]
    public void Save_then_load_roundtrips_every_field()
    {
        using var f = new DbFixture();
        var store = new BoardSettingsStore(f.Settings);
        var custom = new BoardSettings
        {
            Bullet = BulletStyle.Number, ShowCompleted = false, CompleteSound = false, ReminderSound = false, BugiAlert = false, BugiSchedule = false, BugiScheduleTitles = false,
            ShowLunar = false, ShowSolarTerms = false, ShowHolidays = false, ShowFestivals = false, HolidayColor = "#AA2222",
            Mode = DisplayMode.FloatingWeek, FirstDayOfWeek = DayOfWeek.Monday, MaxRows = 6,
            ShowWeekNumbers = true, WeekRule = WeekNumberRule.FirstDayOfYear, OffDaysMask = 1 << (int)DayOfWeek.Sunday,
            ShowOffDays = false, FontFamily = "맑은 고딕", FontSize = 17.5, TextColor = "#EEEEEE", OffDayColor = "#FF0000",
            BackgroundColor = "#223344", BackgroundOpacity = 0.35, NoteOpacity = 0.45, Shadow = false, CellGap = 5,
            TermColor = "#33CC99", MoveDoneToBottom = false, ShowReminderMark = false, LineGap = 4, PastWeeks = 2,
        };
        store.Save(custom);
        Assert.Equal(custom, store.Load());
    }

    [Theory]
    [InlineData(DisplayMode.FixedWeek)]
    [InlineData(DisplayMode.FloatingWeek)]
    public void Save_then_load_roundtrips_week_modes(DisplayMode mode)
    {
        using var f = new DbFixture();
        var store = new BoardSettingsStore(f.Settings);
        store.Save(new BoardSettings { Mode = mode });
        Assert.Equal(mode, store.Load().Mode);
    }

    [Theory]
    [InlineData("SingleLine")]
    [InlineData("SingleLineFloating")]
    public void Removed_single_line_modes_fall_back_to_fixed_month(string legacyMode)
    {
        using var f = new DbFixture();
        f.Settings.SetString("board.mode", legacyMode);
        Assert.Equal(DisplayMode.FixedMonth, new BoardSettingsStore(f.Settings).Load().Mode);
    }

    [Fact]
    public void Settings_window_options_are_clamped_when_the_database_holds_nonsense()
    {
        using var f = new DbFixture();
        f.Settings.SetInt("board.line_gap", 99);
        f.Settings.SetInt("board.max_rows", 3);
        f.Settings.SetInt("board.past_weeks", 9);
        var s = new BoardSettingsStore(f.Settings).Load();
        Assert.Equal(8, s.LineGap);
        Assert.Equal(2, s.PastWeeks);   // never more past weeks than rows - 1: the current week must stay visible
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(3, 1)]
    [InlineData(4, 1)]
    [InlineData(5, 2)]
    [InlineData(6, 2)]
    [InlineData(7, 3)]
    [InlineData(8, 3)]
    public void Floating_month_centers_today_row_for_every_max_rows_regardless_of_legacy_past_weeks(int maxRows, int expectedRow)
    {
        var anchor = new DateOnly(2026, 11, 11);   // a Wednesday
        var s = new BoardSettings { Mode = DisplayMode.FloatingMonth, MaxRows = maxRows, PastWeeks = 0, FirstDayOfWeek = DayOfWeek.Sunday };
        var g = BoardLayout.Build(anchor, anchor, s);
        Assert.Equal(maxRows, g.Rows.Count);
        Assert.Equal(new DateOnly(2026, 11, 8).AddDays(-7 * expectedRow), g.Rows[0].Cells[0].Date);
        Assert.Contains(g.Rows[expectedRow].Cells, c => c.Date == anchor && c.IsToday);
        Assert.Equal(new DateOnly(2026, 11, 8), g.Rows[expectedRow].Cells[0].Date);
    }

    [Fact]
    public void Corrupt_values_fall_back_or_are_clamped()
    {
        using var f = new DbFixture();
        f.Settings.SetString("board.mode", "Nonsense");
        f.Settings.SetString("board.first_dow", "99");
        f.Settings.SetString("board.font_size", "NaN");
        f.Settings.SetString("board.bg_opacity", "∞");
        f.Settings.SetString("board.note_opacity", "2");
        f.Settings.SetInt("board.max_rows", 999);
        f.Settings.SetString("board.week_numbers", "maybe");
        var s = new BoardSettingsStore(f.Settings).Load();
        Assert.Equal(DisplayMode.FixedMonth, s.Mode);
        Assert.Equal(DayOfWeek.Sunday, s.FirstDayOfWeek);
        Assert.Equal(15, s.FontSize);
        Assert.Equal(new BoardSettings().BackgroundOpacity, s.BackgroundOpacity);
        Assert.Equal(1.0, s.NoteOpacity);
        Assert.Equal(8, s.MaxRows);
        Assert.False(s.ShowWeekNumbers);
    }

    [Fact]
    public void ResetToDefaults_keeps_window_geometry()
    {
        using var f = new DbFixture();
        var store = new BoardSettingsStore(f.Settings);
        store.Save(new BoardSettings { Mode = DisplayMode.FullMonth, ShowWeekNumbers = true, NoteOpacity = 0.2 });
        foreach (var k in new[] { "board.x", "board.y", "board.w", "board.h" }) f.Settings.SetInt(k, 11);
        store.ResetToDefaults();
        Assert.Equal(new BoardSettings(), store.Load());
        Assert.Equal(11, f.Settings.GetInt("board.x", 0));
        Assert.Equal(11, f.Settings.GetInt("board.h", 0));
    }

    [Theory]
    [InlineData(RepeatKind.Weekday, 1, true)]
    [InlineData(RepeatKind.LegalWorkDay, 1, true)]
    [InlineData(RepeatKind.Daily, 1, true)]
    [InlineData(RepeatKind.Daily, 3, false)]
    [InlineData(RepeatKind.Weekly, 1, false)]
    [InlineData(RepeatKind.None, 1, false)]
    public void Only_what_is_on_every_working_day_is_routine(RepeatKind kind, int interval, bool routine) =>
        Assert.Equal(routine, new RecurrenceRule { Kind = kind, Interval = interval }.IsRoutine);
}
