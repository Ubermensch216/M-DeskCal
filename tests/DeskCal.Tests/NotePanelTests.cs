using DeskCal.Core;

namespace DeskCal.Tests;

public class NotePanelTests
{
    // ---- formatting: same cases as M-MobileMemo's MemoTextTests

    [Fact]
    public void ReadsChecklistHighlightAndBold()
    {
        var lines = NoteText.Parse("제주 ==항공권== **금요일**\r\n- [ ] 숙소\n- [X] 렌터카 ==예약==\n== 짝 없음");
        Assert.Equal([NoteLineKind.Text, NoteLineKind.Todo, NoteLineKind.Done, NoteLineKind.Text], lines.Select(l => l.Kind));
        Assert.Equal([new("제주 "), new("항공권", Highlight: true), new(" "), new("금요일", Bold: true)], lines[0].Runs);
        Assert.Equal("숙소", lines[1].Plain);
        Assert.Equal([new("렌터카 "), new("예약", Highlight: true)], lines[2].Runs);
        Assert.Equal([new("== 짝 없음")], lines[3].Runs);
    }

    [Theory]
    [InlineData("====")]
    [InlineData("****")]
    [InlineData("=")]
    [InlineData("a == b")]
    [InlineData(" - [ ] 들여쓴 줄")]
    [InlineData("- [ ]붙은 줄")]
    public void KeepsWhatIsNotAMarkAsItIs(string text)
    {
        var line = Assert.Single(NoteText.Parse(text));
        Assert.Equal(NoteLineKind.Text, line.Kind);
        Assert.Equal([new(text)], line.Runs);
    }

    [Fact]
    public void KeepsEmptyLinesAndAcceptsNull()
    {
        Assert.Equal(["가", "", "나"], NoteText.Parse("가\n\n나").Select(l => l.Plain));
        Assert.Equal("", Assert.Single(NoteText.Parse(null)).Plain);
    }

    [Theory]
    [InlineData(" 장보기 ", "우유", "장보기")]
    [InlineData(" ", "\n- [ ] ==우유== 2개", "우유 2개")]
    [InlineData("", " \n", "제목 없음")]
    public void TitleFallsBackToTheFirstLineWithText(string title, string content, string expected) =>
        Assert.Equal(expected, NoteText.DisplayTitle(title, content));

    // ---- which memos

    [Theory]
    [InlineData("제목", "", true, false, true)]
    [InlineData("", "내용", true, false, true)]
    [InlineData("제목", "내용", false, false, false)]
    [InlineData(" ", "\n", true, false, false)]
    [InlineData("제목", "내용", true, true, false)]
    public void ShowsPinnedMemosWithTextThatAreNotDeleted(string title, string content, bool pinned, bool deleted, bool shown) =>
        Assert.Equal(shown, NotePanel.Shows(new Note("n", title, content, null, 0, 1, 1, deleted, Pinned: pinned)));

    // ---- height, colours

    [Theory]
    [InlineData(15, 1, 32)]     // the default size: a fifth less than the 40 it was
    [InlineData(15, 2, 39)]
    [InlineData(8, 1, 32)]
    [InlineData(18, 1, 32)]
    [InlineData(24, 1, 36)]     // grows only when the text needs it
    [InlineData(30, 2, 81)]
    public void NoteIsAsHighAsItsTitleNeeds(double calendarFont, int lines, double height) =>
        Assert.Equal(height, NotePanel.NoteHeight(NotePanel.TitleSize(calendarFont), lines));

    private static readonly Rgb[] Stored = [new(0xFF, 0x6B, 0x6B), new(0xFF, 0xA9, 0x4D), new(0xFF, 0xE0, 0x66), new(0x69, 0xDB, 0x7C), new(0x74, 0xC0, 0xFC), new(0xB1, 0x97, 0xFC)];
    private static readonly Rgb[] Papers = [NotePanel.Paper(null), .. Stored.Select(c => NotePanel.Paper(c))];

    [Fact]
    public void PaperIsTonedDownAndStillTellsTheColoursApart()
    {
        static int Max(Rgb c) => Math.Max(c.R, Math.Max(c.G, c.B));
        static int Spread(Rgb c) => Max(c) - Math.Min(c.R, Math.Min(c.G, c.B));
        static int Apart(Rgb a, Rgb b) => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);
        foreach (var c in Stored)
        {
            var phone = c.Over(new(255, 255, 255), 0.38);      // M-MobileMemo's paper, as it was here before
            Assert.True(Spread(NotePanel.Paper(c)) < Spread(phone) && Max(NotePanel.Paper(c)) < Max(phone) - 40, $"{c}");
        }
        for (int i = 0; i < Papers.Length; i++)
            for (int j = 0; j < i; j++) Assert.True(Apart(Papers[i], Papers[j]) >= 25, $"{Papers[i]} {Papers[j]}");
    }

    [Fact]
    public void InkIsReadableAtEveryOpacityOnEveryGrey()
    {
        for (int grey = 0; grey < 256; grey += 5)
            for (int pct = 0; pct <= 100; pct += 5)
            {
                var behind = new Rgb((byte)grey, (byte)grey, (byte)grey);
                var ink = NotePanel.Ink(behind, pct / 100.0);
                foreach (var paper in Papers) Assert.True(paper.Over(behind, pct / 100.0).Contrast(ink) >= 3.5, $"{paper} {pct}% on {grey}");
            }
        Assert.Equal(NotePanel.LightInk, NotePanel.Ink(new(0x10, 0x18, 0x20), 0));       // no paper on the dark calendar
        Assert.Equal(NotePanel.DarkInk, NotePanel.Ink(new(0x10, 0x18, 0x20), 0.85));     // the default paper on it
    }

    // ---- placement (120 wide, at least 72)

    private static readonly PixelRect Main = new(0, 0, 1920, 1032);
    private static readonly PixelRect Above = new(151, -1080, 1920, 1032);
    private static PixelRect? Place(PixelRect board, params PixelRect[] screens) => NotePanel.Place(board, 120, 72, screens);

    [Fact]
    public void SitsLeftOfTheBoardAtItsHeight() =>
        Assert.Equal(new PixelRect(180, 50, 120, 800), Place(new(300, 50, 1400, 800), Main));

    [Fact]
    public void NarrowsWhenTheLeftIsTight()
    {
        Assert.Equal(new PixelRect(0, 0, 90, 800), Place(new(90, 0, 1400, 800), Main));
        Assert.Equal(new PixelRect(0, 0, 72, 800), Place(new(72, 0, 1400, 800), Main));
    }

    [Fact]
    public void GoesRightWhenTheLeftHasNoRoomAndNowhereWhenNeitherSideHas()
    {
        Assert.Equal(new PixelRect(1471, 0, 120, 800), Place(new(71, 0, 1400, 800), Main));
        Assert.Null(Place(new(0, 0, 1920, 1032), Main));
        Assert.Null(Place(new(-20000, 0, 640, 480), Main));
        Assert.Null(Place(new(300, 0, 640, 480)));
    }

    [Fact]
    public void UsesTheMonitorTheBoardIsOn()
    {
        Assert.Equal(new PixelRect(496, -1080, 120, 1047), Place(new(616, -1080, 1300, 1047), Main, Above));
        // at the left edge of the right-hand monitor: does not spill onto the monitor next to it
        var second = new PixelRect(1920, 0, 1920, 1032);
        Assert.Equal(new PixelRect(3320, 0, 120, 800), Place(new(1920, 0, 1400, 800), Main, second));
    }
}
