using DeskCal.Core;
using Bar = DeskCal.Core.WeekFit.Bar;

namespace DeskCal.Tests;

public class WeekFitTests
{
    [Theory]
    [InlineData(180, 18, 10)]
    [InlineData(179.6, 18, 10)]      // layout rounding must not cost a line
    [InlineData(179, 18, 9)]
    [InlineData(-5, 18, 0)]
    [InlineData(double.PositiveInfinity, 18, int.MaxValue)]
    public void Capacity_counts_whole_lines(double height, double line, int expected) => Assert.Equal(expected, WeekFit.Capacity(height, line));

    [Theory]
    [InlineData(0, 5, 0, 0, -1)]
    [InlineData(5, 5, 5, 0, -1)]         // all fit: no line is given up for "+N"
    [InlineData(6, 5, 4, 2, 4)]
    [InlineData(10, 1, 0, 10, 0)]
    [InlineData(3, 0, 0, 3, -1)]         // no room for "+N" either: it goes beside the day number
    [InlineData(500, int.MaxValue, 500, 0, -1)]
    public void What_does_not_fit_is_counted(int lines, int capacity, int shown, int hidden, int moreSlot)
    {
        var day = WeekFit.Fit([], [lines], capacity).Days[0];
        Assert.Equal((shown, hidden, moreSlot), (day.Slots.Length, day.Hidden, day.MoreSlot));
        Assert.Equal(Enumerable.Range(0, shown), day.Slots);
    }

    [Fact]
    public void A_bar_keeps_its_slot_and_the_lines_fill_the_rest()
    {
        // Thu-Sat, Fri-Sat, Sun-Mon; the third one fits beside the first
        var week = WeekFit.Fit([new(4, 6), new(5, 6), new(0, 1)], [1, 0, 2, 0, 1, 1, 2], 10);
        Assert.Equal([0, 1, 0], week.BarSlots);
        Assert.Equal([1], week.Days[0].Slots);
        Assert.Equal([0, 1], week.Days[2].Slots);
        Assert.Equal([1], week.Days[4].Slots);
        Assert.Equal([2], week.Days[5].Slots);
        Assert.Equal([2, 3], week.Days[6].Slots);
        Assert.Equal([2, 1, 2, 0, 2, 3, 4], week.Days.Select(d => d.Rows));
    }

    [Fact]
    public void Lines_go_above_a_bar_that_was_pushed_down()
    {
        // Mon-Tue in slot 0, Tue-Thu below it: Wed and Thu have slot 0 free
        var week = WeekFit.Fit([new(1, 2), new(2, 4)], [0, 0, 0, 2, 0], 10);
        Assert.Equal([0, 1], week.BarSlots);
        Assert.Equal([0, 2], week.Days[3].Slots);
        Assert.Equal(2, week.Days[4].Rows);
    }

    [Fact]
    public void A_bar_that_meets_a_full_day_in_the_last_slot_is_left_out_everywhere()
    {
        // three slots; Tuesday has the bars and two lines, so its last slot is for "+N"
        var week = WeekFit.Fit([new(0, 2), new(0, 2), new(1, 3)], [0, 0, 2, 0], 3);
        Assert.Equal([0, 1, -1], week.BarSlots);
        Assert.Equal([0, 1, 3, 1], week.Days.Select(d => d.Hidden));      // Wednesday is not full itself, but its bar is gone
        Assert.Equal([-1, 2, 2, 2], week.Days.Select(d => d.MoreSlot));
    }

    [Fact]
    public void Nothing_overlaps_and_every_line_is_shown_or_counted()
    {
        var random = new Random(7);
        for (int round = 0; round < 3000; round++)
        {
            int[] lines = [.. Enumerable.Range(0, 7).Select(_ => random.Next(6))];
            Bar[] bars = [.. Enumerable.Range(0, random.Next(6)).Select(_ => { int a = random.Next(7); return new Bar(a, random.Next(a, 7)); }).OrderBy(b => b.From).ThenBy(b => -b.To)];
            int capacity = random.Next(8);
            var week = WeekFit.Fit(bars, lines, capacity);
            for (int d = 0; d < 7; d++)
            {
                var covering = Enumerable.Range(0, bars.Length).Where(b => bars[b].From <= d && d <= bars[b].To).ToList();
                var used = week.Days[d].Slots.Concat(covering.Select(b => week.BarSlots[b]).Where(i => i >= 0)).ToList();
                Assert.Equal(lines[d] + covering.Count, used.Count + week.Days[d].Hidden);
                if (week.Days[d].Hidden > 0 && capacity > 0) used.Add(week.Days[d].MoreSlot);
                Assert.Equal(used.Count, used.Distinct().Count());
                Assert.All(used, i => Assert.InRange(i, 0, capacity - 1));
                if (lines[d] + covering.Count <= capacity && bars.Length == 0) Assert.Equal(0, week.Days[d].Hidden);
            }
        }
    }
}
