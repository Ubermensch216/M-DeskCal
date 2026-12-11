using DeskCal.Core;
using DeskCal.Data;

namespace DeskCal.App;

/// <summary>
/// Pure date-shift helpers for moving events (single, multi-day, and repeating) to another calendar cell.
/// </summary>
internal static class CalendarMoveHelper
{
    internal readonly record struct MoveEventResult(bool Changed, bool CountdownChanged);

    /// <summary>
    /// Shift <paramref name="draft"/> by <paramref name="shiftDays"/> according to <paramref name="scope"/>.
    /// <paramref name="occurrenceDate"/> is the start date of the dragged occurrence (not necessarily the cell date for multi-day events).
    /// </summary>
    internal static EventDraft BuildShiftedDraft(EventDraft draft, DateOnly occurrenceDate, int shiftDays, SeriesScope scope)
    {
        int spanDays = draft.EndDate is { } ed ? Math.Max(0, ed.DayNumber - draft.StartDate.DayNumber) : 0;

        if (scope == SeriesScope.All || !draft.Rule.IsRepeating)
        {
            var newStart = draft.StartDate.AddDays(shiftDays);
            DateOnly? newEnd = draft.EndDate is not null ? newStart.AddDays(spanDays) : null;
            var newRule = draft.Rule.IsRepeating ? ShiftRule(draft.Rule, shiftDays, newStart, shiftUntilAlways: true) : draft.Rule;
            return draft with { StartDate = newStart, EndDate = newEnd, Rule = newRule };
        }

        var occNewStart = occurrenceDate.AddDays(shiftDays);
        DateOnly? occNewEnd = draft.EndDate is not null ? occNewStart.AddDays(spanDays) : null;

        if (scope == SeriesScope.This)
            return draft with { StartDate = occNewStart, EndDate = occNewEnd, Rule = RecurrenceRule.None };

        // SeriesScope.Future
        var futRule = ShiftRule(draft.Rule, shiftDays, occNewStart, shiftUntilAlways: false);
        return draft with { StartDate = occNewStart, EndDate = occNewEnd, Rule = futRule };
    }

    /// <summary>
    /// Adjust a recurrence rule when its start shifts by <paramref name="shiftDays"/>:
    /// rotates weekly weekday masks, resets monthly-by-weekday ordinal so it follows the new date,
    /// and shifts/clamps <see cref="RecurrenceRule.Until"/> so validation always succeeds.
    /// </summary>
    internal static RecurrenceRule ShiftRule(RecurrenceRule rule, int shiftDays, DateOnly newStart, bool shiftUntilAlways)
    {
        if (!rule.IsRepeating) return rule;

        int mask = rule.WeekdaysMask;
        if (rule.Kind == RepeatKind.Weekly && mask != 0)
            mask = RotateWeekdaysMask(mask, shiftDays);

        int nth = rule.Kind == RepeatKind.Monthly && rule.Monthly == MonthlyMode.ByWeekday ? 0 : rule.Nth;

        DateOnly? until = rule.Until;
        if (until is { } u)
        {
            if (shiftUntilAlways)
            {
                var shifted = u.AddDays(shiftDays);
                until = shifted < newStart ? newStart : shifted;
            }
            else if (u < newStart)
            {
                until = newStart;
            }
        }

        return rule with { WeekdaysMask = mask, Nth = nth, Until = until };
    }

    internal static int RotateWeekdaysMask(int mask, int shiftDays)
    {
        int shift = ((shiftDays % 7) + 7) % 7;
        if (shift == 0) return mask;
        int rotated = 0;
        for (int i = 0; i < 7; i++)
        {
            if ((mask & (1 << i)) != 0)
                rotated |= 1 << ((i + shift) % 7);
        }
        return rotated;
    }

    /// <summary>
    /// Move <paramref name="occ"/> by <paramref name="shiftDays"/> using <paramref name="series"/>.
    /// For repeating events, <paramref name="askScope"/> is invoked to pick <see cref="SeriesScope"/>.
    /// </summary>
    internal static MoveEventResult MoveEvent(
        EventSeriesService series,
        EventOccurrence occ,
        int shiftDays,
        Func<SeriesScope> askScope)
    {
        if (shiftDays == 0) return new(false, false);
        var draft = series.Load(occ.Event.Id);
        if (draft is null) return new(false, false);

        bool repeating = draft.Rule.IsRepeating;
        var scope = repeating ? askScope() : SeriesScope.All;
        if (scope == SeriesScope.Cancel) return new(false, false);

        var shifted = BuildShiftedDraft(draft, occ.Date, shiftDays, scope);
        bool hadCountdown = !string.IsNullOrEmpty(draft.CountdownId);

        switch (scope)
        {
            case SeriesScope.All:
                return series.UpdateAll(occ.Event.Id, shifted)
                    ? new(true, hadCountdown)
                    : new(false, false);
            case SeriesScope.This:
                return series.UpdateThis(occ.Event.Id, occ.Date, shifted) is not null
                    ? new(true, false)
                    : new(false, false);
            case SeriesScope.Future:
                return series.UpdateFuture(occ.Event.Id, occ.Date, shifted) is not null
                    ? new(true, hadCountdown && occ.Date <= draft.StartDate)
                    : new(false, false);
            default:
                return new(false, false);
        }
    }
}
