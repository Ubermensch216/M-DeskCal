using DeskCal.Core;
using DeskCal.Data;

namespace DeskCal.Tests;

/// <summary>D5: the desktop syncs shortly after local edits. The fingerprint must notice every kind of edit; the gate must wait for edits to stop.</summary>
public sealed class QuickSyncTests : IDisposable
{
    private readonly DbFixture _f = new();
    public void Dispose() => _f.Dispose();

    [Fact]
    public void Every_kind_of_edit_changes_the_fingerprint()
    {
        var watch = new ChangeWatch(_f.Db);
        var steps = new List<(string What, Action Edit)>();
        Item item = null!; EventEntry ev = null!; Countdown cd = null!;
        steps.Add(("할 일 추가", () => item = _f.Items.Add("2026-12-01", "할 일")));
        steps.Add(("할 일 수정", () => { _f.Clock.Advance(); _f.Items.UpdateContent(item.Id, "고침"); }));
        steps.Add(("할 일 완료", () => { _f.Clock.Advance(); _f.Items.SetDone(item.Id, true); }));
        steps.Add(("알림 추가", () => _f.Reminders.Add(ReminderOwner.Item, item.Id, 10, "09:00")));
        steps.Add(("일정 추가", () => ev = _f.Events.Add("회의", "2026-12-02T10:00", "2026-12-02T11:00", rrule: "FREQ=WEEKLY")));
        steps.Add(("이 날만 건너뛰기", () => _f.Events.AddException(ev.Id, new DateOnly(2026, 12, 9))));
        steps.Add(("메모 추가", () => _f.Notes.Add("메모", "내용")));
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
}
