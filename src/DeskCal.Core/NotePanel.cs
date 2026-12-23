namespace DeskCal.Core;

/// <summary>An opaque colour, for working out what a sticky note looks like on its background.</summary>
public readonly record struct Rgb(byte R, byte G, byte B)
{
    /// <summary>This colour painted with an opacity of 0-1 over another.</summary>
    public Rgb Over(Rgb under, double opacity)
    {
        return new(Mix(R, under.R), Mix(G, under.G), Mix(B, under.B));
        byte Mix(byte top, byte bottom) => (byte)Math.Round(bottom + (top - bottom) * opacity);
    }

    /// <summary>WCAG contrast ratio, 1-21.</summary>
    public double Contrast(Rgb other)
    {
        double a = Luminance, b = other.Luminance;
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private double Luminance
    {
        get
        {
            return 0.2126 * Linear(R) + 0.7152 * Linear(G) + 0.0722 * Linear(B);
            static double Linear(byte v) => v / 255.0 is var c && c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
    }
}

/// <summary>The memo panel beside the calendar board: which memos it shows, where it goes, and the notes' colours and height.</summary>
public static class NotePanel
{
    /// <summary>The one place that decides whether a memo is on the panel: pinned (here or on the phone), with something to read.</summary>
    public static bool Shows(Note n) => n.Pinned && !n.Deleted && !string.IsNullOrWhiteSpace(n.Title + n.Content);

    /// <summary>The paper of a memo: its colour (white-grey without one) toned down with grey. Only for showing; the stored colour stays.</summary>
    public static Rgb Paper(Rgb? color) => color is { } c ? c.Over(new(0xA8, 0xA8, 0xA4), 0.32) : new(0xC8, 0xC8, 0xC3);

    /// <summary>
    /// The titles' ink, white or near-black, for paper of this opacity on this background. One for all notes, or it would switch from note
    /// to note on the middle tones: white as long as it stands out at 3.5 : 1 on the lightest paper, the one without a colour.
    /// </summary>
    public static Rgb Ink(Rgb behind, double opacity) => Paper(null).Over(behind, opacity).Contrast(LightInk) >= 3.5 ? LightInk : DarkInk;

    public static readonly Rgb DarkInk = new(0x04, 0x05, 0x04), LightInk = new(0xFF, 0xFF, 0xFF);

    /// <summary>The size of the events' text in the day cells, and so of the notes' titles, for the calendar's font size.</summary>
    public static double TitleSize(double calendarFontSize) => Math.Max(9, calendarFontSize - 2);

    /// <summary>The smallest text on the calendar: lunar dates and the names of days.</summary>
    public static double SmallSize(double calendarFontSize) => Math.Max(9, calendarFontSize - 4);

    /// <summary>The space above and below a note's title.</summary>
    public const double TitleTop = 4, TitleBottom = 5;

    /// <summary>The height of one line of a note's title.</summary>
    public static double TitleLine(double fontSize) => Math.Ceiling(fontSize * 1.35);

    /// <summary>The height of a note with this many title lines: 32, and more only when the text needs it.</summary>
    public static double NoteHeight(double fontSize, int lines) => Math.Max(32, TitleTop + lines * TitleLine(fontSize) + TitleBottom);

    /// <summary>
    /// The panel's rectangle: left of the board, as tall as the board, on the monitor the board's left edge is on. Narrower (down to
    /// <paramref name="minWidth"/>) when there is less room, on the right side when the left has none, null when neither side fits.
    /// The board itself is never moved or resized.
    /// </summary>
    public static PixelRect? Place(PixelRect board, int width, int minWidth, IReadOnlyList<PixelRect> screens)
    {
        int right = board.X + board.Width;
        if (ScreenAt(board.X) is { } l && Math.Min(width, board.X - l.X) is var lw && lw >= minWidth)
            return new(board.X - lw, board.Y, lw, board.Height);
        if (ScreenAt(right - 1) is { } r && Math.Min(width, r.X + r.Width - right) is var rw && rw >= minWidth)
            return new(right, board.Y, rw, board.Height);
        return null;

        // of the monitors that contain this x, the one sharing the most height with the board
        PixelRect? ScreenAt(int x) => screens
            .Where(s => x >= s.X && x < s.X + s.Width && Overlap(s) > 0)
            .OrderByDescending(Overlap).Select(s => (PixelRect?)s).FirstOrDefault();

        int Overlap(PixelRect s) => Math.Min(board.Y + board.Height, s.Y + s.Height) - Math.Max(board.Y, s.Y);
    }
}
