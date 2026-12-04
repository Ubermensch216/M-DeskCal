using DeskCal.Core;
using DeskCal.Data;

namespace DeskCal.Tests;

public class TagSyntaxTests
{
    [Theory]
    [InlineData("운동", "운동")]
    [InlineData("#운동", "운동")]
    [InlineData("  #업무/프로젝트A  ", "업무/프로젝트A")]
    [InlineData("#Work_1-a", "Work_1-a")]
    [InlineData("C++", "C++")]
    [InlineData("#C#", "C#")]
    [InlineData(".NET", ".NET")]
    [InlineData("Node.js", "Node.js")]
    [InlineData("R&D", "R&D")]
    [InlineData("UI|UX", "UI|UX")]
    [InlineData("업무·회의", "업무·회의")]
    [InlineData("업무(A)", "업무(A)")]
    [InlineData("[긴급]", "[긴급]")]
    [InlineData("(개인)", "(개인)")]
    [InlineData("★중요", "★중요")]
    [InlineData("!긴급", "!긴급")]
    [InlineData("@집", "@집")]
    [InlineData("업무:1", "업무:1")]
    [InlineData("일상~", "일상~")]
    [InlineData("할인50%", "할인50%")]
    [InlineData("🔥집중", "🔥집중")]
    [InlineData("#3층", null)]
    [InlineData("#2026", null)]
    [InlineData("", null)]
    [InlineData("###", null)]
    [InlineData("#/#", null)]
    [InlineData("#a//b", null)]
    [InlineData("#공백 포함", null)]
    [InlineData("업무,회의", null)]
    [InlineData("업무;회의", null)]
    [InlineData("줄\n바꿈", null)]
    public void NormalizeName_validates_and_normalizes(string input, string? expected) =>
        Assert.Equal(expected, TagSyntax.NormalizeName(input));

    [Fact]
    public void Parse_extracts_tags_ignores_urls_numbers_and_escapes()
    {
        var r = TagSyntax.Parse("#운동 아침 달리기 #건강 https://example.com/a#sec #3층 \\#문자 그대로");
        Assert.Equal("아침 달리기 https://example.com/a#sec #3층 #문자 그대로", r.CleanText);
        Assert.Equal(["운동", "건강"], r.TagNames);
    }

    [Fact]
    public void Parse_supports_special_characters_and_balanced_brackets()
    {
        var r = TagSyntax.Parse("개발 #C++ #C# #.NET #R&D #업무(A) #[긴급] #★중요 #업무·회의");
        Assert.Equal("개발", r.CleanText);
        Assert.Equal(["C++", "C#", ".NET", "R&D", "업무(A)", "[긴급]", "★중요", "업무·회의"], r.TagNames);

        var enclosed = TagSyntax.Parse("회의 (#업무) [#건강] {#개인}");
        Assert.Equal("회의 () [] {}", enclosed.CleanText);
        Assert.Equal(["업무", "건강", "개인"], enclosed.TagNames);

        var nested = TagSyntax.Parse("회의 (#업무(A)) [#[긴급]]");
        Assert.Equal("회의 () []", nested.CleanText);
        Assert.Equal(["업무(A)", "[긴급]"], nested.TagNames);

        var comma = TagSyntax.Parse("할일 #운동, #건강; #C++");
        Assert.Equal(["운동", "건강", "C++"], comma.TagNames);

        var ignored = TagSyntax.Parse("### 제목 #/settings #3층 C# 공부");
        Assert.Equal("### 제목 #/settings #3층 C# 공부", ignored.CleanText);
        Assert.Empty(ignored.TagNames);
    }

    [Theory]
    [InlineData("C++")]
    [InlineData("C#")]
    [InlineData(".NET")]
    [InlineData("R&D")]
    [InlineData("UI|UX")]
    [InlineData("업무(A)")]
    [InlineData("[긴급]")]
    [InlineData("★중요")]
    [InlineData("!긴급")]
    [InlineData(":)")]
    [InlineData("🔥집중")]
    public void FormatInline_and_Parse_roundtrip_special_character_tags(string tagName)
    {
        string formatted = TagSyntax.FormatInline("할 일", [tagName]);
        var parsed = TagSyntax.Parse(formatted);
        Assert.Equal("할 일", parsed.CleanText);
        Assert.Equal([tagName], parsed.TagNames);
    }

    [Fact]
    public void Parse_deduplicates_case_insensitively_and_normalizes_nfc()
    {
        string nfd = "운동".Normalize(System.Text.NormalizationForm.FormD);
        var r = TagSyntax.Parse($"#Work #work #{nfd} #운동 보고서");
        Assert.Equal("보고서", r.CleanText);
        Assert.Equal(2, r.TagNames.Count);
        Assert.Equal("Work", r.TagNames[0]);
        Assert.Equal("운동", r.TagNames[1]);
    }

    [Fact]
    public void FormatInline_and_FindActiveHashToken_work()
    {
        Assert.Equal("아침 달리기 #운동 #건강", TagSyntax.FormatInline("아침 달리기", ["운동", "건강"]));
        Assert.Equal((7, "운"), TagSyntax.FindActiveHashToken("아침 달리기 #운", 9));
        Assert.Equal((0, ""), TagSyntax.FindActiveHashToken("#", 1));
        Assert.Equal((3, "C#"), TagSyntax.FindActiveHashToken("개발 #C#", 6));
        Assert.Equal((3, "C++"), TagSyntax.FindActiveHashToken("개발 #C++", 7));
        Assert.Equal((0, "[긴"), TagSyntax.FindActiveHashToken("#[긴", 3));
        Assert.Equal((0, "업무(A"), TagSyntax.FindActiveHashToken("#업무(A", 5));
        Assert.Equal((0, "★"), TagSyntax.FindActiveHashToken("#★", 2));
        Assert.Equal((1, "운"), TagSyntax.FindActiveHashToken("(#운", 3));
        Assert.Null(TagSyntax.FindActiveHashToken("https://a.com/#x", 16));
        Assert.Null(TagSyntax.FindActiveHashToken("층수 #3", 5));
        Assert.Null(TagSyntax.FindActiveHashToken("\\#운", 3));
        Assert.Null(TagSyntax.FindActiveHashToken("###", 3));
        Assert.Null(TagSyntax.FindActiveHashToken("#/a", 3));
    }
}

public sealed class TagRepositoryTests : IDisposable
{
    private readonly DbFixture _f = new();
    private readonly TagRepository _tags;
    public TagRepositoryTests() => _tags = new TagRepository(_f.Db, _f.Clock);
    public void Dispose() => _f.Dispose();

    [Fact]
    public void Create_rename_reorder_archive_merge_and_delete_work()
    {
        var a = _tags.Create("업무", "#4C8DFF", "💼");
        var b = _tags.Create("회의", "#AF52DE", "🤝");
        Assert.Throws<InvalidOperationException>(() => _tags.Create("업무"));

        var ev = _f.Events.Add("주간 미팅", "2026-11-30T10:00", "2026-11-30T11:00");
        var it = _f.Items.Add("2026-11-30", "보고서 작성");
        _tags.SetEntityTags(EntityNames.Event, ev.Id, [a.Id, b.Id]);
        _tags.SetEntityTags(EntityNames.Item, it.Id, [b.Id]);

        Assert.Equal([a.Id, b.Id], _tags.GetEntityTagIds(EntityNames.Event, ev.Id));
        var counts = _tags.GetUsageCounts();
        Assert.Equal((1, 0), counts[a.Id]);
        Assert.Equal((1, 1), counts[b.Id]);

        Assert.True(_tags.Rename(a.Id, "프로젝트"));
        Assert.Equal("프로젝트", _tags.GetEntityTags(EntityNames.Event, ev.Id)[0].Name);

        _tags.Reorder([b.Id, a.Id]);
        Assert.Equal([b.Id, a.Id], _tags.List().Select(t => t.Id).ToList());

        Assert.True(_tags.SetArchived(b.Id, true));
        Assert.Single(_tags.List(includeArchived: false));

        // Merge b into a: item gets a, event keeps a without duplicate
        Assert.True(_tags.Merge(b.Id, a.Id));
        Assert.Equal([a.Id], _tags.GetEntityTagIds(EntityNames.Item, it.Id));
        Assert.Equal([a.Id], _tags.GetEntityTagIds(EntityNames.Event, ev.Id));
        Assert.Single(_tags.List(includeArchived: true));

        // Delete a: entries remain alive and become uncategorized
        Assert.True(_tags.SoftDelete(a.Id));
        Assert.Empty(_tags.GetEntityTagIds(EntityNames.Item, it.Id));
        Assert.NotNull(_f.Items.Get(it.Id));
    }

    [Fact]
    public void Create_and_update_roundtrip_goal_journal_and_rules_without_reflection()
    {
        var created = _tags.Create(
            "DEV",
            "#FF9500",
            "💻",
            isPrivate: true,
            goal: new TagGoal(TagGoalKind.Minutes, 300, TagGoalPeriod.Week),
            journal: new TagJournalConfig(PromptOnComplete: true, Prompt: "오늘 배운 점", Unit: "시간", UseRating: true, DefaultJournal: false),
            rules: new TagRules(["개발", "코딩"]));

        var loaded = _tags.Get(created.Id)!;
        Assert.Equal("DEV", loaded.Name);
        Assert.Equal("💻", loaded.Icon);
        Assert.True(loaded.IsPrivate);
        Assert.Equal(new TagGoal(TagGoalKind.Minutes, 300, TagGoalPeriod.Week), loaded.Goal);
        Assert.Equal(new TagJournalConfig(true, "오늘 배운 점", "시간", true, false), loaded.Journal);
        Assert.Equal(["개발", "코딩"], loaded.Rules?.Keywords);

        Assert.True(_tags.Update(loaded with { Rules = new TagRules(["개발", "코딩", "배포"]) }));
        Assert.Equal(["개발", "코딩", "배포"], _tags.Get(created.Id)!.Rules?.Keywords);
    }

    [Fact]
    public void Event_series_split_and_item_series_inherit_tags()
    {
        var work = _tags.Create("업무", "#4C8DFF");
        var series = new EventSeriesService(_f.Db, _f.Clock);
        var ev = series.Create(new EventDraft("스탠드업", "", new DateOnly(2026, 11, 2), new TimeOnly(9, 30),
            null, new TimeOnly(10, 0), new RecurrenceRule { Kind = RepeatKind.Weekly }, null, [], TagIds: [work.Id]));

        var loaded = series.Load(ev.Id)!;
        Assert.Equal([work.Id], loaded.TagIds);

        var single = series.UpdateThis(ev.Id, new DateOnly(2026, 11, 9), loaded with { StartDate = new DateOnly(2026, 11, 9), EndDate = new DateOnly(2026, 11, 9), Title = "특별 스탠드업" })!;
        Assert.Equal([work.Id], _tags.GetEntityTagIds(EntityNames.Event, single.Id));

        var it = _f.Items.Add("2026-11-02", "운동하기");
        _tags.SetEntityTags(EntityNames.Item, it.Id, [work.Id]);
        var itemSeries = new ItemSeriesRepository(_f.Db, _f.Clock);
        int created = itemSeries.SetRepeat(it.Id, new RecurrenceRule { Kind = RepeatKind.Weekly, Count = 3 }, new DateOnly(2026, 11, 2));
        Assert.Equal(2, created);
        var occs = _f.Items.GetRange("2026-11-02", "2026-11-30");
        Assert.Equal(3, occs.Count);
        Assert.All(occs, o => Assert.Equal([work.Id], _tags.GetEntityTagIds(EntityNames.Item, o.Id)));
    }

    [Fact]
    public void CalendarSnapshot_roundtrips_tags_and_assignments()
    {
        using var b = new DbFixture();
        var tag = _tags.Create("건강", "#34C759", "🏃", isPrivate: true, goal: new TagGoal(TagGoalKind.Count, 3, TagGoalPeriod.Week));
        var it = _f.Items.Add("2026-11-20", "러닝");
        var ev = _f.Events.Add("헬스", "2026-11-20T07:00", "2026-11-20T08:00");
        _tags.SetEntityTags(EntityNames.Item, it.Id, [tag.Id]);
        _tags.SetEntityTags(EntityNames.Event, ev.Id, [tag.Id]);

        var snapA = new CalendarSnapshot(_f.Db, _f.Clock, _f.TempFile("h.json"));
        var snapB = new CalendarSnapshot(b.Db, b.Clock, b.TempFile("h.json"));
        var docs = snapA.Collect();
        Assert.Contains($"tags/{tag.Id}", docs.Docs.Keys);
        Assert.All(docs.Docs.Values, d => Assert.Equal(d.Text, CalendarSnapshot.ParseRemote(CalendarSnapshot.KindOf(d.Key), d.Text).Text));

        var applied = snapB.Apply(docs.Docs.Values.ToList(), [], new Dictionary<string, string>());
        Assert.Empty(applied.Skipped);

        var tagsB = new TagRepository(b.Db, b.Clock);
        var tB = tagsB.Get(tag.Id)!;
        Assert.Equal("건강", tB.Name);
        Assert.Equal("🏃", tB.Icon);
        Assert.True(tB.IsPrivate);
        Assert.Equal(3, tB.Goal?.Target);
        Assert.Equal([tag.Id], tagsB.GetEntityTagIds(EntityNames.Item, it.Id));
        Assert.Equal([tag.Id], tagsB.GetEntityTagIds(EntityNames.Event, ev.Id));
    }

    [Fact]
    public void ApplyPreset_seeds_once_without_duplicates()
    {
        int n1 = _tags.ApplyPreset(TagPresets.Worker);
        int n2 = _tags.ApplyPreset(TagPresets.Worker);
        Assert.Equal(TagPresets.Worker.Count, n1);
        Assert.Equal(0, n2);
    }

    [Fact]
    public void Search_and_query_filter_by_hash_tag()
    {
        var work = _tags.Create("업무", "#4C8DFF");
        var health = _tags.Create("건강", "#34C759");
        var e1 = _f.Events.Add("주간 회의", "2026-11-30T10:00", "2026-11-30T11:00");
        var e2 = _f.Events.Add("아침 러닝", "2026-11-30T07:00", "2026-11-30T08:00");
        var i1 = _f.Items.Add("2026-11-30", "보고서 작성");
        _tags.SetEntityTags(EntityNames.Event, e1.Id, [work.Id]);
        _tags.SetEntityTags(EntityNames.Event, e2.Id, [health.Id]);
        _tags.SetEntityTags(EntityNames.Item, i1.Id, [work.Id]);

        var search = new SearchService(_f.Items, _f.Events, null, _tags);
        var hits = search.Run(new SearchQuery("#업무"));
        Assert.Equal(2, hits.Count);
        Assert.DoesNotContain(hits, h => h.Id == e2.Id);

        var qr = DeskCal.Ai.Intent.KoreanQueryParser.Parse("이번 주 #건강 일정 보여줘", new DateOnly(2026, 11, 30), DayOfWeek.Monday)!;
        Assert.Equal(["건강"], qr.TagNames);
        var qs = new DeskCal.Ai.Intent.QueryService(_f.Events, _f.Items, tags: _tags);
        var rows = qs.Run(qr);
        Assert.Single(rows);
        Assert.Equal("아침 러닝", rows[0].Title);

        var parsed = DeskCal.Ai.Intent.KoreanEventParser.Parse("#운동 내일 오후 2시 헬스 1시간", new DateOnly(2026, 11, 30), DayOfWeek.Monday);
        Assert.True(parsed.IsComplete);
        Assert.Equal("헬스", parsed.Event.Title);
        Assert.Equal(["운동"], parsed.Event.Tags);
    }

    [Fact]
    public void Exchange_ics_csv_json_roundtrip_preserves_tags()
    {
        var work = _tags.Create("업무", "#4C8DFF", "💼");
        var e1 = _f.Events.Add("기획 회의", "2026-11-30T10:00", "2026-11-30T11:00");
        var i1 = _f.Items.Add("2026-11-30", "자료 준비");
        _tags.SetEntityTags(EntityNames.Event, e1.Id, [work.Id]);
        _tags.SetEntityTags(EntityNames.Item, i1.Id, [work.Id]);

        var svc = new ExchangeService(_f.Db, _f.Clock);
        var bundle = svc.Collect();
        Assert.Equal(["업무"], bundle.Events.Single().Tags);
        Assert.Equal(["업무"], bundle.Items.Single().Tags);
        Assert.Single(bundle.Tags!);

        // ICS roundtrip via CATEGORIES
        string ics = DeskCal.Core.Exchange.IcsExchange.Write(bundle, DateTime.UtcNow);
        Assert.Contains("CATEGORIES:업무", ics);
        var fromIcs = DeskCal.Core.Exchange.IcsExchange.Read(ics);
        Assert.Equal(["업무"], fromIcs.Bundle.Events.Single().Tags);
        Assert.Equal(["업무"], fromIcs.Bundle.Items.Single().Tags);

        // CSV roundtrip via tags column
        string csv = DeskCal.Core.Exchange.CsvExchange.Write(bundle);
        var fromCsv = DeskCal.Core.Exchange.CsvExchange.Read(csv);
        Assert.Equal(["업무"], fromCsv.Bundle.Events.Single().Tags);
        Assert.Equal(["업무"], fromCsv.Bundle.Items.Single().Tags);

        // JSON backup import into fresh DB
        string json = DeskCal.Core.Exchange.JsonExchange.Write(bundle, DateTimeOffset.UtcNow);
        var fromJson = DeskCal.Core.Exchange.JsonExchange.Read(json);
        using var b = new DbFixture();
        new ExchangeService(b.Db, b.Clock).Apply(fromJson.Bundle);
        var tagsB = new TagRepository(b.Db, b.Clock);
        Assert.Equal("업무", Assert.Single(tagsB.GetEntityTags(EntityNames.Event, e1.Id)).Name);
        Assert.Equal("업무", Assert.Single(tagsB.GetEntityTags(EntityNames.Item, i1.Id)).Name);
    }

    [Fact]
    public void Unified_journal_items_excluded_from_rollover_and_tracked_in_period_and_sync()
    {
        var book = _tags.Create("독서", "#EAB308", "📚", journal: new TagJournalConfig(Unit: "쪽", UseRating: true, DefaultJournal: true));
        var j1 = _f.Items.AddJournal("2026-11-28", "데미안 40쪽", rating: 5, metricValue: 40);
        var j2 = _f.Items.AddJournal("2026-11-29", "데미안 60쪽", rating: 4, metricValue: 60);
        var j3 = _f.Items.AddJournal("2025-11-30", "작년 오늘 기록", rating: 5);
        var todo = _f.Items.Add("2026-11-28", "미완료 할 일");
        _tags.SetEntityTags(EntityNames.Item, j1.Id, [book.Id]);
        _tags.SetEntityTags(EntityNames.Item, j2.Id, [book.Id]);
        _tags.SetEntityTags(EntityNames.Item, j3.Id, [book.Id]);

        // Rollover must NOT include journal items!
        var overdue = RolloverPlanner.FindOverdue(_f.Items.GetRange("2026-11-01", "2026-11-29"), new DateOnly(2026, 11, 30));
        Assert.Single(overdue);
        Assert.Equal(todo.Id, overdue[0].Id);

        // On This Day returns last year's entry
        var otd = _f.Items.GetOnThisDay(new DateOnly(2026, 11, 30));
        Assert.Single(otd);
        Assert.Equal("작년 오늘 기록", otd[0].Content);

        // Streaks calculation
        var (cur, longest) = PeriodStatsCalculator.ComputeStreaks([new(2026, 11, 28), new(2026, 11, 29)], new DateOnly(2026, 11, 30));
        Assert.Equal(2, cur);
        Assert.Equal(2, longest);

        // Period report separates journal from todo completion
        var report = new DeskCal.Ai.PeriodReportBuilder(
            _f.Events, _f.Items, _tags, new ActivityRepository(_f.Db, _f.Clock),
            _f.Countdowns, new TimetableRepository(_f.Db, _f.Clock), _f.Settings, new DeskCal.Core.Calendars.KoreanDays())
            .Build(PeriodRange.Of(PeriodKind.Month, new DateOnly(2026, 11, 30), new DateOnly(2026, 11, 30)));
        Assert.Equal(1, report.Current.TodoTotal);
        Assert.Equal(2, report.Current.JournalCount);
        Assert.NotNull(report.Current.Journal);
        Assert.Equal(100, report.Current.Journal!.ByTopic.Single().MetricSum);
        Assert.Equal(4.5, report.Current.Journal.AvgRating!.Value, 2);

        // Git sync snapshot roundtrips journal kind, rating, metricValue
        using var b = new DbFixture();
        var snapA = new CalendarSnapshot(_f.Db, _f.Clock, _f.TempFile("h.json"));
        var snapB = new CalendarSnapshot(b.Db, b.Clock, b.TempFile("h.json"));
        snapB.Apply(snapA.Collect().Docs.Values.ToList(), [], new Dictionary<string, string>());
        var j1B = b.Items.Get(j1.Id)!;
        Assert.True(j1B.IsJournal);
        Assert.Equal(5, j1B.Rating);
        Assert.Equal(40, j1B.MetricValue);
    }

    [Fact]
    public void Special_character_tags_roundtrip_across_repo_search_sync_and_exchange()
    {
        var cpp = _tags.Create("C++", "#4C8DFF");
        var csharp = _tags.Create("C#", "#34C759");
        var uiux = _tags.Create("UI|UX", "#FF9500");
        var urgent = _tags.Create("[긴급]", "#FF3B30");
        var bs = _tags.Create(@"a\b", "#AF52DE");

        var ev = _f.Events.Add("스터디", "2026-11-30T10:00", "2026-11-30T11:00");
        var it = _f.Items.Add("2026-11-30", "배포 준비");
        _tags.SetEntityTags(EntityNames.Event, ev.Id, [cpp.Id, csharp.Id, uiux.Id]);
        _tags.SetEntityTags(EntityNames.Item, it.Id, [urgent.Id, bs.Id]);

        // Search and Korean query
        var search = new SearchService(_f.Items, _f.Events, null, _tags);
        Assert.Single(search.Run(new SearchQuery("#C++")));
        Assert.Single(search.Run(new SearchQuery("#C#")));
        Assert.Single(search.Run(new SearchQuery("#[긴급]")));

        var qr = DeskCal.Ai.Intent.KoreanQueryParser.Parse("이번 주 #C++ 일정 보여줘", new DateOnly(2026, 11, 30), DayOfWeek.Monday)!;
        Assert.Equal(["C++"], qr.TagNames);
        Assert.Single(new DeskCal.Ai.Intent.QueryService(_f.Events, _f.Items, tags: _tags).Run(qr));

        // Sync snapshot roundtrip
        using var b = new DbFixture();
        var snapA = new CalendarSnapshot(_f.Db, _f.Clock, _f.TempFile("h.json"));
        var snapB = new CalendarSnapshot(b.Db, b.Clock, b.TempFile("h.json"));
        var applied = snapB.Apply(snapA.Collect().Docs.Values.ToList(), [], new Dictionary<string, string>());
        Assert.Empty(applied.Skipped);
        var tagsB = new TagRepository(b.Db, b.Clock);
        Assert.Equal(["C++", "C#", "UI|UX"], tagsB.GetEntityTags(EntityNames.Event, ev.Id).Select(t => t.Name).ToList());
        Assert.Equal(["[긴급]", @"a\b"], tagsB.GetEntityTags(EntityNames.Item, it.Id).Select(t => t.Name).ToList());

        // ICS / CSV / JSON exchange roundtrip
        var bundle = new ExchangeService(_f.Db, _f.Clock).Collect();
        var fromIcs = DeskCal.Core.Exchange.IcsExchange.Read(DeskCal.Core.Exchange.IcsExchange.Write(bundle, DateTime.UtcNow));
        Assert.Equal(["C++", "C#", "UI|UX"], fromIcs.Bundle.Events.Single().Tags);
        Assert.Equal(["[긴급]", @"a\b"], fromIcs.Bundle.Items.Single().Tags);

        var fromCsv = DeskCal.Core.Exchange.CsvExchange.Read(DeskCal.Core.Exchange.CsvExchange.Write(bundle));
        Assert.Equal(["C++", "C#", "UI|UX"], fromCsv.Bundle.Events.Single().Tags);
        Assert.Equal(["[긴급]", @"a\b"], fromCsv.Bundle.Items.Single().Tags);
    }
}
