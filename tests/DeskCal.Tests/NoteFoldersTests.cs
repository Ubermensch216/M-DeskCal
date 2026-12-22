using DeskCal.Data;
using DeskCal.Sync;

namespace DeskCal.Tests;

/// <summary>Folders that sort the notes, by M-MobileMemo's rules, and deleting or moving several notes at once.</summary>
public sealed class NoteFoldersTests : IDisposable
{
    private readonly DbFixture _a = new(), _b = new();
    private readonly MemoryFolderRemote _remote = new();
    public void Dispose() { _a.Dispose(); _b.Dispose(); }

    private static NoteFolders Folders(DbFixture f) => new(f.Settings, f.Notes);
    private static string Add(DbFixture f, string title, string? folder = null)
    {
        string id = f.Notes.Add(title, "내용").Id;
        f.Notes.SetFolder(id, folder);
        return id;
    }
    private Task<GitSyncReport> Sync(DbFixture f, bool ask = false) =>
        new CalendarFolderSync(f.Db, new CalendarSnapshot(f.Db, f.Clock, f.TempFile("holidays.json"))).RunAsync(_remote,
            new FolderSyncOptions("mem", CalendarFolderLayout.DefaultFolder, f.TempFile("base.json"), f.TempFile("backup"), "dev") { AskBeforeRisk = ask }, CancellationToken.None);

    // ---- names, as MemoServices.AddFolder / ChangeFolder

    [Fact]
    public void Names_are_trimmed_and_must_be_new_and_case_counts()
    {
        var folders = Folders(_a);
        Assert.False(folders.Add("")); Assert.False(folders.Add("  \n "));
        Assert.True(folders.Add(" 업무 "));
        Assert.False(folders.Add("업무")); Assert.False(folders.Add("업무  "));
        Assert.True(folders.Add("Work")); Assert.True(folders.Add("work"));
        Assert.True(folders.Add("두\n줄"));
        Assert.True(folders.Add("a  b"));                                          // spaces inside stay
        Assert.Equal(["업무", "Work", "work", "두 줄", "a  b"], folders.List());
        Assert.Equal("업무\nWork\nwork\n두 줄\na  b", _a.Settings.GetString("memo.folders"));      // the phone's key and form

        Assert.False(folders.Change("업무", " ")); Assert.False(folders.Change("업무", "Work")); Assert.False(folders.Change("없음", "x"));
        Assert.False(folders.Change("없음", null));
        Assert.True(folders.Change("업무", " 업무 "));                              // its own name is not taken by another
        Assert.True(folders.Change("Work", "WORK"));
        Assert.Equal(["업무", "WORK", "work", "두 줄", "a  b"], folders.List());
    }

    [Fact]
    public void Folders_named_only_by_notes_follow_the_own_ones_and_cannot_be_added_again()
    {
        var folders = Folders(_a);
        folders.Add("하"); folders.Add("가");
        Add(_a, "1", "다"); Add(_a, "2", "나"); Add(_a, "3", "나"); Add(_a, "4", "가");
        Assert.Equal(["하", "가", "나", "다"], folders.List());
        Assert.False(folders.Add("나"));
        _a.Notes.SoftDelete(_a.Notes.List().Single(n => n.Folder == "다").Id);
        Assert.Equal(["하", "가", "나"], folders.List());
    }

    [Fact]
    public void Renaming_and_removing_a_folder_keep_every_note()
    {
        var folders = Folders(_a);
        folders.Add("업무"); folders.Add("집");
        string x = Add(_a, "x", "업무"), y = Add(_a, "y", "업무"), home = Add(_a, "z", "집"), foreign = Add(_a, "w", "폰");
        long untouched = _a.Notes.Get(home)!.UpdatedAt;
        _a.Clock.Advance();

        Assert.True(folders.Change("업무", "회사"));
        Assert.Equal(["회사", "집", "폰"], folders.List());                          // keeps its place
        Assert.All(new[] { x, y }, id => Assert.Equal(("회사", _a.Clock.NowMs), (_a.Notes.Get(id)!.Folder, _a.Notes.Get(id)!.UpdatedAt)));
        Assert.True(folders.Change("폰", "PC"));                                     // one from another device becomes this device's
        Assert.Equal(["회사", "집", "PC"], folders.List());
        Assert.Equal("PC", _a.Notes.Get(foreign)!.Folder);

        Assert.True(folders.Change("회사", null));
        Assert.Equal(["집", "PC"], folders.List());
        Assert.Equal(4, _a.Notes.List().Count);
        Assert.All(new[] { x, y }, id => Assert.Null(_a.Notes.Get(id)!.Folder));
        Assert.Equal(("집", untouched), (_a.Notes.Get(home)!.Folder, _a.Notes.Get(home)!.UpdatedAt));
    }

    // ---- several notes at once

    [Fact]
    public void Several_notes_are_deleted_and_brought_back_with_everything_they_had()
    {
        string a = Add(_a, "a", "업무"), b = Add(_a, "b"), c = Add(_a, "c"), gone = Add(_a, "gone");
        _a.Notes.SetPinned(a, true); _a.Notes.SoftDelete(gone);
        long goneAt = _a.Notes.Get(gone)!.UpdatedAt;
        _a.Clock.Advance();

        var deleted = _a.Notes.SoftDelete([a, b, gone, "unknown"]);
        Assert.Equal([a, b], deleted);                                              // what was deleted before is not part of it
        Assert.Equal(goneAt, _a.Notes.Get(gone)!.UpdatedAt);
        Assert.Equal([c], _a.Notes.List().Select(n => n.Id));
        Assert.Equal(_a.Clock.NowMs, _a.Notes.Get(a)!.UpdatedAt);                    // a sync compares this

        _a.Clock.Advance();
        Assert.Equal([a, b], _a.Notes.Undelete(deleted));
        Assert.Empty(_a.Notes.Undelete(deleted));
        Assert.Equal(3, _a.Notes.List().Count);
        var back = _a.Notes.Get(a)!;
        Assert.Equal(("a", "내용", "업무", true, _a.Clock.NowMs), (back.Title, back.Content, back.Folder, back.Pinned, back.UpdatedAt));
        Assert.Empty(_a.Notes.SoftDelete([]));
    }

    [Fact]
    public void A_deletion_that_fails_half_way_deletes_nothing()
    {
        string a = Add(_a, "a"), b = Add(_a, "b");
        using (var c = _a.Db.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"CREATE TRIGGER stop BEFORE UPDATE ON notes WHEN OLD.id = '{b}' BEGIN SELECT RAISE(ABORT, 'stop'); END";
            cmd.ExecuteNonQuery();
        }
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => _a.Notes.SoftDelete([a, b]));
        Assert.Equal(2, _a.Notes.List().Count);
    }

    [Fact]
    public void Moving_several_notes_touches_only_those_that_move()
    {
        string a = Add(_a, "a", "업무"), b = Add(_a, "b"), dead = Add(_a, "d");
        _a.Notes.SoftDelete(dead);
        long before = _a.Notes.Get(a)!.UpdatedAt;
        _a.Clock.Advance();
        Assert.Equal([b], _a.Notes.SetFolder([a, b, dead], " 업무 "));
        Assert.Equal(before, _a.Notes.Get(a)!.UpdatedAt);
        Assert.Equal(("업무", _a.Clock.NowMs), (_a.Notes.Get(b)!.Folder, _a.Notes.Get(b)!.UpdatedAt));
        Assert.Equal([a, b], _a.Notes.SetFolder([a, b], "  "));
        Assert.All(_a.Notes.List(), n => Assert.Null(n.Folder));
    }

    // ---- two devices

    [Fact]
    public async Task Folders_travel_with_their_notes_and_empty_ones_stay_here()
    {
        Folders(_a).Add("업무"); Folders(_a).Add("빈 폴더");
        string one = Add(_a, "1", "업무"), two = Add(_a, "2", "업무"), loose = Add(_a, "3");
        await Sync(_a); await Sync(_b);
        Assert.Equal(["업무"], Folders(_b).List());                                  // from the notes; the empty one is not shared

        _b.Clock.Advance(60_000);
        Assert.True(Folders(_b).Change("업무", "회사"));
        _b.Notes.SetFolder([loose], "회사");
        await Sync(_b); await Sync(_a);
        Assert.All(new[] { one, two, loose }, id => Assert.Equal("회사", _a.Notes.Get(id)!.Folder));
        Assert.Equal(["업무", "빈 폴더", "회사"], Folders(_a).List());                 // the old name stays as this device's own, empty

        _a.Clock.Advance(120_000);
        Folders(_a).Change("회사", null);
        await Sync(_a); await Sync(_b);
        Assert.Equal(3, _b.Notes.List().Count);
        Assert.All(_b.Notes.List(), n => Assert.Null(n.Folder));
        Assert.Equal("바뀐 것이 없습니다.", (await Sync(_a)).Summary());
    }

    [Fact]
    public async Task Deleting_many_notes_still_asks_before_the_sync_and_restoring_them_reaches_the_other_device()
    {
        var ids = Enumerable.Range(1, 30).Select(i => Add(_a, $"메모 {i}", "업무")).ToList();
        await Sync(_a); await Sync(_b);

        _a.Clock.Advance(60_000);
        var deleted = _a.Notes.SoftDelete(ids);
        Assert.Equal(30, deleted.Count);
        var stop = await Assert.ThrowsAsync<GitException>(() => Sync(_a, ask: true));
        Assert.True(stop.NeedsConfirmation);
        Assert.Equal(30, _remote.Files.Keys.Count(k => k.StartsWith("notes/", StringComparison.Ordinal)));

        await Sync(_a); await Sync(_b);                                             // the user agreed
        Assert.Empty(_b.Notes.List());
        _a.Clock.Advance(60_000);
        _a.Notes.Undelete(deleted);
        await Sync(_a); await Sync(_b);
        Assert.Equal(30, _b.Notes.List().Count(n => n.Folder == "업무"));
    }
}
