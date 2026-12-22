namespace DeskCal.Core;

/// <summary>How many lines of a day fit in its cell. All lines are equally high, so counting is enough.</summary>
public static class WeekFit
{
    /// <summary>The lines a cell shows, and how many it has to leave out ("+N" takes the place of a line).</summary>
    public readonly record struct Cell(int Shown, int Hidden);

    /// <summary>The number of lines that fit under the day number.</summary>
    public static int Capacity(double height, double lineHeight) =>
        double.IsPositiveInfinity(height) ? int.MaxValue : Math.Max(0, (int)Math.Floor((height + 0.5) / lineHeight));

    public static Cell Fit(int lines, int capacity)
    {
        if (lines <= capacity) return new(lines, 0);
        int shown = Math.Max(0, capacity - 1);
        return new(shown, lines - shown);
    }
}
