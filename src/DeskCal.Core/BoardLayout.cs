using System.Globalization;

namespace DeskCal.Core;

public readonly record struct BoardCell(
    DateOnly Date,
    /// <summary>False for days that belong to a neighbouring month in month-based modes.</summary>
    bool InAnchorMonth,
    bool IsToday,
    bool IsOffDay,
    /// <summary>True when the cell exists only to keep the grid aligned (Fixed month); draw nothing.</summary>
    bool IsBlank,
    bool IsMonthStart);

public sealed record BoardRow(IReadOnlyList<BoardCell> Cells, int? WeekNumber);

public sealed record BoardGrid(
    DateOnly TitleStart,
    DateOnly TitleEnd,
    int Columns,
    /// <summary>Weekday shown above each column.</summary>
    IReadOnlyList<DayOfWeek> HeaderDays,
    IReadOnlyList<BoardRow> Rows,
    bool HasWeekNumbers);

/// <summary>Pure calendar-board geometry: which dates go in which cell. No UI, no clock, no culture.</summary>
public static class BoardLayout
{
    public static BoardGrid Build(DateOnly anchor, DateOnly today, BoardSettings settings)
    {
        var s = settings.Sanitized();
        return s.Mode switch
        {
            DisplayMode.FloatingMonth => Weeks(today, s, StartOfWeek(anchor, s.FirstDayOfWeek).AddDays(-7 * FloatingMonthPastWeeks(s.MaxRows)), s.MaxRows, blankOutside: false, anchor),
            DisplayMode.FixedMonth => Month(anchor, today, s, rows: null, blankOutside: true),
            DisplayMode.FullMonth => Month(anchor, today, s, rows: 5, blankOutside: false),
            DisplayMode.FixedWeek => Weeks(today, s, StartOfWeek(anchor, s.FirstDayOfWeek), rowCount: 2, blankOutside: false, anchor),
            DisplayMode.FloatingWeek => Weeks(today, s, anchor, rowCount: 2, blankOutside: false, anchor, showWeekNumbers: false),
            _ => throw new InvalidOperationException(),
        };
    }

    /// <summary>The anchor after "previous page" (-1) or "next page" (+1).</summary>
    public static DateOnly Step(DateOnly anchor, int direction, BoardSettings settings)
    {
        var s = settings.Sanitized();
        int dir = Math.Sign(direction);
        return s.Mode switch
        {
            DisplayMode.FloatingMonth => anchor.AddDays(dir * 7 * s.MaxRows),
            DisplayMode.FixedWeek or DisplayMode.FloatingWeek => anchor.AddDays(dir * 14),
            _ => new DateOnly(anchor.Year, anchor.Month, 1).AddMonths(dir),
        };
    }

    /// <summary>True when the board is already showing today's view (so jumping to today would not change the screen).</summary>
    public static bool IsAtToday(DateOnly anchor, DateOnly today, BoardSettings settings)
    {
        var s = settings.Sanitized();
        return s.Mode switch
        {
            DisplayMode.FloatingMonth or DisplayMode.FixedWeek => StartOfWeek(anchor, s.FirstDayOfWeek) == StartOfWeek(today, s.FirstDayOfWeek),
            DisplayMode.FloatingWeek => anchor == today,
            _ => anchor.Year == today.Year && anchor.Month == today.Month,
        };
    }

    /// <summary>
    /// Anchor to use after the system date moves from <paramref name="previousToday"/> to <paramref name="newToday"/>.
    /// When the board was showing <paramref name="previousToday"/>'s view, it follows the clock into <paramref name="newToday"/>'s view
    /// (so month-based modes advance into the new month and floating modes advance into the new week/day); when the user had navigated
    /// elsewhere, the anchor stays put.
    /// </summary>
    public static DateOnly AdvanceAnchorOnDayChange(DateOnly anchor, DateOnly previousToday, DateOnly newToday, BoardSettings settings) =>
        previousToday != default && newToday != previousToday && IsAtToday(anchor, previousToday, settings)
            ? newToday
            : anchor;

    /// <summary>Weeks shown before the anchor's week in <see cref="DisplayMode.FloatingMonth"/> so the anchor's week sits in the middle row.</summary>
    public static int FloatingMonthPastWeeks(int maxRows) => (Math.Clamp(maxRows, 2, 8) - 1) / 2;

    public static DateOnly StartOfWeek(DateOnly date, DayOfWeek firstDay)
    {
        int diff = ((int)date.DayOfWeek - (int)firstDay + 7) % 7;
        return date.AddDays(-diff);
    }

    // ---- builders ---------------------------------------------------------

    private static BoardGrid Month(DateOnly anchor, DateOnly today, BoardSettings s, int? rows, bool blankOutside)
    {
        var first = new DateOnly(anchor.Year, anchor.Month, 1);
        int days = DateTime.DaysInMonth(anchor.Year, anchor.Month);
        var start = StartOfWeek(first, s.FirstDayOfWeek);
        int offset = first.DayNumber - start.DayNumber;
        int needed = (offset + days + 6) / 7;
        var last = first.AddDays(days - 1);
        var grid = Weeks(today, s, start, rows ?? needed, blankOutside, anchor);
        return grid with { TitleStart = first, TitleEnd = last };
    }

    private static BoardGrid Weeks(DateOnly today, BoardSettings s, DateOnly start, int rowCount,
                                   bool blankOutside, DateOnly anchorForMonth, bool showWeekNumbers = true)
    {
        bool floating = s.Mode is DisplayMode.FloatingMonth or DisplayMode.FixedWeek or DisplayMode.FloatingWeek;
        bool hasWeekNumbers = showWeekNumbers && s.ShowWeekNumbers;
        var rows = new List<BoardRow>(rowCount);
        for (int r = 0; r < rowCount; r++)
        {
            var cells = new List<BoardCell>(7);
            for (int c = 0; c < 7; c++)
            {
                var d = start.AddDays(r * 7 + c);
                // In floating and week modes there is no "current month": everything counts as inside.
                bool inMonth = floating || (d.Year == anchorForMonth.Year && d.Month == anchorForMonth.Month);
                cells.Add(MakeCell(d, today, s, inMonth, blank: blankOutside && !inMonth));
            }
            var rowStart = start.AddDays(r * 7);
            rows.Add(new BoardRow(cells, hasWeekNumbers ? WeekNumber(rowStart, s) : null));
        }
        var header = Enumerable.Range(0, 7).Select(i => start.AddDays(i).DayOfWeek).ToList();
        var end = start.AddDays(rowCount * 7 - 1);
        // For floating and week modes the title spans the shown days; month modes override this afterwards.
        return new BoardGrid(start, end, 7, header, rows, hasWeekNumbers);
    }

    private static BoardCell MakeCell(DateOnly d, DateOnly today, BoardSettings s, bool inMonth, bool blank) =>
        new(d, inMonth, d == today, s.IsOffDay(d.DayOfWeek), blank, d.Day == 1);

    // ---- week numbers -----------------------------------------------------

    /// <summary>Week number of the 7-day row that starts on <paramref name="rowStart"/>.</summary>
    public static int WeekNumber(DateOnly rowStart, BoardSettings s)
    {
        switch (s.WeekRule)
        {
            case WeekNumberRule.FirstDayOfYear:
            {
                // The row containing January 1st is week 1, even when it began in December.
                var rowEnd = rowStart.AddDays(6);
                if (rowEnd.Year != rowStart.Year) return 1;
                var cal = CultureInfo.InvariantCulture.Calendar;
                return cal.GetWeekOfYear(rowEnd.ToDateTime(TimeOnly.MinValue), CalendarWeekRule.FirstDay, s.FirstDayOfWeek);
            }
            default:
                // Use the row's middle day so a row never straddles two ISO weeks ambiguously.
                return ISOWeek.GetWeekOfYear(rowStart.AddDays(3).ToDateTime(TimeOnly.MinValue));
        }
    }
}
