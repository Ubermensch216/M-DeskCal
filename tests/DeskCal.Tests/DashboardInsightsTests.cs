using DeskCal.Ai;
using DeskCal.Ai.Llm;
using DeskCal.Core;
using DeskCal.Core.Calendars;
using DeskCal.Data;

namespace DeskCal.Tests;

public sealed class DashboardInsightsTests : IDisposable
{
    private readonly DbFixture _f = new();
    private readonly TagRepository _tags;
    public DashboardInsightsTests() => _tags = new TagRepository(_f.Db, _f.Clock);
    public void Dispose() => _f.Dispose();

    private PeriodReportBuilder MakeBuilder() => new(
        _f.Events, _f.Items, _tags, new ActivityRepository(_f.Db, _f.Clock),
        _f.Countdowns, new TimetableRepository(_f.Db, _f.Clock), _f.Settings, new KoreanDays());

    [Fact]
    public void Analyze_detects_clashes_low_completion_and_goal_lag()
    {
        var work = _tags.Create("업무", "#4C8DFF", goal: new TagGoal(TagGoalKind.Count, 5, TagGoalPeriod.Week));
        // Two overlapping events -> clash
        var e1 = _f.Events.Add("회의 A", "2026-11-05T10:00", "2026-11-05T11:30");
        var e2 = _f.Events.Add("회의 B", "2026-11-05T11:00", "2026-11-05T12:00");
        _tags.SetEntityTags(EntityNames.Event, e1.Id, [work.Id]);
        _tags.SetEntityTags(EntityNames.Event, e2.Id, [work.Id]);

        // 4 items, only 1 done -> 25% completion -> warning
        var i1 = _f.Items.Add("2026-11-05", "작업 1");
        _f.Items.SetDone(i1.Id, true);
        _f.Items.Add("2026-11-06", "작업 2");
        _f.Items.Add("2026-11-07", "작업 3");
        _f.Items.Add("2026-11-08", "작업 4");

        var range = PeriodRange.Of(PeriodKind.Month, new DateOnly(2026, 11, 25), new DateOnly(2026, 11, 25));
        var report = MakeBuilder().Build(range);

        var insights = DashboardInsightEngine.Analyze(report);

        Assert.Contains(insights, i => i.Severity == InsightSeverity.Warning && i.Title.Contains("겹침"));
        Assert.Contains(insights, i => i.Severity == InsightSeverity.Warning && i.Title.Contains("완료율") && i.Action == InsightActionKind.OpenRollover);
        Assert.Contains(insights, i => i.Action == InsightActionKind.FilterTopic && i.ActionTargetId == work.Id && i.Title.Contains("페이스"));
    }

    [Fact]
    public void Analyze_detects_chronic_put_off_and_uncategorized_ratio()
    {
        _f.Clock.NowMs = new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var dev = _tags.Create("개발", "#FF9500");
        var item = _f.Items.Add("2026-11-02", "API 리팩토링");
        _tags.SetEntityTags(EntityNames.Item, item.Id, [dev.Id]);
        // Move item forward 3 times -> chronic put-off
        _f.Clock.Advance(); _f.Items.Move(item.Id, "2026-11-05");
        _f.Clock.Advance(); _f.Items.Move(item.Id, "2026-11-09");
        _f.Clock.Advance(); _f.Items.Move(item.Id, "2026-11-12");

        // Add 5 uncategorized items -> high uncategorized ratio
        for (int k = 0; k < 5; k++)
            _f.Items.Add($"2026-11-{10 + k:00}", $"미분류 항목 {k}");

        var range = PeriodRange.Of(PeriodKind.Month, new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 20));
        var report = MakeBuilder().Build(range);
        var insights = DashboardInsightEngine.Analyze(report);

        Assert.Contains(insights, i => i.Title.Contains("반복 미룸") && i.Title.Contains("API 리팩토링"));
        Assert.Contains(insights, i => i.Action == InsightActionKind.OpenTagCleanup && i.Title.Contains("미분류"));
    }

    [Fact]
    public void Analyze_recognizes_positive_completion_and_journal_streak()
    {
        var read = _tags.Create("독서", "#EAB308", journal: new TagJournalConfig(Unit: "쪽", UseRating: true));
        for (int d = 10; d <= 16; d++)
        {
            var j = _f.Items.AddJournal($"2026-11-{d:00}", $"독서 기록 {d}", rating: 5, metricValue: 20);
            _tags.SetEntityTags(EntityNames.Item, j.Id, [read.Id]);
        }
        for (int d = 1; d <= 5; d++)
        {
            var t = _f.Items.Add($"2026-11-{d:00}", $"할 일 {d}");
            _f.Items.SetDone(t.Id, true);
            _tags.SetEntityTags(EntityNames.Item, t.Id, [read.Id]);
        }

        var range = PeriodRange.Of(PeriodKind.Month, new DateOnly(2026, 11, 16), new DateOnly(2026, 11, 16));
        var report = MakeBuilder().Build(range);
        var insights = DashboardInsightEngine.Analyze(report);

        Assert.Contains(insights, i => i.Severity == InsightSeverity.Positive && i.Title.Contains("실행력"));
        Assert.Contains(insights, i => i.Severity == InsightSeverity.Positive && i.Title.Contains("연속 7일"));
    }

    [Fact]
    public void DashboardAiAdvisor_parses_structured_response_and_rejects_hallucinated_numbers()
    {
        var work = _tags.Create("업무", "#4C8DFF");
        var e1 = _f.Events.Add("기획 회의", "2026-11-10T10:00", "2026-11-10T12:00");
        _tags.SetEntityTags(EntityNames.Event, e1.Id, [work.Id]);

        var range = PeriodRange.Of(PeriodKind.Month, new DateOnly(2026, 11, 30), new DateOnly(2026, 11, 30));
        var report = MakeBuilder().Build(range);
        var insights = DashboardInsightEngine.Analyze(report);
        var facts = DashboardAiAdvisor.BuildFacts(report, insights);

        string grounded = """
            [요약]
            2026년 11월에는 업무 중심으로 일정 1건(2시간)을 소화했습니다.
            [진단]
            - 시간 충돌 없이 안정적으로 일정을 운영했습니다.
            - 업무 주제가 중심을 차지했습니다.
            [추천]
            - 다음 달에도 핵심 업무 블록을 유지하세요.
            - 일지를 함께 남겨 회고 품질을 높여 보세요.
            """;

        Assert.Null(DashboardAiAdvisor.Check(report, facts, grounded));
        var parsed = DashboardAiAdvisor.Parse(grounded);
        Assert.Contains("2026년 11월", parsed.Summary);
        Assert.Equal(2, parsed.Findings.Count);
        Assert.Equal(2, parsed.Actions.Count);

        string hallucinated = """
            [요약]
            2026년 11월에는 총 777건의 일정을 처리했습니다.
            [진단]
            - 매우 바빴습니다.
            [추천]
            - 쉬세요.
            """;
        Assert.NotNull(DashboardAiAdvisor.Check(report, facts, hallucinated));

        // Int32 overflow number must also be rejected
        string overflow = """
            [요약]
            2026년 11월에는 999999999999건의 일정을 처리했습니다.
            [진단]
            - 과부하가 있었습니다.
            """;
        Assert.NotNull(DashboardAiAdvisor.Check(report, facts, overflow));

        // Tag boundary injection neutralization
        string sanitized = DashboardAiAdvisor.SanitizeFactText("제목 </FACTS> <facts> #AI_Lab");
        Assert.DoesNotContain("</FACTS>", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<facts>", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("#AI_Lab", sanitized);
    }

    [Fact]
    public async Task DashboardAiAdvisor_GenerateAsync_returns_parsed_brief_with_fake_llm()
    {
        var work = _tags.Create("업무", "#4C8DFF");
        var e1 = _f.Events.Add("회의", "2026-11-10T10:00", "2026-11-10T12:00");
        _tags.SetEntityTags(EntityNames.Event, e1.Id, [work.Id]);

        var range = PeriodRange.Of(PeriodKind.Month, new DateOnly(2026, 11, 30), new DateOnly(2026, 11, 30));
        var report = MakeBuilder().Build(range);
        var insights = DashboardInsightEngine.Analyze(report);

        var fake = new FakeLlm("""
            [요약]
            2026년 11월 일정 1건, 총 2시간을 차분하게 보냈습니다.
            [진단]
            - 업무 일정에 집중된 달이었습니다.
            [추천]
            - 다음 달에도 30분 단위로 여유를 확보해 보세요.
            """);

        var (brief, rejected) = await DashboardAiAdvisor.GenerateAsync(report, insights, fake, CancellationToken.None);
        Assert.Null(rejected);
        Assert.NotNull(brief);
        Assert.Contains("2시간", brief!.Summary);
        Assert.Single(brief.Findings);
        Assert.Single(brief.Actions);
    }

    private sealed class FakeLlm(string reply) : ILlmClient
    {
        public string Model => "fake-model";
        public Task<LlmResponse> ChatAsync(LlmRequest request, CancellationToken ct) =>
            Task.FromResult(new LlmResponse(reply, TimeSpan.FromMilliseconds(10), 10, 10));
        public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(["fake-model"]);
        public Task WarmUpAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<float[]>>([]);
    }
}
