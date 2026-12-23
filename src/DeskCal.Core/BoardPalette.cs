namespace DeskCal.Core;

/// <summary>
/// The board's colours, worked out from the settings: the quieter text, and the marks in a version for a dark and for a light board.
/// A colour the user chose is used as it is; only the ones still at a default change with the board.
/// </summary>
public sealed record BoardPalette(Rgb Text, Rgb Panel, bool IsLight)
{
    /// <summary>Second-rank text (lunar dates, finished lines): a solid colour, so it does not fade away on a bright wallpaper.</summary>
    public Rgb Muted => Text.Over(Panel, 0.82);

    public required Rgb OffDay { get; init; }
    /// <summary>Saturdays: blue, unless the user chose a colour for the days off, which then holds for all of them.</summary>
    public required Rgb Saturday { get; init; }
    public required Rgb Holiday { get; init; }
    public required Rgb Term { get; init; }
    public Rgb Festival => IsLight ? new(0x7A, 0x52, 0x00) : new(0xFF, 0xD2, 0x7F);
    public Rgb Link => IsLight ? new(0x1F, 0x4F, 0xA8) : new(0xA9, 0xCB, 0xFF);
    public Rgb Good => IsLight ? new(0x26, 0x5C, 0x31) : new(0x6E, 0xE7, 0xB7);
    public Rgb Warn => IsLight ? new(0x7A, 0x52, 0x00) : new(0xFB, 0xBF, 0x24);
    public Rgb Bad => IsLight ? new(0xA3, 0x24, 0x1D) : new(0xFC, 0xA5, 0xA5);
    /// <summary>The ring around what has the keyboard's focus.</summary>
    public Rgb Focus => IsLight ? new(0xB4, 0x53, 0x09) : new(0xFF, 0xD8, 0x4D);
    /// <summary>The outline of today's cell.</summary>
    public Rgb TodayLine => IsLight ? Today : new(0x6A, 0xA5, 0xFF);
    /// <summary>The fill behind today's number, under white text on any board.</summary>
    public static readonly Rgb Today = new(0x25, 0x63, 0xEB);

    // every value these settings have had as a default: a board saved with one of them was not coloured by hand
    private static readonly string[] OffDayDefaults = ["#FF7A7A", "#FF9E9E"], HolidayDefaults = ["#FF6B6B", "#FF9E9E"], TermDefaults = ["#8FD694", "#A6E3A9"];

    /// <param name="parse">Reads a stored colour; null when it is not one.</param>
    public static BoardPalette For(BoardSettings s, Func<string, Rgb?> parse)
    {
        var text = parse(s.TextColor) ?? NotePanel.LightInk;
        bool light = text.Contrast(NotePanel.DarkInk) < text.Contrast(NotePanel.LightInk);
        var offDay = Pick(s.OffDayColor, OffDayDefaults, new(0xA3, 0x24, 0x1D));
        return new(text, parse(s.BackgroundColor) ?? new(0x0E, 0x16, 0x21), light)
        {
            OffDay = offDay,
            Saturday = !OffDayDefaults.Contains(s.OffDayColor, StringComparer.OrdinalIgnoreCase) ? offDay : light ? new(0x1F, 0x4F, 0xA8) : new(0x9C, 0xC4, 0xFF),
            Holiday = Pick(s.HolidayColor, HolidayDefaults, new(0xA3, 0x24, 0x1D)),
            Term = Pick(s.TermColor, TermDefaults, new(0x26, 0x5C, 0x31)),
        };

        Rgb Pick(string stored, string[] defaults, Rgb onLight) =>
            light && defaults.Contains(stored, StringComparer.OrdinalIgnoreCase) ? onLight : parse(stored) ?? text;
    }

    /// <summary>What the text lies on: the panel, at the default opacity at least, over a wallpaper of the opposite brightness.</summary>
    public Rgb Behind(double opacity) => Panel.Over(IsLight ? new(0x30, 0x30, 0x30) : new(0xD8, 0xD8, 0xD8), Math.Max(opacity, 0.8));

    /// <summary>How much more of the panel's colour (0-0.7) must lie right behind the text when the panel itself lets a wallpaper of the opposite brightness through.</summary>
    public double Backing(double opacity) => PhotoShade(Panel.Over(IsLight ? new(0x30, 0x30, 0x30) : new(0xD8, 0xD8, 0xD8), opacity));

    /// <summary>A small coloured mark (the ring of a to-do), moved towards the text colour until it stands out at 3 : 1.</summary>
    public Rgb Mark(Rgb color, double opacity)
    {
        var behind = Behind(opacity);
        for (int i = 0; i < 10; i++)
            if (Text.Over(color, i / 10.0) is var c && c.Contrast(behind) >= 3.2) return c;
        return Text;
    }

    /// <summary>How much of the panel's colour (0-0.7) must cover a photo whose hardest part looks like <paramref name="hardest"/> for the quieter text to stay readable.</summary>
    public double PhotoShade(Rgb hardest)
    {
        for (double a = 0; a < 0.7; a += 0.05)
            if (Muted.Contrast(Panel.Over(hardest, a)) >= 4.5) return Math.Round(a, 2);
        return 0.7;
    }
}
