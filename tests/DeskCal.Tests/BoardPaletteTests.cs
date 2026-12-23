using System.Globalization;
using DeskCal.Core;
using DeskCal.Data;

namespace DeskCal.Tests;

public class BoardPaletteTests
{
    internal static Rgb? Parse(string hex) =>
        hex.Length == 7 && int.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, null, out int v) ? new((byte)(v >> 16), (byte)(v >> 8), (byte)v) : null;

    private static BoardPalette For(BoardSettings s) => BoardPalette.For(s, Parse);

    private static readonly BoardSettings LightBoard = new() { BackgroundColor = "#F7F7F5", TextColor = "#22262B", BackgroundOpacity = 0.85 };

    // the mean of a dark, a bright and a bright-spotted wallpaper
    public static TheoryData<bool, byte> Boards => new() { { false, 0x18 }, { false, 0xD8 }, { false, 0xE6 }, { true, 0x18 }, { true, 0xD8 } };

    [Theory, MemberData(nameof(Boards))]
    public void Every_text_colour_is_readable_at_the_default_opacity(bool light, byte wall)
    {
        var s = light ? LightBoard : new BoardSettings();
        var p = For(s);
        var behind = p.Panel.Over(new(wall, wall, wall), s.BackgroundOpacity);
        foreach (var (name, c) in new[] { ("text", p.Text), ("muted", p.Muted), ("off", p.OffDay), ("saturday", p.Saturday), ("holiday", p.Holiday), ("term", p.Term), ("festival", p.Festival), ("link", p.Link), ("good", p.Good), ("warn", p.Warn), ("bad", p.Bad) })
            Assert.True(c.Contrast(behind) >= 4.5, $"{name} {c}: {c.Contrast(behind):0.00}");
        Assert.True(p.TodayLine.Contrast(behind) >= 3, $"today {p.TodayLine.Contrast(behind):0.00}");
        Assert.True(p.Focus.Contrast(behind) >= 3, $"focus {p.Focus.Contrast(behind):0.00}");
        Assert.True(new Rgb(255, 255, 255).Contrast(BoardPalette.Today) >= 4.5);
    }

    [Theory]
    [InlineData(0), InlineData(0.2), InlineData(0.4), InlineData(0.6), InlineData(1)]
    public void The_backing_keeps_the_quieter_text_readable_on_a_clear_board(double opacity)
    {
        foreach (var (p, wall) in new[] { (For(new()), new Rgb(0xD8, 0xD8, 0xD8)), (For(LightBoard), new Rgb(0x30, 0x30, 0x30)) })
        {
            var behind = p.Panel.Over(p.Panel.Over(wall, opacity), p.Backing(opacity));
            Assert.True(p.Muted.Contrast(behind) >= 4.45, $"{p.Muted.Contrast(behind):0.00}");
        }
        Assert.Equal(0, For(new()).Backing(1));
        Assert.Equal(0, For(new()).Backing(new BoardSettings().BackgroundOpacity));
    }

    [Fact]
    public void Colours_the_user_chose_are_never_replaced()
    {
        var p = For(LightBoard with { OffDayColor = "#FF0000", HolidayColor = "#00AA00", TermColor = "#123456" });
        Assert.Equal((new Rgb(0xFF, 0, 0), new Rgb(0, 0xAA, 0), new Rgb(0x12, 0x34, 0x56)), (p.OffDay, p.Holiday, p.Term));
        Assert.Equal(p.OffDay, p.Saturday);
        p = For(new BoardSettings { OffDayColor = "#FF7A7A", TermColor = "nonsense" });       // an old default on a dark board stays what was saved
        Assert.Equal((new Rgb(0xFF, 0x7A, 0x7A), p.Text), (p.OffDay, p.Term));
    }

    [Theory]
    [InlineData("#3B82F6"), InlineData("#A855F7"), InlineData("#22C55E"), InlineData("#101820"), InlineData("#FFE066")]
    public void Marks_stand_out_and_keep_the_topic_colour_when_it_already_does(string hex)
    {
        foreach (var s in new[] { new BoardSettings(), LightBoard })
        {
            var p = For(s);
            var c = Parse(hex)!.Value;
            Assert.True(p.Mark(c, s.BackgroundOpacity).Contrast(p.Behind(s.BackgroundOpacity)) >= 3);
            if (c.Contrast(p.Behind(s.BackgroundOpacity)) >= 3.2) Assert.Equal(c, p.Mark(c, s.BackgroundOpacity));
        }
    }

    [Fact]
    public void A_photo_is_covered_only_as_much_as_the_text_needs()
    {
        var p = For(new BoardSettings());
        Assert.Equal(0, p.PhotoShade(new(0x20, 0x30, 0x40)));
        double gray = p.PhotoShade(new(0x80, 0x80, 0x80)), white = p.PhotoShade(new(0xFF, 0xFF, 0xFF));
        Assert.True(0 < gray && gray < white && white <= 0.7, $"{gray} {white}");
        Assert.True(p.Text.Contrast(p.Panel.Over(new(0xE6, 0xE6, 0xE6), p.PhotoShade(new(0xE6, 0xE6, 0xE6)))) >= 4.5);
    }

    [Fact]
    public void New_defaults_do_not_touch_what_was_saved()
    {
        using var f = new DbFixture();
        var store = new BoardSettingsStore(f.Settings);
        var old = new BoardSettings { BackgroundOpacity = 0.6, TextColor = "#FFFFFF", BackgroundColor = "#101820", OffDayColor = "#FF7A7A" };
        store.Save(old);
        Assert.Equal(old, store.Load());
        store.ResetToDefaults();
        Assert.Equal(0.8, store.Load().BackgroundOpacity);
    }
}
