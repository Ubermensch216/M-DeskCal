namespace DeskCal.Core;

/// <summary>
/// Which lines of a week fit in its cells. Every line is equally high, so it is a matter of counting: a cell is a stack of slots, an event of several
/// days is a bar that takes the same slot in each of its days, and the day's own lines fill the slots the bars leave free.
/// </summary>
public static class WeekFit
{
    /// <summary>An event across the columns <paramref name="From"/> to <paramref name="To"/> of a week, both included.</summary>
    public readonly record struct Bar(int From, int To);

    /// <summary>One day: the slot of each of its own lines that is shown, how many lines (bars too) are left out, and the slot of "+N" (-1: none, or no room for it).</summary>
    public sealed record Day(int[] Slots, int Hidden, int MoreSlot)
    {
        /// <summary>The number of slots in use, bars and "+N" included.</summary>
        public int Rows { get; init; }
    }

    /// <summary>The slot of every bar (-1: left out) and the days.</summary>
    public sealed record Week(int[] BarSlots, Day[] Days);

    /// <summary>The number of lines that fit under the day number.</summary>
    public static int Capacity(double height, double lineHeight) =>
        double.IsPositiveInfinity(height) ? int.MaxValue : Math.Max(0, (int)Math.Floor((height + 0.5) / lineHeight));

    /// <param name="bars">In the order they are to be stacked; earlier ones get the higher slots.</param>
    /// <param name="lines">The number of its own lines of each day.</param>
    public static Week Fit(IReadOnlyList<Bar> bars, IReadOnlyList<int> lines, int capacity)
    {
        // each bar takes the first slot that is free on all its days
        var taken = lines.Select(_ => new HashSet<int>()).ToArray();
        var slots = new int[bars.Count];
        for (int b = 0; b < bars.Count; b++)
        {
            var days = taken[bars[b].From..(bars[b].To + 1)];
            while (days.Any(d => d.Contains(slots[b]))) slots[b]++;
            foreach (var d in days) d.Add(slots[b]);
        }

        // where the lines of a day need more slots than there are, the last slot is for "+N"; a bar that would lie there is left out on all its days
        var own = lines.Select((n, d) => Enumerable.Range(0, n + taken[d].Count).Where(i => !taken[d].Contains(i)).Take(n).ToArray()).ToArray();
        bool Full(int day) => Math.Max(taken[day].DefaultIfEmpty(-1).Max(), own[day].DefaultIfEmpty(-1).Max()) >= capacity;
        int last = capacity - 1;
        var full = lines.Select((_, d) => Full(d)).ToArray();
        for (int b = 0; b < bars.Count; b++)
            if (slots[b] > last || (slots[b] == last && full[bars[b].From..(bars[b].To + 1)].Contains(true))) slots[b] = -1;

        return new(slots, lines.Select((_, d) =>
        {
            var covering = Enumerable.Range(0, bars.Count).Where(b => bars[b].From <= d && d <= bars[b].To).Select(b => slots[b]).ToList();
            int[] shown = [.. own[d].Where(i => i < last || (i == last && !full[d]))];
            int hidden = own[d].Length - shown.Length + covering.Count(i => i < 0);
            return new Day(shown, hidden, hidden > 0 ? last : -1)
            {
                Rows = hidden > 0 ? Math.Max(0, capacity) : Math.Max(shown.DefaultIfEmpty(-1).Max(), covering.DefaultIfEmpty(-1).Max()) + 1,
            };
        }).ToArray());
    }
}
