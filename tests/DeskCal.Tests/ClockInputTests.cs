using DeskCal.Core;

namespace DeskCal.Tests;

public class ClockInputTests
{
    [Theory]
    [InlineData("09:30", 9, 30)]
    [InlineData("9:30", 9, 30)]
    [InlineData("14:00", 14, 0)]
    [InlineData("00:05", 0, 5)]
    [InlineData("23:59", 23, 59)]
    [InlineData("930", 9, 30)]
    [InlineData("1430", 14, 30)]
    [InlineData("0030", 0, 30)]
    [InlineData("9", 9, 0)]
    [InlineData("14", 14, 0)]
    [InlineData("0", 0, 0)]
    [InlineData("9.30", 9, 30)]
    [InlineData("14 30", 14, 30)]
    [InlineData("9시", 9, 0)]
    [InlineData("14시 30분", 14, 30)]
    [InlineData("9시 반", 9, 30)]
    [InlineData("오전 9시", 9, 0)]
    [InlineData("오전 12시", 0, 0)]
    [InlineData("오전 9시 15분", 9, 15)]
    [InlineData("오후 2", 14, 0)]
    [InlineData("오후 2시", 14, 0)]
    [InlineData("오후 2:30", 14, 30)]
    [InlineData("오후 2시 반", 14, 30)]
    [InlineData("오후 12시 30분", 12, 30)]
    [InlineData("2pm", 14, 0)]
    [InlineData("2:30 pm", 14, 30)]
    [InlineData("12am", 0, 0)]
    [InlineData("12:15pm", 12, 15)]
    public void TryParse_accepts_standard_and_shorthand_formats(string input, int h, int m)
    {
        Assert.True(ClockInput.TryParse(input, out var t));
        Assert.Equal(new TimeOnly(h, m), t);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("25:99")]
    [InlineData("24:00")]
    [InlineData("14:60")]
    [InlineData("2400")]
    [InlineData("1499")]
    [InlineData("12:")]
    [InlineData("12.")]
    [InlineData("13pm")]
    [InlineData("0am")]
    [InlineData("오후 13시")]
    [InlineData("오전 2pm")]
    [InlineData("abc")]
    public void TryParse_rejects_invalid_or_incomplete_inputs(string? input)
    {
        Assert.False(ClockInput.TryParse(input, out _));
    }

    [Fact]
    public void Step_wraps_cleanly_across_midnight()
    {
        Assert.Equal(new TimeOnly(10, 15), ClockInput.Step(new TimeOnly(10, 0), 15));
        Assert.Equal(new TimeOnly(9, 45), ClockInput.Step(new TimeOnly(10, 0), -15));
        Assert.Equal(new TimeOnly(0, 10), ClockInput.Step(new TimeOnly(23, 55), 15));
        Assert.Equal(new TimeOnly(23, 50), ClockInput.Step(new TimeOnly(0, 5), -15));
    }

    [Fact]
    public void AddDuration_and_FormatKorean_work()
    {
        Assert.Equal((new TimeOnly(11, 30), 0), ClockInput.AddDuration(new TimeOnly(10, 0), 90));
        Assert.Equal((new TimeOnly(1, 0), 1), ClockInput.AddDuration(new TimeOnly(23, 0), 120));
        Assert.Equal("오전 12:05", ClockInput.FormatKorean(new TimeOnly(0, 5)));
        Assert.Equal("오전 9:30", ClockInput.FormatKorean(new TimeOnly(9, 30)));
        Assert.Equal("오후 12:00", ClockInput.FormatKorean(new TimeOnly(12, 0)));
        Assert.Equal("오후 2:45", ClockInput.FormatKorean(new TimeOnly(14, 45)));
    }
}
