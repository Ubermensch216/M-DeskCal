using DeskCal.Core;
using DeskCal.Data;
using DeskCal.Sync;

namespace DeskCal.Tests;

/// <summary>
/// Schema v12: D-days, to-do repeat rules and the timetable know when they were last edited, so when two devices change the same
/// one between syncs the later edit is kept - not simply the one of whichever device synced last. Saving something unchanged is
/// not an edit (it would otherwise make every device push a new commit).
/// </summary>
public sealed class SyncStampTests : IDisposable
{
    private readonly DbFixture _a = new(), _b = new();
    private readonly MemoryFolderRemote _remote = new();
    public void Dispose() { _a.Dispose(); _b.Dispose(); }

    private static CalendarSnapshot Snap(DbFixture f) => new(f.Db, f.Clock, f.TempFile("holidays.json"));

    private Task<GitSyncReport> Sync(DbFixture f) =>
        new CalendarFolderSync(f.Db, Snap(f)).RunAsync(_remote,
            new FolderSyncOptions("mem", CalendarFolderLayout.DefaultFolder, f.TempFile("base.json"), f.TempFile("backup"), "dev"), CancellationToken.None);

    private static string TextOf(DbFixture f, string key) => Snap(f).Collect().Docs[key].Text;

    [Fact]
    public async Task A_D_day_edited_on_two_devices_keeps_the_later_edit_even_when_the_earlier_one_syncs_last()
    {
        var cd = _a.Countdowns.Add("시험", "2027-03-14", CountdownType.Exam);
        await Sync(_a);
        await Sync(_b);

        _b.Clock.Advance(1_000);
        _b.Countdowns.Upsert(cd with { Title = "폰에서 먼저 고침" });
        _a.Clock.Advance(5_000);
        _a.Countdowns.Upsert(cd with { Title = "PC에서 나중에 고침" });

        await Sync(_a);                                                        // the later edit reaches the folder first
        var b = await Sync(_b);                                                // the earlier edit syncs last - and must not win
        Assert.Equal(1, b.Conflicts);
        await Sync(_a);
        Assert.All(new[] { _a, _b }, f => Assert.Equal("PC에서 나중에 고침", f.Countdowns.List().Single().Title));
    }

    [Fact]
    public async Task A_timetable_edited_on_two_devices_keeps_the_later_edit()
    {
        var ttA = new TimetableRepository(_a.Db, _a.Clock);
        ttA.SetCell(DayOfWeek.Monday, 1, "수학");
        await Sync(_a);
        await Sync(_b);

        var ttB = new TimetableRepository(_b.Db, _b.Clock);
        _b.Clock.Advance(1_000);
        ttB.SetCell(DayOfWeek.Monday, 1, "영어");
        _a.Clock.Advance(5_000);
        ttA.SetCell(DayOfWeek.Monday, 1, "과학");

        await Sync(_a);
        await Sync(_b);
        await Sync(_a);
        Assert.Equal("과학", ttA.GetCells().Single().Subject);
        Assert.Equal("과학", ttB.GetCells().Single().Subject);
    }

    [Fact]
    public void Saving_something_unchanged_is_not_an_edit()
    {
        var cd = _a.Countdowns.Add("시험", "2027-03-14");
        var tt = new TimetableRepository(_a.Db, _a.Clock);
        tt.SetCell(DayOfWeek.Monday, 1, "수학", "301");
        tt.SaveConfig(_a.Settings, new TimetableConfig { Periods = 6 });
        string cdText = TextOf(_a, "countdowns/" + cd.Id), ttText = TextOf(_a, "timetable");

        _a.Clock.Advance(60_000);
        _a.Countdowns.Upsert(cd);
        tt.SetCell(DayOfWeek.Monday, 1, "수학", "301");
        tt.SaveConfig(_a.Settings, new TimetableConfig { Periods = 6 });
        tt.SetCell(DayOfWeek.Tuesday, 3, "", "");                              // emptying an already empty square
        Assert.Equal(cdText, TextOf(_a, "countdowns/" + cd.Id));
        Assert.Equal(ttText, TextOf(_a, "timetable"));

        _a.Countdowns.Upsert(cd with { ShowCard = true });                    // a real change moves the time
        Assert.Contains($"\"updatedAt\": {_a.Clock.NowMs}", TextOf(_a, "countdowns/" + cd.Id));
        tt.SetCell(DayOfWeek.Monday, 1, "수학", "302");
        Assert.Contains($"\"updatedAt\": {_a.Clock.NowMs}", TextOf(_a, "timetable"));
    }

    [Fact]
    public void A_D_day_follows_its_item_and_records_when()
    {
        var item = _a.Items.Add("2026-12-24", "선물 사기");
        var cd = _a.Countdowns.Add("선물 사기", "2026-12-24");
        _a.Items.SetCountdown(item.Id, cd.Id);
        _a.Clock.Advance(1_000);
        _a.Items.Move(item.Id, "2026-12-26");
        Assert.Contains($"\"updatedAt\": {_a.Clock.NowMs}", TextOf(_a, "countdowns/" + cd.Id));
        Assert.Equal("2026-12-26", _a.Countdowns.List().Single().Date);
    }

    [Fact]
    public void A_repeat_rule_records_when_it_was_set()
    {
        var item = _a.Items.Add("2026-12-07", "운동");
        _a.Clock.Advance(1_000);
        new ItemSeriesRepository(_a.Db, _a.Clock).SetRepeat(item.Id, new RecurrenceRule { Kind = RepeatKind.Weekly }, new DateOnly(2026, 12, 7));
        var series = Snap(_a).Collect().Docs.Single(kv => kv.Key.StartsWith("series/", StringComparison.Ordinal)).Value;
        Assert.Equal(_a.Clock.NowMs, series.Stamp);
        Assert.Contains($"\"updatedAt\": {_a.Clock.NowMs}", series.Text);

        // extending the series as days pass is this device's own business, not an edit of the rule
        string before = series.Text;
        _a.Clock.Advance(1_000);
        new ItemSeriesRepository(_a.Db, _a.Clock).Extend(new DateOnly(2027, 3, 1));
        Assert.Equal(before, Snap(_a).Collect().Docs[series.Key].Text);
    }

    [Fact]
    public void Records_from_before_v12_keep_their_old_text()
    {
        // a D-day that arrives without an edit time (written by an older version) is stored as "unknown" and written back unchanged
        const string old = "{\n  \"id\": \"cd-old\",\n  \"title\": \"옛 디데이\",\n  \"date\": \"2027-01-01\",\n  \"type\": 0,\n  \"showCard\": false,\n  \"showBottom\": false,\n  \"lunar\": false\n}\n";
        var doc = CalendarSnapshot.ParseRemote(CalendarSnapshot.Countdowns, old);
        Assert.Equal(old, doc.Text);
        Assert.Equal(0, doc.Stamp);
        Snap(_a).Apply([doc], [], new Dictionary<string, string>());
        Assert.Equal(old, TextOf(_a, "countdowns/cd-old"));
    }
}
