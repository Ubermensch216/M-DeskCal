using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using DeskCal.Core;

namespace DeskCal.App;

/// <summary>
/// Opacity rules that soften completed entries and past calendar days so remaining events,
/// upcoming schedules, and overdue unfinished to-dos stand out at a glance.
/// </summary>
internal static class CellVisualTone
{
    public const double DoneOpacityDark = 0.48;
    public const double DoneOpacityLight = 0.54;
    public const double PastEventOpacityDark = 0.56;
    public const double PastEventOpacityLight = 0.62;
    public const double PastHeadOpacityDark = 0.58;
    public const double PastHeadOpacityLight = 0.64;
    public const double PastJournalOpacityDark = 0.60;
    public const double PastJournalOpacityLight = 0.66;
    public const double OtherMonthOpacity = 0.42;
    public const double OtherMonthDoneOpacity = 0.72;

    public static double EventOpacity(bool done, bool isPast, bool isLight, bool inAnchorMonth = true)
    {
        if (!inAnchorMonth) return done ? OtherMonthDoneOpacity : 1.0;
        if (done) return isLight ? DoneOpacityLight : DoneOpacityDark;
        if (isPast) return isLight ? PastEventOpacityLight : PastEventOpacityDark;
        return 1.0;
    }

    public static double ItemOpacity(bool done, bool isJournal, bool isPast, bool isLight, bool inAnchorMonth = true)
    {
        if (!inAnchorMonth) return done ? OtherMonthDoneOpacity : 1.0;
        if (done) return isLight ? DoneOpacityLight : DoneOpacityDark;
        if (isJournal && isPast) return isLight ? PastJournalOpacityLight : PastJournalOpacityDark;
        // Unfinished to-dos stay at full opacity even on past days so overdue items stand out immediately.
        return 1.0;
    }

    public static double HeadOpacity(bool isPast, bool isLight, bool inAnchorMonth = true)
    {
        if (!inAnchorMonth || !isPast) return 1.0;
        return isLight ? PastHeadOpacityLight : PastHeadOpacityDark;
    }

    public static double MoreLinkOpacity(bool isPast, bool hasOpenTodo, bool isLight, bool inAnchorMonth = true)
    {
        if (!inAnchorMonth || !isPast || hasOpenTodo) return 1.0;
        return isLight ? PastHeadOpacityLight : PastHeadOpacityDark;
    }
}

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
        set { if (_taken != value) { _taken = value; if (IsMeasureValid) InvalidateMeasure(); } }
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

/// <summary>A border that a screen reader can see and that can take the keyboard's focus; its name is <see cref="AutomationProperties.NameProperty"/>.</summary>
internal sealed class NamedBorder : Border
{
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(NamedBorder owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.DataItem;
        protected override string GetClassNameCore() => nameof(NamedBorder);
    }
}

/// <summary>A line's text with small marks at its right end. In a narrow cell the text goes first: the marks are only there when they leave it room to be read.</summary>
internal sealed class MarkedText : Panel
{
    private readonly FrameworkElement _text, _marks;
    private readonly double _least;

    /// <param name="least">The width the text needs, unless it is shorter.</param>
    public MarkedText(FrameworkElement text, FrameworkElement marks, double least)
    {
        (_text, _marks, _least) = (text, marks, least);
        Children.Add(text);
        Children.Add(marks);
    }

    protected override Size MeasureOverride(Size available)
    {
        _marks.Measure(new Size(double.PositiveInfinity, available.Height));
        _text.Measure(new Size(double.PositiveInfinity, available.Height));
        bool room = available.Width - _marks.DesiredSize.Width >= Math.Min(_least, _text.DesiredSize.Width);
        _marks.Visibility = room ? Visibility.Visible : Visibility.Hidden;
        double marks = room ? _marks.DesiredSize.Width : 0;
        _text.Measure(new Size(Math.Max(0, available.Width - marks), available.Height));
        return new Size(Math.Min(available.Width, _text.DesiredSize.Width + marks), Math.Max(_text.DesiredSize.Height, _marks.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size size)
    {
        double marks = _marks.Visibility == Visibility.Visible ? _marks.DesiredSize.Width : 0;
        _text.Arrange(new Rect(0, 0, Math.Max(0, size.Width - marks), size.Height));
        _marks.Arrange(new Rect(Math.Max(0, size.Width - marks), 0, marks, size.Height));
        return size;
    }
}

/// <summary>
/// A day cell: its first line, then the lines of the day in the slots <see cref="WeekPanel"/> gives them. What is left out is counted
/// ("+3개 더"), or beside the day number when there is no room for even one line.
/// </summary>
internal sealed class CellPanel : Panel
{
    private readonly CellHead _head;
    private readonly IReadOnlyList<FrameworkElement> _lines;
    private readonly TextBlock _more;
    private readonly double _lineHeight;
    private WeekFit.Day _fit = new([], 0, -1);

    public CellPanel(CellHead head, IReadOnlyList<FrameworkElement> lines, TextBlock more, double lineHeight)
    {
        (_head, _lines, _more, _lineHeight) = (head, lines, more, lineHeight);
        Children.Add(head);
        foreach (var l in lines) Children.Add(l);
        Children.Add(more);
    }

    /// <summary>The number of lines the day has of its own, without the bars.</summary>
    internal int LineCount => _lines.Count;

    /// <summary>The number of lines left out, bars included.</summary>
    internal int Hidden => _fit.Hidden;

    internal void Use(WeekFit.Day fit)
    {
        _fit = fit;
        if (IsMeasureValid) InvalidateMeasure();
        InvalidateVisual();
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

    private bool MoreAbove => Hidden > 0 && _fit.MoreSlot < 0;

    protected override Size MeasureOverride(Size available)
    {
        // Hidden, not Collapsed: changing to that while measuring would start another measure
        for (int i = 0; i < _lines.Count; i++) _lines[i].Visibility = i < _fit.Slots.Length ? Visibility.Visible : Visibility.Hidden;
        _more.Visibility = Hidden > 0 ? Visibility.Visible : Visibility.Hidden;
        var line = new Size(available.Width, _lineHeight);
        if (Hidden > 0)
        {
            _more.Text = MoreAbove ? $"+{Hidden}" : $"+{Hidden}개 더";
            _more.Measure(line);
        }
        if (_corner is not null)
        {
            _corner.Visibility = MoreAbove ? Visibility.Hidden : Visibility.Visible;
            _corner.Measure(new Size(available.Width, _head.Height));
        }
        _head.Taken = MoreAbove ? _more.DesiredSize.Width : _corner?.DesiredSize.Width ?? 0;
        _head.Measure(available);
        for (int i = 0; i < _fit.Slots.Length; i++) _lines[i].Measure(line);
        return new Size(0, Math.Min(available.Height, _head.Height + _fit.Rows * _lineHeight));
    }

    /// <summary>The background only lies behind the text, not in the empty part of the cell.</summary>
    protected override void OnRender(DrawingContext dc)
    {
        if (Background is not null) dc.DrawRoundedRectangle(Background, null, new Rect(0, 0, ActualWidth, Math.Min(ActualHeight, _head.Height + _fit.Rows * _lineHeight + 2)), 5, 5);
    }

    protected override Size ArrangeOverride(Size size)
    {
        Rect Slot(int i) => new(0, _head.Height + i * _lineHeight, size.Width, _lineHeight);
        _head.Arrange(new Rect(0, 0, size.Width, _head.Height));
        _corner?.Arrange(new Rect(Math.Max(0, size.Width - _corner.DesiredSize.Width), 0, _corner.DesiredSize.Width, _head.Height));
        for (int i = 0; i < _fit.Slots.Length; i++) _lines[i].Arrange(Slot(_fit.Slots[i]));
        if (MoreAbove) _more.Arrange(new Rect(Math.Max(0, size.Width - _more.DesiredSize.Width), 0, Math.Min(size.Width, _more.DesiredSize.Width), _head.Height));
        else if (Hidden > 0) _more.Arrange(Slot(_fit.MoreSlot));
        return size;
    }
}

/// <summary>
/// One week: its day cells side by side, and over them a bar for each event of several days. What fits is worked out here, while laying out and
/// for all seven days at once (<see cref="WeekFit"/>), so it is right for any window size, scale and font.
/// </summary>
internal sealed class WeekPanel : Panel
{
    private readonly IReadOnlyList<Border> _cells;
    private readonly IReadOnlyList<(WeekFit.Bar Span, FrameworkElement Element)> _bars;
    private readonly double _inset, _headHeight, _lineHeight;
    private WeekFit.Week? _fit;
    private int _capacity = -1;

    /// <param name="inset">From the edge of a cell's column to what is in the cell: half the gap and the outline.</param>
    public WeekPanel(IReadOnlyList<Border> cells, IReadOnlyList<(WeekFit.Bar Span, FrameworkElement Element)> bars, double inset, double headHeight, double lineHeight)
    {
        (_cells, _bars, _inset, _headHeight, _lineHeight) = (cells, bars, inset, headHeight, lineHeight);
        foreach (var c in cells) Children.Add(c);
        foreach (var (_, e) in bars) Children.Add(e);
    }

    /// <summary>The bars shown, with the columns they cross.</summary>
    internal IEnumerable<(WeekFit.Bar Span, FrameworkElement Element)> ShownBars => _bars.Where((_, i) => _fit?.BarSlots[i] >= 0);

    /// <summary>All bars, shown or not.</summary>
    internal IReadOnlyList<(WeekFit.Bar Span, FrameworkElement Element)> Bars => _bars;

    protected override Size MeasureOverride(Size available)
    {
        int capacity = WeekFit.Capacity(available.Height - 2 * _inset - _headHeight, _lineHeight);
        if (_fit is null || capacity != _capacity)
        {
            _capacity = capacity;
            _fit = WeekFit.Fit([.. _bars.Select(b => b.Span)], [.. _cells.Select(c => (c.Child as CellPanel)?.LineCount ?? 0)], capacity);
            for (int i = 0; i < _cells.Count; i++) (_cells[i].Child as CellPanel)?.Use(_fit.Days[i]);
            for (int i = 0; i < _bars.Count; i++) _bars[i].Element.Visibility = _fit.BarSlots[i] >= 0 ? Visibility.Visible : Visibility.Hidden;
        }
        double width = available.Width / _cells.Count, height = 0;
        foreach (var c in _cells)
        {
            c.Measure(new Size(width, available.Height));
            height = Math.Max(height, c.DesiredSize.Height);
        }
        foreach (var (span, e) in ShownBars) e.Measure(new Size(BarWidth(span, width), _lineHeight));
        return new Size(0, Math.Min(height, available.Height));
    }

    private double BarWidth(WeekFit.Bar span, double column) => Math.Max(0, (span.To - span.From + 1) * column - 2 * _inset);

    protected override Size ArrangeOverride(Size size)
    {
        double width = size.Width / _cells.Count;
        for (int i = 0; i < _cells.Count; i++) _cells[i].Arrange(new Rect(i * width, 0, width, size.Height));
        for (int i = 0; i < _bars.Count; i++)
            if (_fit!.BarSlots[i] is >= 0 and var slot)
                _bars[i].Element.Arrange(new Rect(_bars[i].Span.From * width + _inset, _inset + _headHeight + slot * _lineHeight, BarWidth(_bars[i].Span, width), _lineHeight));
        return size;
    }
}
