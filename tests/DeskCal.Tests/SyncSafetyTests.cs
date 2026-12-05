using DeskCal.Core;
using DeskCal.Data;
using DeskCal.Sync;

namespace DeskCal.Tests;

/// <summary>
/// The guards added after 2026-12-05: a calendar swapped for an old copy (an app started inside another program's package was
/// handed a weeks-old database next to the current agreed state) must not turn what it lacks into deletions everywhere.
/// </summary>
public sealed class SyncSafetyTests : IDisposable
{
    private readonly DbFixture _pc = new(), _phone = new(), _stale = new(migrate: false);
    private readonly MemoryFolderRemote _remote = new();
    public void Dispose() { _pc.Dispose(); _phone.Dispose(); _stale.Dispose(); }

    private static FolderSyncOptions Options(DbFixture device, string baseOwner, DbFixture owner, bool ask = false, bool confirmed = false) =>
        new("mem://calendar", CalendarFolderLayout.DefaultFolder, owner.TempFile(baseOwner), device.TempFile("backup"), "test")
            { AskBeforeRisk = ask, Confirmed = confirmed };

    private Task<GitSyncReport> Sync(DbFixture db, DbFixture baseOwner, bool ask = false, bool confirmed = false) =>
        new CalendarFolderSync(db.Db, new CalendarSnapshot(db.Db, db.Clock, db.TempFile("holidays.json")))
            .RunAsync(_remote, Options(db, "base.json", baseOwner, ask, confirmed), CancellationToken.None);

    private List<string> AddItems(DbFixture f, string day, int count) =>
        Enumerable.Range(1, count).Select(n => f.Items.Add(day, $"{day} 할 일 {n}").Id).ToList();

    private int RemoteItems => _remote.Files.Keys.Count(k => k.StartsWith("items/", StringComparison.Ordinal));
    private static int LocalItems(DbFixture f) => new CalendarSnapshot(f.Db, f.Clock, f.TempFile("holidays.json")).Collect()
        .Docs.Keys.Count(k => k.StartsWith("items/", StringComparison.Ordinal));

    /// <summary>The PC syncs, keeps a copy of the database as it is now, then gains many records and syncs again.</summary>
    private async Task<DbFixture> PcWithAnOldCopy()
    {
        AddItems(_pc, "2026-11-01", 3);
        await Sync(_pc, _pc);
        _pc.Db.Backup(_stale.FilePath);
        _pc.Clock.Advance(60_000);
        AddItems(_pc, "2026-12-01", 30);
        await Sync(_pc, _pc);
        return _stale;
    }

    [Fact]
    public async Task An_old_copy_next_to_the_current_agreed_state_deletes_nothing()
    {
        var stale = await PcWithAnOldCopy();

        var report = await Sync(stale, _pc);

        Assert.Equal(0, report.RemovedThere);
        Assert.Equal(33, RemoteItems);
        Assert.Equal(33, LocalItems(stale));
        Assert.Contains(report.Warnings, w => w.Contains("마지막 동기화 때의 것과 달라"));
        Assert.Equal("바뀐 것이 없습니다.", (await Sync(stale, _pc)).Summary());      // from here on it is the known calendar
    }

    [Fact]
    public async Task An_old_copy_stops_to_ask_before_anything_changes()
    {
        var stale = await PcWithAnOldCopy();
        int commits = _remote.Version;
        string agreed = File.ReadAllText(_pc.TempFile("base.json"));

        var e = await Assert.ThrowsAsync<GitException>(() => Sync(stale, _pc, ask: true));

        Assert.True(e.NeedsConfirmation);
        Assert.Equal(commits, _remote.Version);
        Assert.Equal(3, LocalItems(stale));
        Assert.Equal(agreed, File.ReadAllText(_pc.TempFile("base.json")));

        await Sync(stale, _pc, ask: true, confirmed: true);
        Assert.Equal(33, RemoteItems);
        Assert.Equal(33, LocalItems(stale));
    }

    [Fact]
    public async Task A_new_empty_database_with_a_left_over_agreed_state_downloads_instead_of_deleting()
    {
        AddItems(_pc, "2026-12-01", 5);
        await Sync(_pc, _pc);
        _stale.Db.Migrate();

        var report = await Sync(_stale, _pc);

        Assert.Equal(0, report.RemovedThere);
        Assert.Equal(5, LocalItems(_stale));
        Assert.Equal(5, RemoteItems);
    }

    [Fact]
    public async Task An_agreed_state_from_before_the_guard_still_stops_at_a_mass_deletion()
    {
        var stale = await PcWithAnOldCopy();
        // what the incident looked like: the agreed state names no database, so only the size of the deletion gives it away
        string path = _pc.TempFile("base.json");
        File.WriteAllText(path, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(path), "\"calendar\":\"[0-9a-f]+\",", ""));
        int commits = _remote.Version;

        var e = await Assert.ThrowsAsync<GitException>(() => Sync(stale, _pc, ask: true));

        Assert.True(e.NeedsConfirmation);
        Assert.Contains("저장소에서 30개", e.Message);
        Assert.Equal(commits, _remote.Version);
        Assert.Equal(33, RemoteItems);
    }

    [Fact]
    public async Task An_agreed_state_from_before_the_guard_is_taken_over_without_a_question()
    {
        AddItems(_pc, "2026-12-01", 3);
        await Sync(_pc, _pc);
        string path = _pc.TempFile("base.json");
        File.WriteAllText(path, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(path), "\"calendar\":\"[0-9a-f]+\",", ""));

        Assert.Equal("바뀐 것이 없습니다.", (await Sync(_pc, _pc, ask: true)).Summary());

        string? id = _pc.Settings.GetString(CalendarFolderSync.BaseIdKey);
        Assert.NotNull(id);
        Assert.Contains(id!, File.ReadAllText(path));
        await Sync(_pc, _pc, ask: true);
        Assert.Equal(id, _pc.Settings.GetString(CalendarFolderSync.BaseIdKey));      // renewed only when the agreed state changes
    }

    [Fact]
    public async Task Deleting_much_of_the_calendar_asks_here_and_on_the_receiving_device()
    {
        var ids = AddItems(_pc, "2026-12-01", 20);
        await Sync(_pc, _pc, ask: true);
        await Sync(_phone, _phone, ask: true);
        _pc.Clock.Advance(60_000);
        foreach (var id in ids.Take(12)) _pc.Items.SoftDelete(id);

        var here = await Assert.ThrowsAsync<GitException>(() => Sync(_pc, _pc, ask: true));
        Assert.True(here.NeedsConfirmation);
        Assert.Equal(20, RemoteItems);
        Assert.Equal(12, (await Sync(_pc, _pc, ask: true, confirmed: true)).RemovedThere);

        var there = await Assert.ThrowsAsync<GitException>(() => Sync(_phone, _phone, ask: true));
        Assert.True(there.NeedsConfirmation);
        Assert.Equal(20, LocalItems(_phone));
        Assert.Equal(12, (await Sync(_phone, _phone, ask: true, confirmed: true)).RemovedHere);
    }

    [Fact]
    public async Task Everyday_deletions_go_through_without_a_question()
    {
        var ids = AddItems(_pc, "2026-12-01", 60);
        await Sync(_pc, _pc, ask: true);
        _pc.Clock.Advance(60_000);
        foreach (var id in ids.Take(9)) _pc.Items.SoftDelete(id);                      // fewer than ten
        Assert.Equal(9, (await Sync(_pc, _pc, ask: true)).RemovedThere);
        foreach (var id in ids.Skip(9).Take(12)) _pc.Items.SoftDelete(id);             // ten or more, but under a quarter
        Assert.Equal(12, (await Sync(_pc, _pc, ask: true)).RemovedThere);
    }

    [Theory]
    [InlineData(@"C:\Users\me\AppData\Roaming\DeskCal\deskcal.db", @"C:\Users\me\AppData\Local\Packages\Some_abc\LocalCache\Roaming\DeskCal\deskcal.db", true)]
    [InlineData(@"C:\Users\me\AppData\Roaming\DeskCal\deskcal.db", @"C:\Users\me\AppData\Roaming\DeskCal\deskcal.db", false)]
    [InlineData(@"C:\Users\me\AppData\Roaming\DeskCal\deskcal.db", @"D:\moved\DeskCal\deskcal.db", false)]
    [InlineData(@"C:\Users\me\AppData\Local\Packages\Some_abc\LocalCache\x.db", @"C:\Users\me\AppData\Local\Packages\Some_abc\LocalCache\x.db", false)]
    public void A_package_s_private_copy_is_recognised(string requested, string actual, bool copy) =>
        Assert.Equal(copy, DataFolderRedirect.IsPackageCopy(requested, actual));
}
