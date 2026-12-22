using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using DeskCal.Core;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;

namespace DeskCal.App;

/// <summary>
/// The memo panel: one more column of the calendar, on the calendar's own background, with small sticky notes showing the titles, the text in
/// a tooltip, and the whole memo unfolded on a click. Read only. <see cref="MainWindow"/> decides the side and the width.
/// </summary>
internal sealed class NotePanelView : Border
{
    /// <summary>Width in device-independent pixels, and the narrowest it may get when there is little room beside the calendar.</summary>
    public const double FullWidth = 120, NarrowestWidth = 88;

    /// <summary>Shared with the calendar's weekday row, so the notes start level with the first week.</summary>
    public const string WeekdayRow = "Weekdays";

    // M-MobileMemo's light colours (its Ui.cs), so a memo looks the same on both
    private static readonly SolidColorBrush Ink = Hex("#1C1E1C"), Muted = Hex("#5E635C"), Mark = Hex("#FFE680"), Accent = Hex("#1F7A45"), Line = Hex("#DADDD6");

    private readonly StackPanel _stack = new();
    private readonly Popup _popup = new() { AllowsTransparency = true, Placement = PlacementMode.Relative, StaysOpen = true };
    private IReadOnlyList<Note> _notes = [];
    private BoardSettings _settings = new();

    private readonly TextBlock _header = new() { Text = "메모", Opacity = 0.72, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 6) };
    private readonly Border _rule = new() { Height = 1, VerticalAlignment = VerticalAlignment.Bottom };

    public NotePanelView()
    {
        Background = Brushes.Transparent;                    // the gaps take the wheel too
        MouseWheel += (_, e) => e.Handled = true;            // over the notes the wheel never turns the month
        Scroller.Content = _stack;
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, SharedSizeGroup = "Title" });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, SharedSizeGroup = WeekdayRow });
        grid.RowDefinitions.Add(new RowDefinition());
        foreach (var (e, row) in new (UIElement, int)[] { (_header, 1), (_rule, 1), (Scroller, 2) }) { Grid.SetRow(e, row); grid.Children.Add(e); }
        Child = grid;
    }

    internal ScrollViewer Scroller { get; } = new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false,
    };

    /// <summary>Take this much width on the left or right of the calendar (0 and 0: disappear). The calendar's own padding is the gap between them.</summary>
    internal void PlaceAt(double left, double right)
    {
        double width = left + right;
        if (width == 0) CloseNote();
        Visibility = width > 0 ? Visibility.Visible : Visibility.Collapsed;
        Width = width;
        Grid.SetColumn(this, right > 0 ? 2 : 0);
        Padding = right > 0 ? new Thickness(0, 10, 12, 12) : new Thickness(12, 10, 0, 12);      // the calendar's, without its side
    }

    internal bool HasNotes => _notes.Count > 0;

    /// <summary>The unfolded memo, if any.</summary>
    internal string? OpenNoteId { get; private set; }

    /// <summary>Show these memos. Does nothing when neither they nor the settings changed.</summary>
    internal void SetNotes(IReadOnlyList<Note> notes, BoardSettings settings)
    {
        if (_settings == settings && _notes.SequenceEqual(notes)) return;
        (_notes, _settings) = (notes, settings);
        _stack.Children.Clear();
        foreach (var n in notes) _stack.Children.Add(MakeNote(n));
        // the calendar's own weekday header and hairline, for a column of memos
        var text = UiColors.Parse(settings.TextColor, Colors.White);
        _header.Foreground = UiColors.Frozen(text);
        _header.FontFamily = new FontFamily(settings.FontFamily);
        _header.FontSize = Math.Max(9, settings.FontSize - 2);
        text.A = 0x22;
        _rule.Background = UiColors.Frozen(text);
        _rule.Margin = new Thickness(settings.CellGap / 2.0, 0, settings.CellGap / 2.0, 0);
        _stack.Margin = new Thickness(settings.CellGap / 2.0 + 1, settings.CellGap / 2.0 + 2, settings.CellGap / 2.0 + 3, 0);    // room for the notes' shadows
        if (OpenNoteId is not { } id) return;
        if (_stack.Children.OfType<Border>().FirstOrDefault(b => ((Note)b.Tag).Id == id) is { } still) OpenNote(still);
        else CloseNote();
    }

    private Border MakeNote(Note n)
    {
        string title = NoteText.DisplayTitle(n.Title, n.Content);
        double size = Math.Max(9, _settings.FontSize - 2);
        var paper = Paper(n.Color);
        paper.A = (byte)Math.Round(0.84 * 255);    // the calendar shows through a little, so the notes do not outshine it; still the phone's hues, and readable
        var tip = new ToolTip { Background = UiColors.Frozen(Paper(n.Color)), BorderBrush = Line, Padding = new Thickness(12, 9, 12, 10) };
        var note = new Border
        {
            Tag = n, Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 0, 7), Padding = new Thickness(8, 6, 7, 7), MinHeight = 40,
            Background = UiColors.Frozen(paper), BorderBrush = Line, BorderThickness = new Thickness(n.Color is null ? 1 : 0),
            CornerRadius = new CornerRadius(2, 2, 8, 2), ToolTip = tip,
            Effect = new DropShadowEffect { BlurRadius = 5, ShadowDepth = 1.5, Opacity = 0.35 },      // stuck on the calendar, just lifted at the edge
            Child = new TextBlock
            {
                Text = title, Foreground = Ink, FontFamily = new FontFamily(_settings.FontFamily), FontSize = size, FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
                MaxHeight = size * 2.9,      // two lines
            },
        };
        AutomationProperties.SetName(note, title);
        note.ToolTipOpening += (_, e) =>
        {
            if (OpenNoteId == n.Id) e.Handled = true;      // already unfolded
            else tip.Content = TipContent(n);
        };
        note.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (OpenNoteId == n.Id) CloseNote(); else OpenNote(note);
        };
        return note;
    }

    private void OpenNote(Border note)
    {
        var n = (Note)note.Tag;
        OpenNoteId = n.Id;
        _popup.Child = Unfolded(n);
        _popup.PlacementTarget = note;
        _popup.IsOpen = true;
    }

    internal void CloseNote() { OpenNoteId = null; _popup.IsOpen = false; _popup.Child = null; }

    /// <summary>A click in the window: folds the memo unless it was on the unfolded memo itself or on a note (which folds or replaces it).</summary>
    internal void CloseIfOutside(DependencyObject? clicked)
    {
        if (OpenNoteId is null || _popup.Child is { IsMouseOver: true }) return;
        for (var d = clicked; d is not null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is Border { Tag: Note }) return;
        CloseNote();
    }

    /// <summary>The tooltip: the title and the first lines.</summary>
    internal FrameworkElement TipContent(Note n)
    {
        const int maxLines = 14;
        var lines = NoteText.Parse(n.Content);
        var body = Body(n, lines.Take(maxLines), _settings.FontSize - 2);
        if (lines.Count > maxLines) body.Children.Add(new TextBlock { Text = "…", Foreground = Muted });
        body.MaxWidth = 300; body.MaxHeight = 380; body.ClipToBounds = true;
        return body;
    }

    /// <summary>The whole memo, scrolling when it is long.</summary>
    internal FrameworkElement Unfolded(Note n)
    {
        var sheet = new Border
        {
            Width = 320, Margin = new Thickness(0, 0, 14, 14), Background = UiColors.Frozen(Paper(n.Color)), BorderBrush = Line,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3, 3, 14, 3),
            Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 3, Opacity = 0.45 },
            Child = new ScrollViewer
            {
                MaxHeight = 520, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false,
                Padding = new Thickness(16, 13, 14, 15), Content = Body(n, NoteText.Parse(n.Content), _settings.FontSize),
            },
        };
        // a popup's events go on to the note under it: a click inside must not fold it, nor the wheel move the panel
        sheet.MouseDown += (_, e) => e.Handled = true;
        sheet.MouseWheel += (_, e) => e.Handled = true;
        return sheet;
    }

    private StackPanel Body(Note n, IEnumerable<NoteLine> lines, double size)
    {
        size = Math.Max(9, size);
        var body = new StackPanel();
        TextElement.SetFontFamily(body, new FontFamily(_settings.FontFamily));
        TextElement.SetFontSize(body, size);
        if (n.Title.Trim() is { Length: > 0 } title)
            body.Children.Add(new TextBlock { Text = title, FontSize = size + 2, FontWeight = FontWeights.Bold, Foreground = Ink, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
        if (string.IsNullOrWhiteSpace(n.Content)) return body;
        foreach (var line in lines)
        {
            bool done = line.Kind == NoteLineKind.Done;
            var text = new TextBlock { Foreground = done ? Muted : Ink, TextWrapping = TextWrapping.Wrap, MinHeight = size * 1.35 };
            foreach (var run in line.Runs)
                text.Inlines.Add(new Run(run.Text)
                {
                    FontWeight = run.Bold ? FontWeights.Bold : FontWeights.Normal, Background = run.Highlight ? Mark : null,
                    TextDecorations = done ? TextDecorations.Strikethrough : null,
                });
            if (line.Kind == NoteLineKind.Text) { body.Children.Add(text); continue; }
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var box = CheckBox(done, size);
            DockPanel.SetDock(box, Dock.Left);
            row.Children.Add(box);
            row.Children.Add(text);
            body.Children.Add(row);
        }
        return body;
    }

    private static Border CheckBox(bool done, double size) => new()
    {
        Width = size, Height = size, Margin = new Thickness(0, size * 0.2, 8, 0), VerticalAlignment = VerticalAlignment.Top,
        CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1.5), BorderBrush = done ? Accent : Muted, Background = done ? Accent : null,
        Child = done ? new System.Windows.Shapes.Path { Data = Geometry.Parse("M2,5 L4.5,7.5 L9,2.5"), Stroke = Brushes.White, StrokeThickness = 1.6, Stretch = Stretch.Uniform, Margin = new Thickness(1.5) } : null,
    };

    /// <summary>M-MobileMemo's card colour: the memo's colour washed out over white.</summary>
    private static Color Paper(string? hex)
    {
        if (UiColors.TryParse(hex) is not { } c) return Colors.White;
        static byte Mix(byte b) => (byte)Math.Round(255 + (b - 255) * 0.38);
        return Color.FromRgb(Mix(c.R), Mix(c.G), Mix(c.B));
    }

    private static SolidColorBrush Hex(string hex) => UiColors.Frozen(UiColors.Parse(hex, Colors.Gray));

    /// <summary>Dev aid: click the memo at this position through its real handler.</summary>
    internal void DevClick(int index) =>
        _stack.Children[index].RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = MouseLeftButtonDownEvent });
}
