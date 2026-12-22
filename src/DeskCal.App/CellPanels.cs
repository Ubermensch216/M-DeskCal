using System.Windows;
using System.Windows.Controls;
using DeskCal.Core;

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

    /// <summary>The width taken by something else at the right end, in the place of the lunar date.</summary>
    internal double Taken
    {
        get => _taken;
        set { if (_taken != value) { _taken = value; InvalidateMeasure(); } }
    }
    private double _taken;

    /// <param name="mark">What shows the number: the text itself, or the pill around it on today.</param>
    public CellHead(TextBlock number, FrameworkElement mark, TextBlock? name, TextBlock? lunar)
    {
        (_number, _mark, _name, _lunar) = (number, mark, name, lunar);
        foreach (var e in new[] { mark, name, lunar }) if (e is not null) Children.Add(e);
    }

    protected override Size MeasureOverride(Size available)
    {
        _mark.Measure(available);
        double left = available.Width - _mark.DesiredSize.Width - Math.Max(Right, _taken);
        double name = 0;
        if (_name is not null)
        {
            _name.Measure(new Size(Math.Max(0, left - Gap), available.Height));
            name = _name.DesiredSize.Width + Gap;
            _name.Visibility = left - Gap >= 1.5 * _name.FontSize ? Visibility.Visible : Visibility.Hidden;      // not just "…"
        }
        if (_lunar is not null)
        {
            _lunar.Measure(new Size(double.PositiveInfinity, available.Height));
            _lunar.Visibility = _taken == 0 && _lunar.DesiredSize.Width + Gap <= left - name ? Visibility.Visible : Visibility.Hidden;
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

/// <summary>
/// A day cell: its first line, then as many of the day's lines as fit whole. What is left out is counted on the last line ("+3개 더"), or beside
/// the day number when there is no room for even one line. Counted while laying out, so it is right for any window size, scale and font.
/// </summary>
internal sealed class CellPanel : Panel
{
    private readonly CellHead _head;
    private readonly IReadOnlyList<FrameworkElement> _lines;
    private readonly TextBlock _more;
    private readonly double _lineHeight;

    public CellPanel(CellHead head, IReadOnlyList<FrameworkElement> lines, TextBlock more, double lineHeight)
    {
        (_head, _lines, _more, _lineHeight) = (head, lines, more, lineHeight);
        Children.Add(head);
        foreach (var l in lines) Children.Add(l);
        Children.Add(more);
    }

    /// <summary>Something at the right end of the first line for the moment, in place of the lunar date. Not shown where "+N" stands there.</summary>
    internal FrameworkElement? Corner
    {
        get => _corner;
        set
        {
            if (_corner is not null) Children.Remove(_corner);
            _corner = value;
            if (value is not null) Children.Add(value);
        }
    }
    private FrameworkElement? _corner;

    /// <summary>The number of lines left out.</summary>
    internal int Hidden { get; private set; }

    private int _capacity, _shown;

    protected override Size MeasureOverride(Size available)
    {
        _capacity = WeekFit.Capacity(available.Height - _head.Height, _lineHeight);
        (_shown, Hidden) = WeekFit.Fit(_lines.Count, _capacity);

        // Hidden, not Collapsed: changing to that while measuring would start another measure
        for (int i = 0; i < _lines.Count; i++) _lines[i].Visibility = i < _shown ? Visibility.Visible : Visibility.Hidden;
        _more.Visibility = Hidden > 0 ? Visibility.Visible : Visibility.Hidden;
        var line = new Size(available.Width, _lineHeight);
        if (Hidden > 0)
        {
            _more.Text = _capacity > 0 ? $"+{Hidden}개 더" : $"+{Hidden}";
            _more.Measure(line);
        }
        bool moreAbove = Hidden > 0 && _capacity == 0;
        if (_corner is not null)
        {
            _corner.Visibility = moreAbove ? Visibility.Hidden : Visibility.Visible;
            _corner.Measure(new Size(available.Width, _head.Height));
        }
        _head.Taken = moreAbove ? _more.DesiredSize.Width : _corner?.DesiredSize.Width ?? 0;
        _head.Measure(available);
        for (int i = 0; i < _shown; i++) _lines[i].Measure(line);
        return new Size(0, Math.Min(available.Height, _head.Height + (_shown + (Hidden > 0 && _capacity > 0 ? 1 : 0)) * _lineHeight));
    }

    protected override Size ArrangeOverride(Size size)
    {
        _head.Arrange(new Rect(0, 0, size.Width, _head.Height));
        _corner?.Arrange(new Rect(Math.Max(0, size.Width - _corner.DesiredSize.Width), 0, _corner.DesiredSize.Width, _head.Height));
        for (int i = 0; i < _shown; i++) _lines[i].Arrange(new Rect(0, _head.Height + i * _lineHeight, size.Width, _lineHeight));
        if (Hidden > 0)
            _more.Arrange(_capacity > 0
                ? new Rect(0, _head.Height + _shown * _lineHeight, size.Width, _lineHeight)
                : new Rect(Math.Max(0, size.Width - _more.DesiredSize.Width), 0, Math.Min(size.Width, _more.DesiredSize.Width), _head.Height));
        return size;
    }
}
