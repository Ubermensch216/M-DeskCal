using System.Windows;
using System.Windows.Controls;

namespace DeskCal.App;

/// <summary>
/// The first line of a day cell: the day number, the name of the day beside it, the lunar date at the right end, all on one baseline.
/// Where there is no room for all three the lunar date goes first (it is in the tooltip), then the name is trimmed.
/// </summary>
internal sealed class CellHead : Panel
{
    private const double Gap = 6, Right = 5;

    private readonly TextBlock _number;
    private readonly FrameworkElement _mark;
    private readonly TextBlock? _name, _lunar;

    /// <param name="mark">What shows the number: the text itself, or the pill around it on today.</param>
    public CellHead(TextBlock number, FrameworkElement mark, TextBlock? name, TextBlock? lunar)
    {
        (_number, _mark, _name, _lunar) = (number, mark, name, lunar);
        foreach (var e in new[] { mark, name, lunar }) if (e is not null) Children.Add(e);
    }

    protected override Size MeasureOverride(Size available)
    {
        _mark.Measure(available);
        double left = available.Width - _mark.DesiredSize.Width - Right;
        double name = 0;
        if (_name is not null)
        {
            _name.Measure(new Size(Math.Max(0, left - Gap), available.Height));
            name = _name.DesiredSize.Width + Gap;
        }
        if (_lunar is not null)
        {
            _lunar.Measure(new Size(double.PositiveInfinity, available.Height));
            _lunar.Visibility = _lunar.DesiredSize.Width + Gap <= left - name ? Visibility.Visible : Visibility.Hidden;
        }
        return new Size(0, _mark.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        double markTop = (size.Height - _mark.DesiredSize.Height) / 2, numberTop = (size.Height - _number.DesiredSize.Height) / 2;
        _mark.Arrange(new Rect(0, markTop, _mark.DesiredSize.Width, _mark.DesiredSize.Height));
        if (_name is not null) Put(_name, _mark.DesiredSize.Width + Gap);
        if (_lunar is not null) Put(_lunar, size.Width - Right - _lunar.DesiredSize.Width);
        return size;

        void Put(TextBlock t, double x) =>
            t.Arrange(new Rect(Math.Max(0, x), numberTop + _number.BaselineOffset - t.BaselineOffset, t.DesiredSize.Width, t.DesiredSize.Height));
    }
}
