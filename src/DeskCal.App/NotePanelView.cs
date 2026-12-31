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
/// a tooltip, the whole memo unfolded on a click, and the memo window on a double-click. Read only. <see cref="MainWindow"/> decides the side and the width.
/// </summary>
internal sealed class NotePanelView : Border
{
    /// <summary>Width in device-independent pixels (notes 204 wide at the default cell gap), and the narrowest it may get when there is little room beside the calendar.</summary>
    public const double FullWidth = 222, NarrowestWidth = 88;

    /// <summary>Shared with the calendar's weekday row, so the notes start level with the first week.</summary>
    public const string WeekdayRow = "Weekdays";

    // M-MobileMemo's light colours (its Ui.cs), the greys and the green darker because the paper is toned down here
    private static readonly SolidColorBrush Ink = Hex("#1C1E1C"), Muted = Hex("#3F443E"), Mark = Hex("#FFE680"), Accent = Hex("#17603A"), Line = Hex("#A9ACA5");

    private readonly StackPanel _stack = new();
    private readonly Popup _popup = new() { AllowsTransparency = true, Placement = PlacementMode.Relative, StaysOpen = true };
    private IReadOnlyList<Note> _notes = [];
    private BoardSettings _settings = new();
    private Rgb _behind;

    private readonly TextBlock _header = new() { Text = "메모", FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(3, 0, 5, 1), Margin = new Thickness(7, 0, 0, 5) };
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

    /// <summary>A memo was double-clicked: open it in the memo window.</summary>
    internal event Action<string>? OpenRequested;

    private (string Id, int At, System.Drawing.Point Where)? _click;

    /// <summary>
    /// Is this click on a memo the second half of a double-click? Not by ClickCount: the first half unfolds the memo over its note, so the
    /// second one lands on another window, where WPF counts from one again. The time is when the user clicked: unfolding may take a while.
    /// </summary>
    private bool IsDoubleClick(string id, int time)
    {
        var at = System.Windows.Forms.Cursor.Position;
        var size = System.Windows.Forms.SystemInformation.DoubleClickSize;
        bool second = _click is { } c && c.Id == id && time - c.At <= System.Windows.Forms.SystemInformation.DoubleClickTime
            && Math.Abs(at.X - c.Where.X) <= size.Width && Math.Abs(at.Y - c.Where.Y) <= size.Height;
        _click = second ? null : (id, time, at);
        return second;
    }

    private void OpenInWindow(string id) { CloseNote(); OpenRequested?.Invoke(id); }

    /// <summary>The unfolded memo, if any.</summary>
    internal string? OpenNoteId { get; private set; }

    private readonly record struct VisualKey(
        string FontFamily, double FontSize, double NoteOpacity, string BackgroundColor, double BackgroundOpacity,
        string TextColor, int CellGap, bool HasSkin);

    private static VisualKey KeyOf(BoardSettings s) =>
        new(s.FontFamily, s.FontSize, s.NoteOpacity, s.BackgroundColor, s.BackgroundOpacity, s.TextColor, s.CellGap, s.SkinFolder.Length > 0);

    private VisualKey? _visualKey;

    /// <summary>
    /// Show these memos on a background that looks like <paramref name="behind"/>. Does nothing when nothing changed.
    /// </summary>
    internal void SetNotes(IReadOnlyList<Note> notes, BoardSettings settings, Rgb behind = default)
    {
        var key = KeyOf(settings);
        if (_visualKey == key && _behind == behind && _notes.SequenceEqual(notes))
        {
            _settings = settings;
            return;
        }
        (_notes, _settings, _visualKey, _behind) = (notes, settings, key, behind);
        _stack.Children.Clear();
        var font = new FontFamily(settings.FontFamily);
        foreach (var n in notes) _stack.Children.Add(MakeNote(n, font));
        // the calendar's own weekday header and hairline, for a column of memos
        var palette = UiColors.Palette(settings);
        _header.Foreground = UiColors.Frozen(palette.Muted);
        _header.Background = settings.SkinFolder.Length > 0 ? null : UiColors.Frozen(palette.Panel, (byte)Math.Round(palette.Backing(settings.BackgroundOpacity) * 255));
        _header.FontFamily = font;
        _header.FontSize = Math.Max(9, settings.FontSize - 2);
        _rule.Background = UiColors.Frozen(palette.Text, 0x22);
        _rule.Margin = new Thickness(settings.CellGap / 2.0, 0, settings.CellGap / 2.0, 0);
        _stack.Margin = new Thickness(settings.CellGap / 2.0 + 1, settings.CellGap / 2.0 + 2, settings.CellGap / 2.0 + 3, 0);    // room for the notes' shadows
        if (OpenNoteId is not { } id) return;
        if (_stack.Children.OfType<Border>().FirstOrDefault(b => ((Note)b.Tag).Id == id) is { } still) OpenNote(still);
        else CloseNote();
    }

    private Border MakeNote(Note n, FontFamily font)
    {
        string title = NoteText.DisplayTitle(n.Title, n.Content);
        double size = NotePanel.TitleSize(_settings.FontSize), opacity = _settings.NoteOpacity;
        var paper = Paper(n.Color);
        var ink = NotePanel.Ink(_behind, opacity);
        var tip = new ToolTip { Background = UiColors.Frozen(paper), BorderBrush = Line, Padding = new Thickness(12, 9, 12, 10) };
        paper.A = (byte)Math.Max(1, Math.Round(opacity * 255));      // at 0 the window would let the mouse through to the desktop
        var note = new NamedBorder
        {
            Tag = n, Focusable = true, Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 0, 7), ToolTip = tip,
            MinHeight = NotePanel.NoteHeight(size, 1), MaxHeight = NotePanel.NoteHeight(size, 2),
            Child = new Grid
            {
                Children =
                {
                    new Border      // the paper, apart from the text: its transparency and shadow are its own
                    {
                        Background = UiColors.Frozen(paper), CornerRadius = new CornerRadius(2, 2, 8, 2),
                        Effect = new DropShadowEffect { BlurRadius = 5, ShadowDepth = 1.5, Opacity = 0.35 },      // stuck on the calendar, just lifted at the edge
                    },
                    new TextBlock
                    {
                        Text = title, Foreground = UiColors.Frozen(Color.FromRgb(ink.R, ink.G, ink.B)), FontFamily = font,
                        FontSize = size, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, NotePanel.TitleTop, 7, NotePanel.TitleBottom),
                        TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
                        LineHeight = NotePanel.TitleLine(size), LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                        // through thin paper a photo or the wallpaper may be both light and dark: an edge of the other ink keeps the text apart from it
                        Effect = opacity >= 0.8 ? null : new DropShadowEffect
                        {
                            BlurRadius = 4, ShadowDepth = 0, Opacity = 0.6, Color = ink == NotePanel.LightInk ? Colors.Black : Colors.White,
                        },
                    },
                },
            },
        };
        AutomationProperties.SetName(note, title);
        note.ToolTipOpening += (_, e) =>
        {
            if (OpenNoteId == n.Id) e.Handled = true;      // already unfolded
            else tip.Content = TipContent(n);
        };
        note.MouseLeftButtonDown += (_, e) => { e.Handled = true; if (IsDoubleClick(n.Id, e.Timestamp)) OpenInWindow(n.Id); else Toggle(); };
        note.KeyDown += (_, e) => { if (e.Key is Key.Enter or Key.Space) { e.Handled = true; Toggle(); } };
        void Toggle() { if (OpenNoteId == n.Id) CloseNote(); else OpenNote(note); }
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
        var body = Body(n, lines.Take(maxLines));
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
                Padding = new Thickness(16, 13, 14, 15), Content = Body(n, NoteText.Parse(n.Content)),
            },
        };
        // a popup's events go on to the note under it: a click inside must not fold it, nor the wheel move the panel
        sheet.MouseDown += (_, e) => { e.Handled = true; if (e.ChangedButton == MouseButton.Left && IsDoubleClick(n.Id, e.Timestamp)) OpenInWindow(n.Id); };
        sheet.MouseWheel += (_, e) => e.Handled = true;
        return sheet;
    }

    private StackPanel Body(Note n, IEnumerable<NoteLine> lines)
    {
        double size = NotePanel.TitleSize(_settings.FontSize);      // the calendar's text, as on the closed note
        var body = new StackPanel();
        TextElement.SetFontFamily(body, new FontFamily(_settings.FontFamily));
        TextElement.SetFontSize(body, size);
        if (n.Title.Trim() is { Length: > 0 } title)
            body.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.Bold, Foreground = Ink, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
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

    private static Color Paper(string? hex)
    {
        var p = NotePanel.Paper(UiColors.TryParse(hex) is { } c ? new Rgb(c.R, c.G, c.B) : null);
        return Color.FromRgb(p.R, p.G, p.B);
    }

    private static SolidColorBrush Hex(string hex) => UiColors.Frozen(UiColors.Parse(hex, Colors.Gray));

    /// <summary>Dev aid: the notes' heights as laid out.</summary>
    internal IReadOnlyList<double> DevHeights => [.. _stack.Children.OfType<Border>().Select(b => b.ActualHeight)];

    /// <summary>Dev aid: the memos shown, in their order.</summary>
    internal IReadOnlyList<string> DevIds => [.. _notes.Select(n => n.Id)];

    /// <summary>Dev aid: how wide the notes are laid out.</summary>
    internal double DevNoteWidth => _stack.Children.OfType<Border>().First().ActualWidth;

    /// <summary>Dev aid: click the memo at this position through its real handler.</summary>
    internal void DevClick(int index, bool soon = false)
    {
        if (!soon) _click = null;      // long after the click before
        _stack.Children[index].RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, _click?.At ?? Environment.TickCount, MouseButton.Left) { RoutedEvent = MouseLeftButtonDownEvent });
    }

    /// <summary>Dev aid: click the unfolded memo, right after the click before.</summary>
    internal void DevClickUnfolded() =>
        _popup.Child.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, _click?.At ?? Environment.TickCount, MouseButton.Left) { RoutedEvent = Mouse.MouseDownEvent });
}
