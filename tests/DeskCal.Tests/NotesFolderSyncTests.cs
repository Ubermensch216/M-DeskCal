using System.Diagnostics;
using DeskCal.Core;
using DeskCal.Data;
using DeskCal.Sync;

namespace DeskCal.Tests;

/// <summary>
/// Notes shared through a folder of their own (M-MobileMemo) next to the calendar's folder: neither folder gets the other's records,
/// and giving notes a folder, changing it or taking it away never turns "not in this folder" into a deletion.
/// </summary>
public sealed class NotesFolderSyncTests : IDisposable
{
    private const string Calendar = CalendarFolderLayout.DefaultFolder, Memo = "my_memo_sync", OtherMemo = "다른 메모";
    private readonly DbFixture _pc = new(), _phone = new(), _stale = new(migrate: false);
    private readonly Dictionary<string, MemoryFolderRemote> _repo = [];
    public void Dispose() { _pc.Dispose(); _phone.Dispose(); _stale.Dispose(); }

    private MemoryFolderRemote Folder(string name) => _repo.TryGetValue(name, out var r) ? r : _repo[name] = new MemoryFolderRemote();

    private static GitSyncOptions Options(DbFixture baseOwner) =>
        new("mem://repo", Calendar, baseOwner.TempFile("repo"), baseOwner.TempFile("base.json"), baseOwner.TempFile("backup")) { AskBeforeRisk = true };

    /// <summary>One sync as the desktop runs it (asking before risk), over folders kept in memory.</summary>
    private async Task<GitSyncReport> Sync(DbFixture f, string notesFolder = "", DbFixture? baseOwner = null, bool confirmed = false)
    {
        GitSyncReport? report = null;
        foreach (var r in Options(baseOwner ?? f).Rounds(notesFolder))
        {
            var done = await new CalendarFolderSync(f.Db, new CalendarSnapshot(f.Db, f.Clock, f.TempFile("holidays.json"))).RunAsync(Folder(r.Folder),
                new FolderSyncOptions(r.RepoUrl, r.Folder, r.BaseFile, r.BackupDir, "test") { AskBeforeRisk = r.AskBeforeRisk, Confirmed = confirmed, Scope = r.Scope },
                CancellationToken.None);
            report = report?.Plus(done) ?? done;
        }
        return report!;
    }

    private static List<string> AddNotes(DbFixture f, int count) => Enumerable.Range(1, count).Select(n => f.Notes.Add($"메모 {n}", "내용").Id).ToList();
    private int NotesIn(string folder) => Folder(folder).Files.Keys.Count(k => k.StartsWith("notes/", StringComparison.Ordinal));

    [Fact]
    public async Task Without_a_notes_folder_everything_shares_one_folder_as_before()
    {
        CalendarSnapshotTests.Seed(_pc);
        var options = Options(_pc);
        Assert.Equal([options], options.Rounds(""));

        await Sync(_pc);

        Assert.Equal([Calendar], _repo.Keys);
        Assert.Equal(1, NotesIn(Calendar));
        Assert.Equal(1, Folder(Calendar).Version);
        Assert.Null(_pc.Settings.GetString(CalendarFolderSync.NotesBaseIdKey));
        Assert.Equal("바뀐 것이 없습니다.", (await Sync(_pc)).Summary());
    }

    [Fact]
    public async Task Notes_and_the_rest_go_to_their_own_folders_and_reach_the_other_device()
    {
        CalendarSnapshotTests.Seed(_pc);
        await Sync(_pc, Memo);

        Assert.Equal(0, NotesIn(Calendar));
        Assert.Equal(["README.md", "format.json", "notes"], Folder(Memo).Files.Keys.Select(k => k.Split('/')[0]).Distinct().Order(StringComparer.Ordinal));

        await Sync(_phone, Memo);
        Assert.Equal(new CalendarSnapshot(_pc.Db, _pc.Clock, _pc.TempFile("holidays.json")).Collect().Docs.Keys.Order(),
                     new CalendarSnapshot(_phone.Db, _phone.Clock, _phone.TempFile("holidays.json")).Collect().Docs.Keys.Order());

        // edits and deletions of notes travel both ways, and only there
        int calendarCommits = Folder(Calendar).Version;
        _phone.Clock.Advance(60_000);
        var note = _phone.Notes.List().Single();
        _phone.Notes.Update(note.Id, note.Title, "폰에서 고침");
        await Sync(_phone, Memo);
        await Sync(_pc, Memo);
        Assert.Equal("폰에서 고침", _pc.Notes.Get(note.Id)!.Content);
        _pc.Clock.Advance(120_000);
        _pc.Notes.SoftDelete(note.Id);
        Assert.Equal(1, (await Sync(_pc, Memo)).RemovedThere);
        Assert.Equal(1, (await Sync(_phone, Memo)).RemovedHere);
        Assert.Equal(calendarCommits, Folder(Calendar).Version);
        Assert.Equal("바뀐 것이 없습니다.", (await Sync(_pc, Memo)).Summary());
    }

    [Fact]
    public async Task Folder_and_pin_of_a_note_travel_through_the_notes_folder_only()
    {
        CalendarSnapshotTests.Seed(_pc);
        await Sync(_pc, Memo);
        await Sync(_phone, Memo);
        var calendarBefore = new Dictionary<string, string>(Folder(Calendar).Files);
        string id = _pc.Notes.List().Single().Id, file = $"notes/{id}.json";

        _phone.Clock.Advance(60_000);
        _phone.Notes.SetFolder(id, "업무"); _phone.Notes.SetPinned(id, true);
        Assert.Equal(1, (await Sync(_phone, Memo)).Sent);
        Assert.Contains("\"folder\": \"업무\",\n  \"pinned\": true", Folder(Memo).Files[file]);
        Assert.Equal(1, (await Sync(_pc, Memo)).Received);
        var here = _pc.Notes.Get(id)!;
        Assert.Equal(("업무", true), (here.Folder, here.Pinned));
        Assert.True(NotePanel.Shows(here));                                        // pinned on the phone: on the panel here

        _pc.Clock.Advance(120_000);
        _pc.Notes.SetPinned(id, false);
        await Sync(_pc, Memo); await Sync(_phone, Memo);
        Assert.Equal(("업무", false), (_phone.Notes.Get(id)!.Folder, _phone.Notes.Get(id)!.Pinned));
        Assert.DoesNotContain("pinned", Folder(Memo).Files[file]);

        Assert.Equal(calendarBefore, Folder(Calendar).Files);
        Assert.Equal("바뀐 것이 없습니다.", (await Sync(_pc, Memo)).Summary());
    }

    /// <summary>
    /// A v12 device that kept folder and pin as unknown fields is upgraded and gets a notes folder before its first sync: empty, or
    /// already filled by a newer phone.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upgrading_from_v12_and_giving_notes_a_folder_at_once_loses_nothing(bool phoneWasThereFirst)
    {
        var ids = AddNotes(_phone, 12);
        _phone.Notes.SetFolder(ids[0], "업무"); _phone.Notes.SetPinned(ids[0], true); _phone.Notes.SetPinned(ids[1], true);
        await Sync(_phone);
        var file = $"notes/{ids[0]}.json";
        Folder(Calendar).Commit(f => f[file] = f[file].Replace("\"pinned\": true\n", "\"pinned\": true,\n  \"zoom\": 2\n"));
        await Sync(_pc);
        var expected = _pc.Notes.List().OrderBy(n => n.Id, StringComparer.Ordinal).ToList();
        var before = new Dictionary<string, string>(Folder(Calendar).Files);
        if (phoneWasThereFirst) { await Sync(_phone); await Sync(_phone, Memo); }

        // back to what v12 had: no columns, the values among the unknown fields
        using (var c = _pc.Db.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $$"""
                ALTER TABLE notes DROP COLUMN folder; ALTER TABLE notes DROP COLUMN pinned; PRAGMA user_version = 12;
                INSERT OR REPLACE INTO settings(key, value) VALUES
                    ('sync.extra.notes/{{ids[0]}}', '{"folder":"업무","pinned":true,"zoom":2}'), ('sync.extra.notes/{{ids[1]}}', '{"pinned":true}');
                """;
            cmd.ExecuteNonQuery();
        }
        _pc.Db.Migrate();

        var report = await Sync(_pc, Memo);                                        // asks before risk: it must not even have to ask

        Assert.Equal((phoneWasThereFirst ? 0 : 12, 0, 0, 0), (report.Sent, report.Received, report.RemovedHere, report.RemovedThere));
        Assert.Equal(expected, _pc.Notes.List().OrderBy(n => n.Id, StringComparer.Ordinal));
        Assert.Equal(("업무", true), (_pc.Notes.Get(ids[0])!.Folder, _pc.Notes.Get(ids[0])!.Pinned));
        Assert.Equal(before, Folder(Calendar).Files);                              // the old copies stay as they were
        foreach (var id in ids) Assert.Equal(before[$"notes/{id}.json"], Folder(Memo).Files[$"notes/{id}.json"]);
        Assert.Equal("바뀐 것이 없습니다.", (await Sync(_pc, Memo)).Summary());
    }

    [Fact]
    public async Task Records_that_do_not_belong_in_a_folder_are_neither_read_nor_removed()
    {
        await Sync(_phone);
        var item = _phone.Items.Add("2026-12-01", "메모 폴더에 잘못 올라간 할 일");
        string text = new CalendarSnapshot(_phone.Db, _phone.Clock, _phone.TempFile("h.json")).Collect().Docs["items/" + item.Id].Text;
        Folder(Memo).Commit(f => f["items/" + item.Id + ".json"] = text);
        Folder(Calendar).Commit(f => f["notes/broken.json"] = "{ 망가짐");

        var report = await Sync(_pc, Memo);

        Assert.Empty(report.Warnings);
        Assert.Null(_pc.Items.Get(item.Id));
        Assert.Contains("items/" + item.Id + ".json", Folder(Memo).Files.Keys);
        Assert.Contains("notes/broken.json", Folder(Calendar).Files.Keys);
    }

    [Fact]
    public async Task Giving_notes_a_folder_copies_them_there_and_leaves_the_old_files()
    {
        AddNotes(_pc, 20);
        await Sync(_pc);
        await Sync(_phone);                                                         // stays on the calendar folder (M-MobileCal)

        var report = await Sync(_pc, Memo);

        Assert.Equal((20, 0, 0), (report.Sent, report.RemovedThere, report.RemovedHere));
        Assert.Equal(20, NotesIn(Memo));
        Assert.Equal(20, NotesIn(Calendar));
        Assert.Equal(20, _pc.Notes.List().Count);
        Assert.Equal("바뀐 것이 없습니다.", (await Sync(_phone)).Summary());
        Assert.Equal(20, _phone.Notes.List().Count);
    }

    [Fact]
    public async Task Changing_the_notes_folder_there_and_back_deletes_nothing()
    {
        AddNotes(_pc, 20);
        await Sync(_pc, Memo);

        Assert.Equal(20, (await Sync(_pc, OtherMemo)).Sent);
        Assert.Equal((20, 20, 20), (NotesIn(Memo), NotesIn(OtherMemo), _pc.Notes.List().Count));

        Folder(Memo).Commit(f => f.Clear());                                       // the old folder was tidied away meanwhile
        Assert.Equal(20, (await Sync(_pc, Memo)).Sent);
        Assert.Equal((20, 20, 20), (NotesIn(Memo), NotesIn(OtherMemo), _pc.Notes.List().Count));
    }

    [Theory]
    [InlineData(5)]         // too few for the mass-deletion question: only forgetting the old agreed state protects them
    [InlineData(20)]
    public async Task Taking_the_notes_folder_away_and_giving_it_back_deletes_nothing(int count)
    {
        AddNotes(_pc, count);
        await Sync(_pc);
        await Sync(_pc, Memo);

        Folder(Calendar).Commit(f => { foreach (var k in f.Keys.Where(k => k.StartsWith("notes/")).ToList()) f.Remove(k); });
        Assert.Equal(count, (await Sync(_pc)).Sent);                               // back in the calendar folder, whatever happened to the old copies
        Assert.Equal((count, count, count), (NotesIn(Memo), NotesIn(Calendar), _pc.Notes.List().Count));

        Folder(Memo).Commit(f => f.Clear());
        Assert.Equal(count, (await Sync(_pc, Memo)).Sent);
        Assert.Equal((count, count, count), (NotesIn(Memo), NotesIn(Calendar), _pc.Notes.List().Count));
    }

    [Fact]
    public async Task Deleting_many_notes_asks_on_both_sides_even_in_a_big_calendar()
    {
        for (int i = 0; i < 100; i++) _pc.Items.Add("2026-12-01", $"할 일 {i}");      // must not water down the share of deleted notes
        var ids = AddNotes(_pc, 20);
        await Sync(_pc, Memo);
        await Sync(_phone, Memo);
        _pc.Clock.Advance(60_000);
        foreach (var id in ids.Take(12)) _pc.Notes.SoftDelete(id);

        var here = await Assert.ThrowsAsync<GitException>(() => Sync(_pc, Memo));
        Assert.True(here.NeedsConfirmation);
        Assert.Contains(Memo, here.Message);
        Assert.Equal(20, NotesIn(Memo));
        Assert.Equal(12, (await Sync(_pc, Memo, confirmed: true)).RemovedThere);

        Assert.True((await Assert.ThrowsAsync<GitException>(() => Sync(_phone, Memo))).NeedsConfirmation);
        Assert.Equal(20, _phone.Notes.List().Count);
    }

    [Fact]
    public async Task An_old_copy_of_the_database_asks_and_then_deletes_no_notes()
    {
        AddNotes(_pc, 3);
        await Sync(_pc, Memo);
        _pc.Db.Backup(_stale.FilePath);
        AddNotes(_pc, 30);
        await Sync(_pc, Memo);

        Assert.True((await Assert.ThrowsAsync<GitException>(() => Sync(_stale, Memo, baseOwner: _pc))).NeedsConfirmation);
        Assert.Equal(3, _stale.Notes.List().Count);
        var report = await Sync(_stale, Memo, baseOwner: _pc, confirmed: true);

        Assert.Equal((30, 0), (report.Received, report.RemovedThere));
        Assert.Equal(33, NotesIn(Memo));
    }

    [Theory]
    [InlineData(Calendar)]
    [InlineData("My_Calendar_Sync")]
    [InlineData("my_calendar_sync/notes")]
    [InlineData("a\\b")]
    [InlineData("..")]
    [InlineData(" ")]
    public void A_notes_folder_that_is_or_lies_in_the_calendar_folder_or_is_no_folder_name_is_refused(string folder)
    {
        Assert.False(CalendarFolderLayout.IsSeparateNotesFolder(folder, Calendar));
        Assert.Throws<GitException>(() => Options(_pc).Rounds(folder));
    }

    [Fact]
    public async Task Both_folders_live_in_one_git_repository()
    {
        string bare = _pc.TempFile("remote.git");
        Git("init", "--bare", "-q", "-b", "main", bare);
        CalendarSnapshotTests.Seed(_pc);

        async Task<GitSyncReport> SyncGit(DbFixture f)
        {
            GitSyncReport? report = null;
            foreach (var r in (Options(f) with { RepoUrl = bare }).Rounds(Memo))
            {
                var done = await new GitCalendarSync(f.Db, new CalendarSnapshot(f.Db, f.Clock, f.TempFile("holidays.json")), new GitCli()).RunAsync(r, CancellationToken.None);
                report = report?.Plus(done) ?? done;
            }
            return report!;
        }

        var sent = await SyncGit(_pc);
        var files = Git("--git-dir", bare, "ls-tree", "-r", "--name-only", "main").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(files, f => f.StartsWith(Memo + "/notes/"));
        Assert.DoesNotContain(files, f => f.StartsWith(Calendar + "/notes/"));
        Assert.Contains(files, f => f.StartsWith(Calendar + "/events/"));
        Assert.DoesNotContain(files, f => f.StartsWith(Memo + "/events/"));

        Assert.Equal(sent.Sent, (await SyncGit(_phone)).Received);
        Assert.Equal("바뀐 것이 없습니다.", (await SyncGit(_pc)).Summary());
    }

    private static string Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        string o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
        return o;
    }
}
