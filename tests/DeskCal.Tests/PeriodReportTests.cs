using DeskCal.Ai;
using DeskCal.Core;
using DeskCal.Core.Calendars;
using DeskCal.Data;

namespace DeskCal.Tests;

public class PeriodRangeTests
{
    [Fact]
    public void Month_quarter_halfyear_year_boundaries_and_leap_year()
    {
        var today = new DateOnly(2024, 2, 15); // leap year
        var m = PeriodRange.Of(PeriodKind.Month, today, today);
        Assert.Equal(new DateOnly(2024, 2, 1), m.From);
        Assert.Equal(new DateOnly(2024, 2, 29), m.To);
        Assert.True(m.IsInProgress);
        Assert.Equal(15, m.ElapsedDays);
        Assert.Equal(new DateOnly(2024, 2, 15), m.EffectiveTo);

        var q = PeriodRange.Of(PeriodKind.Quarter, new DateOnly(2026, 11, 30), new DateOnly(2026, 11, 30));
        Assert.Equal(new DateOnly(2026, 10, 1), q.From);
        Assert.Equal(new DateOnly(2026, 12, 31), q.To);
        Assert.Equal("2026년 4분기", q.Label);

        var h1 = PeriodRange.Of(PeriodKind.HalfYear, new DateOnly(2026, 3, 10), new DateOnly(2026, 11, 30));
        Assert.Equal(new DateOnly(2026, 1, 1), h1.From);
        Assert.Equal(new DateOnly(2026, 6, 30), h1.To);
        Assert.False(h1.IsInProgress);

        var y = PeriodRange.Of(PeriodKind.Year, new DateOnly(2026, 11, 30), new DateOnly(2026, 11, 30));
        Assert.Equal(new DateOnly(2026, 1, 1), y.From);
        Assert.Equal(new DateOnly(2026, 12, 31), y.To);

        var yoy = m.ComparisonRange(CompareMode.YearOverYear);
        Assert.Equal(new DateOnly(2023, 2, 1), yoy.From);
        Assert.Equal(new DateOnly(2023, 2, 28), yoy.To);
        Assert.Equal(new DateOnly(2023, 2, 15), m.ComparisonEffectiveTo(yoy));
    }
}

public sealed class PeriodReportTests : IDisposable
{
    private readonly DbFixture _f = new();
    private readonly TagRepository _tags;
    public PeriodReportTests() => _tags = new TagRepository(_f.Db, _f.Clock);
    public void Dispose() => _f.Dispose();

    [Fact]
    public void PeriodReportBuilder_computes_exact_kpis_topics_overlaps_allday_and_xlsx()
    {
        var work = _tags.Create("업무", "#4C8DFF", "💼", goal: new TagGoal(TagGoalKind.Count, 2, TagGoalPeriod.Week));
        var health = _tags.Create("건강", "#34C759", "🏃");

        // Timed events in Nov 2026:
        // 1) 11/02 09:00-11:00 (120m) #업무
        // 2) 11/02 10:00-11:30 (90m, overlaps 60m with #1 -> union 150m, sum 210m, clash 1) #업무
        // 3) 11/04 06:30-07:30 (60m, early morning) #건강
        // 4) 11/06-11/08 All-day multi-day trip (3 days, excluded from timed minutes!)
        var e1 = _f.Events.Add("기획 회의", "2026-11-02T09:00", "2026-11-02T11:00");
        var e2 = _f.Events.Add("디자인 리뷰", "2026-11-02T10:00", "2026-11-02T11:30");
        var e3 = _f.Events.Add("아침 러닝", "2026-11-04T06:30", "2026-11-04T07:30");
        var e4 = _f.Events.Add("제주 여행", "2026-11-06", "2026-11-08", allDay: true);
        _tags.SetEntityTags(EntityNames.Event, e1.Id, [work.Id]);
        _tags.SetEntityTags(EntityNames.Event, e2.Id, [work.Id]);
        _tags.SetEntityTags(EntityNames.Event, e3.Id, [health.Id]);

        // Items in Nov 2026: 2 done, 1 open -> 66.7%
        var i1 = _f.Items.Add("2026-11-02", "보고서 제출");
        var i2 = _f.Items.Add("2026-11-03", "스트레칭");
        var i3 = _f.Items.Add("2026-11-05", "영수증 정리");
        _f.Items.SetDone(i1.Id, true);
        _f.Items.SetDone(i2.Id, true);
        _tags.SetEntityTags(EntityNames.Item, i1.Id, [work.Id]);
        _tags.SetEntityTags(EntityNames.Item, i2.Id, [health.Id]);

        var builder = new PeriodReportBuilder(
            _f.Events, _f.Items, _tags, new ActivityRepository(_f.Db, _f.Clock),
            _f.Countdowns, new TimetableRepository(_f.Db, _f.Clock), _f.Settings, new KoreanDays());

        var range = PeriodRange.Of(PeriodKind.Month, new DateOnly(2026, 11, 30), new DateOnly(2026, 11, 30));
        var report = builder.Build(range);
        var cur = report.Current;

        Assert.Equal(4, cur.EventCount);
        Assert.Equal(270, cur.TimedEventMinutes);
        Assert.Equal(210, cur.UnionBusyMinutes);
        Assert.True(cur.HasOverlapDelta);
        Assert.Equal(1, cur.AllDayOrMultiDayCount);
        Assert.Equal(3, cur.AllDaySpanDays);
        Assert.Equal(3, cur.TodoTotal);
        Assert.Equal(2, cur.TodoDone);
        Assert.Equal(1, cur.Rhythm.ClashCount);
        Assert.Equal(1, cur.Rhythm.EarlyMorningEvents);
        Assert.False(cur.UsedColorFallback);

        var workRow = Assert.Single(cur.Topics, t => t.Id == work.Id);
        Assert.Equal(210, workRow.TimedMinutes);
        Assert.Equal(2, workRow.EventCount);
        Assert.NotNull(workRow.GoalLabel);

        // Excel export produces valid non-empty zip workbook
        using var ms = new MemoryStream();
        PeriodStatsCalculator.ExportXlsx(ms, report.Range.Label, cur);
        Assert.True(ms.Length > 500);
    }

    [Fact]
    public void Color_fallback_activates_when_no_tags_exist()
    {
        _f.Events.Add("미팅", "2026-11-10T10:00", "2026-11-10T11:00", color: "#4C8DFF");
        _f.Events.Add("운동", "2026-11-11T18:00", "2026-11-11T19:00", color: "#34C759");

        var builder = new PeriodReportBuilder(
            _f.Events, _f.Items, _tags, new ActivityRepository(_f.Db, _f.Clock),
            _f.Countdowns, new TimetableRepository(_f.Db, _f.Clock), _f.Settings, new KoreanDays());
        var report = builder.Build(PeriodRange.Of(PeriodKind.Month, new DateOnly(2026, 11, 30), new DateOnly(2026, 11, 30)));

        Assert.True(report.Current.UsedColorFallback);
        Assert.Equal(2, report.Current.Topics.Count);
    }

    [Fact]
    public void TagSuggester_matches_keywords_and_embedding_neighbors_without_mutating()
    {
        var work = _tags.Create("업무", "#4C8DFF", rules: new TagRules(["회의", "기획"]));
        var health = _tags.Create("건강", "#34C759", rules: new TagRules(["러닝"]));

        var tagged = _f.Items.Add("2026-11-10", "헬스장 상체 운동");
        _tags.SetEntityTags(EntityNames.Item, tagged.Id, [health.Id]);

        var uncKeyword = _f.Events.Add("주간 기획 회의", "2026-11-20T10:00", "2026-11-20T11:00");
        var uncEmbed = _f.Items.Add("2026-11-21", "피트니스 하체 운동");

        var embeds = new EmbeddingRepository(_f.Db, _f.Clock);
        embeds.UpsertMany([
            new EmbeddingRow(EmbeddingEntity.Item, tagged.Id, "m1", "h1", [1f, 0f, 0f]),
            new EmbeddingRow(EmbeddingEntity.Item, uncEmbed.Id, "m1", "h2", [0.95f, 0.31f, 0f]),
        ]);

        var sugs = TagSuggester.SuggestUncategorized(_f.Events, _f.Items, _tags, embeds, "m1");
        Assert.Contains(sugs, s => s.EntityId == uncKeyword.Id && s.SuggestedTag.Id == work.Id);
        Assert.Contains(sugs, s => s.EntityId == uncEmbed.Id && s.SuggestedTag.Id == health.Id);

        // Must never mutate database until user explicitly accepts
        Assert.Empty(_tags.GetEntityTagIds(EntityNames.Event, uncKeyword.Id));
        Assert.Empty(_tags.GetEntityTagIds(EntityNames.Item, uncEmbed.Id));
    }

    [Fact]
    public void PeriodNarrator_accepts_grounded_text_and_rejects_hallucinated_numbers()
    {
        var work = _tags.Create("업무", "#4C8DFF");
        var e1 = _f.Events.Add("회의", "2026-11-10T10:00", "2026-11-10T12:00");
        _tags.SetEntityTags(EntityNames.Event, e1.Id, [work.Id]);
        var builder = new PeriodReportBuilder(
            _f.Events, _f.Items, _tags, new ActivityRepository(_f.Db, _f.Clock),
            _f.Countdowns, new TimetableRepository(_f.Db, _f.Clock), _f.Settings, new KoreanDays());
        var report = builder.Build(PeriodRange.Of(PeriodKind.Month, new DateOnly(2026, 11, 30), new DateOnly(2026, 11, 30)));

        Assert.Null(PeriodNarrator.Check(report, "2026년 11월에는 일정 1건으로 총 2시간을 보냈습니다."));
        Assert.NotNull(PeriodNarrator.Check(report, "2026년 11월에는 일정 77건으로 총 2시간을 보냈습니다."));
    }
}
