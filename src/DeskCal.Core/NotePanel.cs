namespace DeskCal.Core;

/// <summary>The memo panel beside the calendar board: which memos it shows and where it goes.</summary>
public static class NotePanel
{
    /// <summary>The one place that decides whether a memo is on the panel.</summary>
    // shortcut: every memo with any text is shown, until Note.Pinned exists (schema v13); then add "&& n.Pinned" here
    public static bool Shows(Note n) => !n.Deleted && !string.IsNullOrWhiteSpace(n.Title + n.Content);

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
