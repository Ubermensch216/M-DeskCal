using DeskCal.Core;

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
    [InlineData(0, 5, 0, 0)]
    [InlineData(5, 5, 5, 0)]         // all fit: no line is given up for "+N"
    [InlineData(6, 5, 4, 2)]
    [InlineData(10, 1, 0, 10)]
    [InlineData(3, 0, 0, 3)]
    public void What_does_not_fit_is_counted(int lines, int capacity, int shown, int hidden)
    {
        Assert.Equal(new WeekFit.Cell(shown, hidden), WeekFit.Fit(lines, capacity));
        Assert.Equal(lines, shown + hidden);
    }
}
