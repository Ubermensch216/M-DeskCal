using DeskCal.Core;
using DeskCal.Data;

namespace DeskCal.Tests;

/// <summary>The order the user drags the notes into: kept on this device, and never an edit of a note.</summary>
public sealed class NoteOrderTests : IDisposable
{
    private readonly DbFixture _f = new();
    public void Dispose() => _f.Dispose();

    private static string Move(string all, string shown, string moved, int at) =>
        string.Concat(NoteOrder.Rearrange(Ids(all), Ids(shown), Ids(moved), at));
    private static string[] Ids(string s) => [.. s.Select(c => c.ToString())];

    [Theory]
    [InlineData("a", 3, "bcade")]          // down
    [InlineData("d", 1, "adbce")]          // up
    [InlineData("a", 5, "bcdea")]          // to the end
    [InlineData("e", 0, "eabcd")]          // to the top
    [InlineData("b", 1, "abcde")]          // dropped before itself
    [InlineData("b", 2, "abcde")]          // dropped behind itself
    [InlineData("db", 0, "bdace")]         // several, in the order they are listed
    [InlineData("bd", 5, "acebd")]
    [InlineData("bd", 3, "acbd" + "e")]    // dropped between the two: they come together
    [InlineData("a", -1, "abcde")]         // Alt+Up on the first
    [InlineData("e", 6, "abcde")]          // Alt+Down on the last
    [InlineData("", 2, "abcde")]
    [InlineData("abcde", 2, "abcde")]
    public void Moving_in_the_whole_list(string moved, int at, string expected) => Assert.Equal(expected, Move("abcde", "abcde", moved, at));

    [Theory]
    [InlineData("bdf", "f", 0, "afcbedg")]      // the hidden a c e g keep their places
    [InlineData("bdf", "b", 3, "adcfebg")]
    [InlineData("bdf", "bd", 3, "afcbedg")]
    [InlineData("bxd", "b", 3, "adcbefg")]      // x was deleted meanwhile
    [InlineData("x", "x", 0, "abcdefg")]
    public void Moving_in_a_filtered_list_leaves_the_hidden_notes_alone(string shown, string moved, int at, string expected) =>
        Assert.Equal(expected, Move("abcdefg", shown, moved, at));

    private string Add(string title)
    {
        _f.Clock.Advance();
        return _f.Notes.Add(title, "내용").Id;
    }
    private string Titles(NoteOrder order) => string.Concat(order.List().Select(n => n.Title));

    [Fact]
    public void Until_something_moves_the_last_edited_note_is_first()
    {
        var order = new NoteOrder(_f.Settings, _f.Notes);
        string a = Add("a"); string b = Add("b"), c = Add("c");
        Assert.Equal("cba", Titles(order));
        _f.Clock.Advance(); _f.Notes.Update(a, "a", "고침");
        Assert.Equal("acb", Titles(order));
        int told = 0; order.Changed += () => told++;
        Assert.False(order.Move([a, c, b], [c], 1));                 // dropped where it was: still no order of its own
        _f.Clock.Advance(); _f.Notes.Update(b, "b", "고침");
        Assert.Equal("bac", Titles(order));
        Assert.Equal(0, told);
    }

    [Fact]
    public void Moving_in_a_list_that_is_behind_gives_the_order_the_user_saw()
    {
        var order = new NoteOrder(_f.Settings, _f.Notes);
        string a = Add("a"), b = Add("b");
        _f.Clock.Advance(); _f.Notes.Update(a, "a", "고침");           // stored a b, while the window still lists b a
        Assert.False(order.Move([b, a], [a], 2));
        Assert.True(order.Move([b, a], [a], 0));
        _f.Clock.Advance(); _f.Notes.Update(b, "b", "고침");
        Assert.Equal("ab", Titles(order));
    }

    [Fact]
    public void A_moved_order_survives_edits_new_notes_deletions_and_a_restart()
    {
        var order = new NoteOrder(_f.Settings, _f.Notes);
        string a = Add("a"), b = Add("b"), c = Add("c");
        int told = 0; order.Changed += () => told++;
        Assert.True(order.Move([c, b, a], [a], 0));
        Assert.Equal((1, "acb"), (told, Titles(order)));

        _f.Clock.Advance(); _f.Notes.Update(b, "b", "고침"); _f.Notes.SetPinned(c, true);
        order = new NoteOrder(_f.Settings, _f.Notes);
        Assert.Equal("acb", Titles(order));

        string d = Add("d"); Add("e");
        Assert.Equal("edacb", Titles(order));                        // new ones on top
        _f.Clock.Advance(); _f.Notes.Update(d, "d", "고침");
        Assert.Equal("edacb", Titles(order));                        // and they stay there too

        _f.Notes.SoftDelete(c);
        Assert.Equal("edab", Titles(order));
        _f.Notes.Undelete(c);
        Assert.Equal("edacb", Titles(order));                        // back in its place
    }

    [Fact]
    public void Moving_is_no_edit_and_nothing_a_sync_would_send()
    {
        var order = new NoteOrder(_f.Settings, _f.Notes);
        string a = Add("a"), b = Add("b");
        var snapshot = new CalendarSnapshot(_f.Db, _f.Clock, _f.TempFile("holidays.json"));
        var watch = new ChangeWatch(_f.Db);
        var (files, print, before) = (snapshot.Collect().Docs, watch.Fingerprint(), _f.Notes.List());
        _f.Clock.Advance();
        Assert.True(order.Move([b, a], [a], 0));
        Assert.Equal(before, _f.Notes.List());
        Assert.Equal(files, snapshot.Collect().Docs);
        Assert.Equal(print, watch.Fingerprint());
        Assert.Empty(new HistoryRepository(_f.Db, _f.Clock).List(EntityNames.Note, a));
    }
}
