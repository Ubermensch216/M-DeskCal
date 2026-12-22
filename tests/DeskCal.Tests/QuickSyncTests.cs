using DeskCal.Core;
using DeskCal.Data;
using DeskCal.Sync;

namespace DeskCal.Tests;

/// <summary>D5: the desktop syncs immediately after local edits. The fingerprint must notice every kind of edit; the gate must avoid loops and never miss concurrent edits.</summary>
public sealed class QuickSyncTests : IDisposable
{
    private readonly DbFixture _f = new();
    public void Dispose() => _f.Dispose();

    [Fact]
    public void Every_kind_of_edit_changes_the_fingerprint()
    {
        var watch = new ChangeWatch(_f.Db);
        var steps = new List<(string What, Action Edit)>();
        Item item = null!; EventEntry ev = null!; Countdown cd = null!; Note note = null!;
        steps.Add(("할 일 추가", () => item = _f.Items.Add("2026-12-01", "할 일")));
        steps.Add(("할 일 수정", () => { _f.Clock.Advance(); _f.Items.UpdateContent(item.Id, "고침"); }));
        steps.Add(("할 일 완료", () => { _f.Clock.Advance(); _f.Items.SetDone(item.Id, true); }));
        steps.Add(("알림 추가", () => _f.Reminders.Add(ReminderOwner.Item, item.Id, 10, "09:00")));
        steps.Add(("일정 추가", () => ev = _f.Events.Add("회의", "2026-12-02T10:00", "2026-12-02T11:00", rrule: "FREQ=WEEKLY")));
        steps.Add(("이 날만 건너뛰기", () => _f.Events.AddException(ev.Id, new DateOnly(2026, 12, 9))));
        steps.Add(("메모 추가", () => note = _f.Notes.Add("메모", "내용")));
        steps.Add(("메모 색", () => { _f.Clock.Advance(); _f.Notes.SetColor(note.Id, "#FFE066"); }));
        steps.Add(("메모 폴더", () => { _f.Clock.Advance(); _f.Notes.SetFolder(note.Id, "업무"); }));
        steps.Add(("메모 고정", () => { _f.Clock.Advance(); _f.Notes.SetPinned(note.Id, true); }));
        steps.Add(("디데이 추가", () => cd = _f.Countdowns.Add("시험", "2027-01-01")));
        steps.Add(("디데이 수정", () => { _f.Clock.Advance(); _f.Countdowns.Upsert(cd with { ShowCard = true }); }));
        steps.Add(("디데이 삭제", () => _f.Countdowns.Delete(cd.Id)));
        steps.Add(("시간표 칸", () => { _f.Clock.Advance(); new TimetableRepository(_f.Db, _f.Clock).SetCell(DayOfWeek.Monday, 1, "수학"); }));
        steps.Add(("반복 설정", () => { _f.Clock.Advance(); new ItemSeriesRepository(_f.Db, _f.Clock).SetRepeat(item.Id, new RecurrenceRule { Kind = RepeatKind.Weekly }, new DateOnly(2026, 12, 1)); }));
        steps.Add(("할 일 삭제", () => { _f.Clock.Advance(); _f.Items.SoftDelete(item.Id); }));

        string before = watch.Fingerprint();
        foreach (var (what, edit) in steps)
        {
            edit();
            string after = watch.Fingerprint();
            Assert.True(after != before, $"'{what}' 뒤에도 지문이 그대로입니다.");
            before = after;
        }
        Assert.Equal(before, watch.Fingerprint());                               // and looking does not change it
    }

    [Fact]
    public void Clock_skew_edit_replacements_and_holidays_change_fingerprint_while_fired_at_does_not()
    {
        string holidaysPath = _f.TempFile("holidays.json");
        var watch = new ChangeWatch(_f.Db, holidaysPath);

        // Create an item with a future timestamp (clock skew from another device), then edit an older item at an earlier timestamp.
        var older = _f.Items.Add("2026-12-01", "이전 항목");
        long olderTime = _f.Clock.NowMs;
        _f.Clock.NowMs = olderTime + 600_000;
        _f.Items.Add("2026-12-02", "미래 시각 항목");

        string fp1 = watch.Fingerprint();
        _f.Clock.NowMs = olderTime + 5_000;                                      // still < MAX(updated_at)!
        _f.Items.UpdateContent(older.Id, "시계 오차 속 수정");
        string fp2 = watch.Fingerprint();
        Assert.NotEqual(fp1, fp2);

        // Replacing a reminder with the same offset_minutes but different custom_time changes the fingerprint.
        var ev = _f.Events.Add("알림 테스트", "2026-12-03T10:00", "2026-12-03T11:00", rrule: "FREQ=WEEKLY");
        _f.Reminders.ReplaceForOwner(ReminderOwner.Event, ev.Id, [(0, "09:00", null)]);
        string fp3 = watch.Fingerprint();
        _f.Reminders.ReplaceForOwner(ReminderOwner.Event, ev.Id, [(0, "10:30", null)]);
        string fp4 = watch.Fingerprint();
        Assert.NotEqual(fp3, fp4);

        // Marking a reminder fired is local-only and must NOT trigger a sync.
        var rem = _f.Reminders.GetByOwner(ReminderOwner.Event, ev.Id).Single();
        _f.Reminders.MarkFired(rem.Id, _f.Clock.NowMs + 1000);
        Assert.Equal(fp4, watch.Fingerprint());

        // Replacing one skipped occurrence with another (same count) changes the fingerprint.
        _f.Events.ReplaceExceptions(ev.Id, [new DateOnly(2026, 12, 10)]);
        string fp5 = watch.Fingerprint();
        _f.Events.ReplaceExceptions(ev.Id, [new DateOnly(2026, 12, 17)]);
        string fp6 = watch.Fingerprint();
        Assert.NotEqual(fp5, fp6);

        // Creating / editing holidays.json changes the fingerprint.
        File.WriteAllText(holidaysPath, "{\"overrides\":[]}");
        string fp7 = watch.Fingerprint();
        Assert.NotEqual(fp6, fp7);
        File.WriteAllText(holidaysPath, "{\"overrides\":[{\"date\":\"2026-12-24\",\"name\":\"임시휴일\"}]}");
        string fp8 = watch.Fingerprint();
        Assert.NotEqual(fp7, fp8);
    }

    [Fact]
    public void EventFingerprint_tracks_event_changes_only()
    {
        var watch = new ChangeWatch(_f.Db);
        string baseFp = watch.EventFingerprint();

        // Non-event edits must not move EventFingerprint
        _f.Items.Add("2026-12-01", "할 일");
        _f.Notes.Add("메모", "내용");
        _f.Countdowns.Add("디데이", "2027-01-01");
        new TimetableRepository(_f.Db, _f.Clock).SetCell(DayOfWeek.Monday, 1, "국어");
        Assert.Equal(baseFp, watch.EventFingerprint());

        // Event CRUD, exceptions, and event reminders move EventFingerprint
        var ev = _f.Events.Add("일정", "2026-12-02T10:00", "2026-12-02T11:00", rrule: "FREQ=WEEKLY");
        string fp1 = watch.EventFingerprint();
        Assert.NotEqual(baseFp, fp1);

        _f.Clock.Advance();
        _f.Events.Update(ev with { Title = "수정한 일정" });
        string fp2 = watch.EventFingerprint();
        Assert.NotEqual(fp1, fp2);

        _f.Events.AddException(ev.Id, new DateOnly(2026, 12, 9));
        string fp3 = watch.EventFingerprint();
        Assert.NotEqual(fp2, fp3);

        var rem = _f.Reminders.Add(ReminderOwner.Event, ev.Id, 15);
        string fp4 = watch.EventFingerprint();
        Assert.NotEqual(fp3, fp4);

        // Firing reminder does not move EventFingerprint
        _f.Reminders.MarkFired(rem.Id, _f.Clock.NowMs + 500);
        Assert.Equal(fp4, watch.EventFingerprint());

        _f.Clock.Advance();
        _f.Events.SoftDelete(ev.Id);
        Assert.NotEqual(fp4, watch.EventFingerprint());
    }

    [Fact]
    public void The_gate_waits_for_edits_to_stop_and_ignores_what_a_sync_brought_in()
    {
        var gate = new QuickSyncGate();
        Assert.False(gate.Observe("a"));                                         // first look: baseline only
        Assert.False(gate.Observe("a"));                                         // nothing edited
        Assert.False(gate.Observe("b"));                                         // edited - but maybe still typing
        Assert.False(gate.Observe("c"));                                         // still changing
        Assert.True(gate.Observe("c"));                                          // stopped: sync now
        gate.MarkSynced("d");                                                    // the sync also brought changes from elsewhere
        Assert.False(gate.Observe("d"));
        Assert.False(gate.Observe("d"));
        Assert.False(gate.Observe("e"));
        Assert.True(gate.Observe("e"));
        Assert.True(gate.Observe("e"));                                          // a failed sync (no MarkSynced) asks again; the caller backs off
    }

    [Fact]
    public void IsDirty_triggers_immediately_without_waiting_for_a_second_observation()
    {
        var gate = new QuickSyncGate();
        Assert.False(gate.IsDirty("a"));                                         // baseline only
        Assert.False(gate.IsDirty("a"));                                         // unchanged
        Assert.True(gate.IsDirty("b"));                                          // immediately dirty on first change
        gate.MarkSynced("b");
        Assert.False(gate.IsDirty("b"));                                         // clean after sync
        Assert.True(gate.IsDirty("c"));                                          // immediately dirty again
    }

    [Fact]
    public async Task SyncedFingerprint_detects_edit_made_while_push_is_in_flight()
    {
        string holidaysPath = _f.TempFile("holidays.json");
        var watch = new ChangeWatch(_f.Db, holidaysPath);
        var gate = new QuickSyncGate();
        var inner = new MemoryFolderRemote();
        var snap = new CalendarSnapshot(_f.Db, _f.Clock, holidaysPath);
        var opts = new FolderSyncOptions("mem://calendar", CalendarFolderLayout.DefaultFolder, _f.TempFile("base.json"), _f.TempFile("backup"), "PC");

        // User adds Event A -> sync starts -> while PushAsync is in flight, user adds Event B
        _f.Events.Add("일정 A", "2026-12-02T10:00", "2026-12-02T11:00");
        bool editedDuringPush = false;
        var remote = new PushHookRemote(inner, () =>
        {
            if (editedDuringPush) return;
            editedDuringPush = true;
            _f.Clock.Advance();
            _f.Events.Add("푸시 도중 추가한 일정 B", "2026-12-02T14:00", "2026-12-02T15:00");
        });

        var report1 = await new CalendarFolderSync(_f.Db, snap).RunAsync(remote, opts, CancellationToken.None);
        Assert.True(report1.Pushed);
        Assert.NotNull(report1.SyncedFingerprint);

        // Recording SyncedFingerprint (captured before PushAsync) leaves Event B detected as dirty!
        gate.MarkSynced(report1.SyncedFingerprint!);
        Assert.True(gate.IsDirty(watch.Fingerprint()));

        // Follow-up sync pushes Event B and leaves the gate clean.
        var report2 = await new CalendarFolderSync(_f.Db, snap).RunAsync(remote, opts, CancellationToken.None);
        Assert.Equal(1, report2.Sent);
        Assert.True(report2.Pushed);
        gate.MarkSynced(report2.SyncedFingerprint!);
        Assert.False(gate.IsDirty(watch.Fingerprint()));
    }

    [Fact]
    public async Task FileSystemWatcher_detects_sqlite_wal_crud_immediately()
    {
        string fullDb = Path.GetFullPath(_f.Db.Path);
        string dir = Path.GetDirectoryName(fullDb)!;
        string dbName = Path.GetFileName(fullDb);
        string walName = dbName + "-wal";

        var signal = new SemaphoreSlim(0);
        void OnEvent(string? name)
        {
            if (string.Equals(name, dbName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, walName, StringComparison.OrdinalIgnoreCase))
                signal.Release();
        }

        using var watcher = new FileSystemWatcher(dir)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            IncludeSubdirectories = false,
        };
        watcher.Changed += (_, e) => OnEvent(e.Name);
        watcher.Created += (_, e) => OnEvent(e.Name);
        watcher.Renamed += (_, e) => OnEvent(e.Name);
        watcher.EnableRaisingEvents = true;

        void Drain() { while (signal.Wait(0)) { } }

        // 1. Create
        Drain();
        var ev = _f.Events.Add("즉시 감지 일정", "2026-12-02T10:00", "2026-12-02T11:00");
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(3)), "Create did not trigger FileSystemWatcher");

        // 2. Update (WAL file already exists)
        await Task.Delay(50);
        Drain();
        _f.Clock.Advance();
        _f.Events.Update(ev with { Title = "즉시 감지 수정" });
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(3)), "Update did not trigger FileSystemWatcher");

        // 3. Delete
        await Task.Delay(50);
        Drain();
        _f.Clock.Advance();
        _f.Events.SoftDelete(ev.Id);
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(3)), "Delete did not trigger FileSystemWatcher");
    }

    [Fact]
    public void WriteFileAtomic_overwrites_readonly_target()
    {
        string path = _f.TempFile("base.json");
        File.WriteAllText(path, "{\"old\":true}");
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        try
        {
            CalendarSnapshot.WriteFileAtomic(path, "{\"new\":true}");
            Assert.Equal("{\"new\":true}", File.ReadAllText(path));
        }
        finally
        {
            if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    private sealed class PushHookRemote(ICalendarFolderRemote inner, Action onPush) : ICalendarFolderRemote
    {
        public Task<RemoteFolder> FetchAsync(CancellationToken ct) => inner.FetchAsync(ct);

        public async Task<PushOutcome> PushAsync(RemoteFolder from, FolderChanges changes, string message, CancellationToken ct)
        {
            onPush();
            return await inner.PushAsync(from, changes, message, ct);
        }
    }
}
