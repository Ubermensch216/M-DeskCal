using System.Globalization;
using DeskCal.Core.Exchange;

namespace DeskCal.Core;

/// <summary>Lightweight activity entry input for pure core aggregation (mirrors DeskCal.Data.ActivityEntry).</summary>
public readonly record struct PeriodActivity(string ItemId, string Kind, long At, string? Day, string? ToDay);

public sealed record TopicBreakdownRow(
    string Id,
    string Name,
    string Color,
    string? Icon,
    int EventCount,
    int TimedMinutes,
    int TodoTotal,
    int TodoDone,
    double ShareOfMinutes,
    double ShareOfCount,
    int? GoalTarget = null,
    int? GoalAchieved = null,
    string? GoalLabel = null)
{
    public double? TodoRate => TodoTotal > 0 ? (double)TodoDone / TodoTotal : null;
}

public sealed record TrendBucket(
    string Label,
    DateOnly From,
    DateOnly To,
    int EventCount,
    int TimedMinutes,
    int TodoTotal,
    int TodoDone,
    IReadOnlyDictionary<string, int> MinutesByTopic);

public sealed record DaySummaryPoint(DateOnly Day, int EventCount, int Minutes);
public sealed record WeekSummaryPoint(DateOnly WeekStart, int EventCount, int Minutes);

public sealed record DayHeat(DateOnly Day, int EventCount, int Minutes, int TodoTotal, int TodoDone, int JournalCount, int Intensity);

public sealed record PutOffSummary(string ItemId, string Content, string FromDay, string ToDay, int Times);

public sealed record SeriesAdherenceRow(string SeriesId, string SampleContent, int Total, int Done)
{
    public double Rate => Total > 0 ? (double)Done / Total : 0;
}

public sealed record RhythmStats(
    int[,] WeekdayHourHeat,
    IReadOnlyList<DaySummaryPoint> BusiestDays,
    IReadOnlyList<WeekSummaryPoint> BusiestWeeks,
    int Workdays,
    double FreeRatio,
    int AvgLongestFreeMinutes,
    int FragmentedGaps,
    int WeekendOrHolidayEvents,
    int EarlyMorningEvents,
    int LateNightEvents,
    int ClashCount);

public sealed record JournalTopicSummary(
    string TagId, string Name, string Color, string? Icon,
    int EntryCount, int ActiveDays, int CurrentStreak, int LongestStreak,
    double? AvgRating, double? MetricSum, string? MetricUnit);

public sealed record JournalExcerpt(DateOnly Day, string TopicName, string Color, string Content, int? Rating, double? MetricValue, string? Unit);

public sealed record JournalPeriodStats(
    int TotalEntries, int ActiveDays, int CurrentStreak, int LongestStreak,
    double? AvgRating,
    IReadOnlyList<JournalTopicSummary> ByTopic,
    IReadOnlyList<JournalExcerpt> Excerpts);

public sealed record PeriodHighlights(
    IReadOnlyList<(DateOnly Date, string Title, CountdownType Type)> Countdowns,
    IReadOnlyList<(DateOnly Date, string Name)> Holidays,
    IReadOnlyList<(DateOnly Start, DateOnly End, string Title, int Days)> MultiDayEvents,
    (DateOnly Date, string Title, int Minutes)? LongestEvent,
    string? MostActiveTopicName,
    (DateOnly Date, string Title)? FirstEvent,
    (DateOnly Date, string Title)? LastEvent);

public sealed record PeriodStats(
    DateOnly From,
    DateOnly To,
    int EventCount,
    int TimedEventMinutes,
    int UnionBusyMinutes,
    int AllDayOrMultiDayCount,
    int AllDaySpanDays,
    int TodoTotal,
    int TodoDone,
    int ActivityCreated,
    int ActivityDone,
    int ActivityMoved,
    int PutOffCount,
    DateOnly? ActivitySince,
    int JournalCount,
    int JournalDays,
    IReadOnlyList<TopicBreakdownRow> Topics,
    bool UsedColorFallback,
    int UncategorizedCount,
    double UncategorizedRatio,
    IReadOnlyList<TrendBucket> Trends,
    RhythmStats Rhythm,
    IReadOnlyDictionary<DateOnly, DayHeat> DailyHeat,
    IReadOnlyList<PutOffSummary> TopPutOff,
    int RemainingOpen,
    IReadOnlyList<SeriesAdherenceRow> SeriesAdherence,
    PeriodHighlights Highlights,
    JournalPeriodStats? Journal = null)
{
    public double? TodoCompletionRate => TodoTotal > 0 ? (double)TodoDone / TodoTotal : null;
    public bool HasOverlapDelta => TimedEventMinutes > UnionBusyMinutes;
}

/// <summary>
/// Pure deterministic period analytics engine. Computes all KPIs, topic/color breakdowns, trends, rhythm/fragmentation,
/// calendar heatmaps, to-do execution, and highlights in a single pass over expanded occurrences and items.
/// </summary>
public static class PeriodStatsCalculator
{
    public const int WorkStartMin = 9 * 60;
    public const int WorkEndMin = 18 * 60;
    public const int EarlyThresholdMin = 7 * 60;
    public const int LateThresholdMin = 21 * 60;
    public const int FragmentGapMaxMin = 30;
    public const string UncategorizedId = "__none__";
    public const string UncategorizedName = "미분류";
    public const string UncategorizedColor = "#94A3B8";

    public static PeriodStats Compute(
        PeriodKind kind,
        DateOnly from,
        DateOnly to,
        IReadOnlyList<EventOccurrence> occurrences,
        IReadOnlyList<Item> items,
        IReadOnlyList<Tag> allTags,
        IReadOnlyDictionary<string, List<Tag>> eventTags,
        IReadOnlyDictionary<string, List<Tag>> itemTags,
        IReadOnlyList<PeriodActivity> activity,
        DateOnly? activitySince,
        IReadOnlyList<BusyInterval> timetableBusy,
        IReadOnlyList<Countdown> countdowns,
        Func<DateOnly, bool> isDayOff,
        Func<DateOnly, string?> holidayNameOf,
        string? filterTagId = null,
        Func<Item, bool>? isJournalItem = null)
    {
        isJournalItem ??= it => it.IsJournal;
        var tagById = allTags.ToDictionary(t => t.Id, StringComparer.Ordinal);

        // Filter occurrences and items to [from, to] and optional tag filter
        var evList = new List<EventOccurrence>();
        foreach (var o in occurrences)
        {
            if (o.EndDate < from || o.Date > to) continue;
            if (filterTagId is not null)
            {
                if (!eventTags.TryGetValue(o.Event.Id, out var tl) || !tl.Any(t => t.Id == filterTagId))
                    continue;
            }
            evList.Add(o);
        }

        var todoItems = new List<Item>();
        var journalItems = new List<Item>();
        var itemsById = new Dictionary<string, Item>(StringComparer.Ordinal);
        foreach (var it in items)
        {
            if (it.Deleted) continue;
            if (!DateOnly.TryParseExact(it.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) continue;
            if (d < from || d > to) continue;
            if (filterTagId is not null)
            {
                if (!itemTags.TryGetValue(it.Id, out var tl) || !tl.Any(t => t.Id == filterTagId))
                    continue;
            }
            itemsById[it.Id] = it;
            if (isJournalItem(it)) journalItems.Add(it);
            else todoItems.Add(it);
        }

        // Check whether any entry in the window has a tag -> else fallback to event color grouping
        bool anyTagged = evList.Any(o => eventTags.TryGetValue(o.Event.Id, out var tl) && tl.Count > 0)
                      || todoItems.Any(i => itemTags.TryGetValue(i.Id, out var tl) && tl.Count > 0)
                      || journalItems.Any(i => itemTags.TryGetValue(i.Id, out var tl) && tl.Count > 0);
        bool useColorFallback = filterTagId is null && !anyTagged && evList.Any(o => !string.IsNullOrWhiteSpace(o.Event.Color));

        // Buckets for trend chart
        var bucketDefs = BuildBuckets(kind, from, to);
        var bucketEventCount = new int[bucketDefs.Count];
        var bucketMinutes = new int[bucketDefs.Count];
        var bucketTodoTotal = new int[bucketDefs.Count];
        var bucketTodoDone = new int[bucketDefs.Count];
        var bucketMinByTopic = Enumerable.Range(0, bucketDefs.Count).Select(_ => new Dictionary<string, int>(StringComparer.Ordinal)).ToArray();

        int BucketOf(DateOnly d)
        {
            for (int i = 0; i < bucketDefs.Count; i++)
                if (d >= bucketDefs[i].From && d <= bucketDefs[i].To) return i;
            return -1;
        }

        // Topic accumulators (primary topic for minutes; primary topic for clean breakdown, plus count)
        var topicMeta = new Dictionary<string, (string Name, string Color, string? Icon)>(StringComparer.Ordinal);
        var topicEvCount = new Dictionary<string, int>(StringComparer.Ordinal);
        var topicMinutes = new Dictionary<string, int>(StringComparer.Ordinal);
        var topicTodoTotal = new Dictionary<string, int>(StringComparer.Ordinal);
        var topicTodoDone = new Dictionary<string, int>(StringComparer.Ordinal);

        void EnsureTopic(string id, string name, string color, string? icon)
        {
            if (!topicMeta.ContainsKey(id)) topicMeta[id] = (name, color, icon);
        }

        (string Id, string Name, string Color, string? Icon) PrimaryTopicOfEvent(EventOccurrence o)
        {
            if (!useColorFallback && eventTags.TryGetValue(o.Event.Id, out var tl) && tl.Count > 0)
            {
                var t = filterTagId is not null ? (tl.FirstOrDefault(x => x.Id == filterTagId) ?? tl[0]) : tl[0];
                return (t.Id, t.Name, t.Color, t.Icon);
            }
            if (useColorFallback && !string.IsNullOrWhiteSpace(o.Event.Color))
            {
                string hex = o.Event.Color.Trim().ToUpperInvariant();
                return ("color:" + hex, ColorLabel(hex), hex, null);
            }
            return (UncategorizedId, UncategorizedName, UncategorizedColor, null);
        }

        (string Id, string Name, string Color, string? Icon) PrimaryTopicOfItem(Item it)
        {
            if (!useColorFallback && itemTags.TryGetValue(it.Id, out var tl) && tl.Count > 0)
            {
                var t = filterTagId is not null ? (tl.FirstOrDefault(x => x.Id == filterTagId) ?? tl[0]) : tl[0];
                return (t.Id, t.Name, t.Color, t.Icon);
            }
            return (UncategorizedId, UncategorizedName, UncategorizedColor, null);
        }

        // Per-day accumulators
        var dayEvCount = new Dictionary<DateOnly, int>();
        var dayMinutes = new Dictionary<DateOnly, int>();
        var dayBusy = new Dictionary<DateOnly, List<(int Start, int End)>>();
        var weekdayHour = new int[7, 6];

        int timedMinutesTotal = 0;
        int allDayOrMultiCount = 0;
        var allDayDaysSet = new HashSet<DateOnly>();
        int weekendOrHolidayEvents = 0;
        int earlyMorning = 0;
        int lateNight = 0;
        int uncategorizedCount = 0;

        var multiDayList = new List<(DateOnly Start, DateOnly End, string Title, int Days)>();
        (DateOnly Date, string Title, int Minutes)? longestEvent = null;

        foreach (var o in evList)
        {
            var primary = PrimaryTopicOfEvent(o);
            EnsureTopic(primary.Id, primary.Name, primary.Color, primary.Icon);
            topicEvCount[primary.Id] = topicEvCount.GetValueOrDefault(primary.Id) + 1;
            if (primary.Id == UncategorizedId) uncategorizedCount++;

            DateOnly clampedStart = o.Date < from ? from : o.Date;
            DateOnly clampedEnd = o.EndDate > to ? to : o.EndDate;
            int bIdx = BucketOf(clampedStart);
            if (bIdx >= 0) bucketEventCount[bIdx]++;

            if (o.StartTime is null || o.IsMultiDay)
            {
                allDayOrMultiCount++;
                for (var d = clampedStart; d <= clampedEnd; d = d.AddDays(1))
                    allDayDaysSet.Add(d);
                if (o.IsMultiDay)
                    multiDayList.Add((o.Date, o.EndDate, o.Event.Title, o.EndDate.DayNumber - o.Date.DayNumber + 1));
            }

            if (o.Date >= from && o.Date <= to)
            {
                bool off = o.Date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || isDayOff(o.Date);
                if (off) weekendOrHolidayEvents++;
            }

            if (o.StartTime is null)
            {
                // All-day event: count occurrence on its start day (clamped) for daily activity, no minutes added
                dayEvCount[clampedStart] = dayEvCount.GetValueOrDefault(clampedStart) + 1;
                continue;
            }

            // Timed event: slice per day inside [from, to]
            int occTotalMin = 0;
            bool hitEarly = false, hitLate = false;
            for (var d = clampedStart; d <= clampedEnd; d = d.AddDays(1))
            {
                if (FreeTimeFinder.IntervalOn(o, d) is not { } iv) continue;
                int mins = iv.EndMinute - iv.StartMinute;
                if (mins <= 0) continue;

                occTotalMin += mins;
                timedMinutesTotal += mins;
                topicMinutes[primary.Id] = topicMinutes.GetValueOrDefault(primary.Id) + mins;
                dayEvCount[d] = dayEvCount.GetValueOrDefault(d) + 1;
                dayMinutes[d] = dayMinutes.GetValueOrDefault(d) + mins;
                (dayBusy.TryGetValue(d, out var bl) ? bl : dayBusy[d] = []).Add((iv.StartMinute, iv.EndMinute));

                int db = BucketOf(d);
                if (db >= 0)
                {
                    bucketMinutes[db] += mins;
                    bucketMinByTopic[db][primary.Id] = bucketMinByTopic[db].GetValueOrDefault(primary.Id) + mins;
                }

                // Weekday x 4-hour block heatmap (0-4, 4-8, 8-12, 12-16, 16-20, 20-24)
                int dow = (int)d.DayOfWeek;
                int firstBlock = Math.Clamp(iv.StartMinute / 240, 0, 5);
                int lastBlock = Math.Clamp((iv.EndMinute - 1) / 240, 0, 5);
                for (int blk = firstBlock; blk <= lastBlock; blk++)
                    weekdayHour[dow, blk]++;

                if (iv.StartMinute < EarlyThresholdMin) hitEarly = true;
                if (iv.StartMinute >= LateThresholdMin || iv.EndMinute > LateThresholdMin) hitLate = true;
            }
            if (hitEarly) earlyMorning++;
            if (hitLate) lateNight++;
            if (occTotalMin > 0 && (longestEvent is null || occTotalMin > longestEvent.Value.Minutes))
                longestEvent = (clampedStart, o.Event.Title, occTotalMin);
        }

        // Clashes & union busy minutes & rhythm metrics
        var timetableByDay = timetableBusy.GroupBy(b => b.Date).ToDictionary(g => g.Key, g => g.Select(x => (x.StartMinute, x.EndMinute)).ToList());
        int unionBusyMinutes = 0;
        int clashCount = 0;
        int workdays = 0;
        long totalWorkWindowMin = 0;
        long totalWorkFreeMin = 0;
        long longestFreeSum = 0;
        int fragmentedGaps = 0;

        for (var d = from; d <= to; d = d.AddDays(1))
        {
            var evIntervals = dayBusy.TryGetValue(d, out var raw) ? raw : [];
            if (evIntervals.Count > 0)
            {
                var ordered = evIntervals.OrderBy(x => x.Start).ThenBy(x => x.End).ToList();
                // Count overlapping pairs on this day
                for (int i = 0; i < ordered.Count; i++)
                    for (int j = i + 1; j < ordered.Count && ordered[j].Start < ordered[i].End; j++)
                        clashCount++;

                // Union busy minutes for events
                int curS = ordered[0].Start, curE = ordered[0].End;
                for (int i = 1; i < ordered.Count; i++)
                {
                    if (ordered[i].Start <= curE) curE = Math.Max(curE, ordered[i].End);
                    else { unionBusyMinutes += curE - curS; curS = ordered[i].Start; curE = ordered[i].End; }
                }
                unionBusyMinutes += curE - curS;
            }

            bool off = d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || isDayOff(d);
            if (!off)
            {
                workdays++;
                totalWorkWindowMin += WorkEndMin - WorkStartMin;
                var allBusy = new List<(int Start, int End)>(evIntervals);
                if (timetableByDay.TryGetValue(d, out var tt)) allBusy.AddRange(tt);

                // Merge inside [WorkStartMin, WorkEndMin]
                var clipped = allBusy
                    .Select(x => (Start: Math.Max(x.Start, WorkStartMin), End: Math.Min(x.End, WorkEndMin)))
                    .Where(x => x.End > x.Start)
                    .OrderBy(x => x.Start).ThenBy(x => x.End)
                    .ToList();

                int busyInWork = 0;
                int longestFree = 0;
                int cursor = WorkStartMin;
                foreach (var iv in clipped)
                {
                    if (iv.End <= cursor) continue;
                    if (iv.Start > cursor)
                    {
                        int gap = iv.Start - cursor;
                        if (gap > longestFree) longestFree = gap;
                        if (gap < FragmentGapMaxMin && cursor > WorkStartMin) fragmentedGaps++;
                    }
                    busyInWork += Math.Max(0, iv.End - Math.Max(cursor, iv.Start));
                    cursor = Math.Max(cursor, iv.End);
                }
                if (WorkEndMin > cursor)
                {
                    int tail = WorkEndMin - cursor;
                    if (tail > longestFree) longestFree = tail;
                }
                totalWorkFreeMin += (WorkEndMin - WorkStartMin) - busyInWork;
                longestFreeSum += longestFree;
            }
        }

        // To-do & journal items
        var dayTodoTotal = new Dictionary<DateOnly, int>();
        var dayTodoDone = new Dictionary<DateOnly, int>();
        var dayJournalCount = new Dictionary<DateOnly, int>();
        int todoDone = 0;
        var seriesGroups = new Dictionary<string, (string Sample, int Total, int Done)>(StringComparer.Ordinal);

        foreach (var it in todoItems)
        {
            var d = DateOnly.ParseExact(it.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var primary = PrimaryTopicOfItem(it);
            EnsureTopic(primary.Id, primary.Name, primary.Color, primary.Icon);
            topicTodoTotal[primary.Id] = topicTodoTotal.GetValueOrDefault(primary.Id) + 1;
            if (it.Done)
            {
                todoDone++;
                topicTodoDone[primary.Id] = topicTodoDone.GetValueOrDefault(primary.Id) + 1;
            }
            if (primary.Id == UncategorizedId) uncategorizedCount++;

            dayTodoTotal[d] = dayTodoTotal.GetValueOrDefault(d) + 1;
            if (it.Done) dayTodoDone[d] = dayTodoDone.GetValueOrDefault(d) + 1;

            int bi = BucketOf(d);
            if (bi >= 0)
            {
                bucketTodoTotal[bi]++;
                if (it.Done) bucketTodoDone[bi]++;
            }

            if (it.SeriesId is { } sid)
            {
                var cur = seriesGroups.TryGetValue(sid, out var g) ? g : (Sample: it.Content, Total: 0, Done: 0);
                seriesGroups[sid] = (cur.Sample, cur.Total + 1, cur.Done + (it.Done ? 1 : 0));
            }
        }

        foreach (var ji in journalItems)
        {
            var d = DateOnly.ParseExact(ji.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            dayJournalCount[d] = dayJournalCount.GetValueOrDefault(d) + 1;
        }

        // Activity log (created / done / moved / put-off)
        int actCreated = 0, actDone = 0, actMoved = 0;
        var movesByItem = new Dictionary<string, List<PeriodActivity>>(StringComparer.Ordinal);
        foreach (var a in activity)
        {
            if (filterTagId is not null && !itemsById.ContainsKey(a.ItemId)) continue;
            switch (a.Kind)
            {
                case "created": actCreated++; break;
                case "done": actDone++; break;
                case "moved":
                    actMoved++;
                    (movesByItem.TryGetValue(a.ItemId, out var ml) ? ml : movesByItem[a.ItemId] = []).Add(a);
                    break;
            }
        }

        var putOffList = new List<PutOffSummary>();
        foreach (var (itemId, moves) in movesByItem)
        {
            var ordered = moves.OrderBy(m => m.At).ToList();
            string fromDay = ordered.First().Day ?? "";
            string toDay = ordered.Last().ToDay ?? "";
            if (string.CompareOrdinal(toDay, fromDay) <= 0) continue;
            string content = itemsById.TryGetValue(itemId, out var it) ? it.Content : "(항목)";
            putOffList.Add(new PutOffSummary(itemId, content, fromDay, toDay, ordered.Count));
        }
        putOffList = putOffList.OrderByDescending(p => p.Times).ThenBy(p => p.Content, StringComparer.CurrentCulture).ToList();
        int putOffTotal = putOffList.Sum(p => p.Times);

        // Topic breakdown rows (with goal evaluation!)
        int totalEntries = evList.Count + todoItems.Count;
        int periodWeeks = Math.Max(1, (int)Math.Ceiling((to.DayNumber - from.DayNumber + 1) / 7.0));
        int periodMonths = Math.Max(1, ((to.Year - from.Year) * 12 + to.Month - from.Month) + 1);
        var topicRows = new List<TopicBreakdownRow>();
        foreach (var (id, meta) in topicMeta)
        {
            int ec = topicEvCount.GetValueOrDefault(id);
            int mins = topicMinutes.GetValueOrDefault(id);
            int tt = topicTodoTotal.GetValueOrDefault(id);
            int td = topicTodoDone.GetValueOrDefault(id);
            if (ec == 0 && tt == 0) continue;

            int? goalTarget = null, goalAchieved = null;
            string? goalLabel = null;
            if (tagById.TryGetValue(id, out var tagObj) && tagObj.Goal is { IsActive: true } g)
            {
                int mult = g.Per == TagGoalPeriod.Week ? periodWeeks : periodMonths;
                goalTarget = g.Target * mult;
                goalAchieved = g.Kind == TagGoalKind.Minutes ? mins : (ec + td);
                string unit = g.Kind == TagGoalKind.Minutes ? "분" : "회";
                goalLabel = $"{goalAchieved}/{goalTarget}{unit}";
            }

            topicRows.Add(new TopicBreakdownRow(
                id, meta.Name, meta.Color, meta.Icon, ec, mins, tt, td,
                timedMinutesTotal > 0 ? (double)mins / timedMinutesTotal : 0,
                totalEntries > 0 ? (double)(ec + tt) / totalEntries : 0,
                goalTarget, goalAchieved, goalLabel));
        }
        topicRows = topicRows
            .OrderBy(r => r.Id == UncategorizedId ? 1 : 0)
            .ThenByDescending(r => r.TimedMinutes)
            .ThenByDescending(r => r.EventCount + r.TodoTotal)
            .ToList();

        // Trend buckets
        var trends = new List<TrendBucket>(bucketDefs.Count);
        for (int i = 0; i < bucketDefs.Count; i++)
            trends.Add(new TrendBucket(bucketDefs[i].Label, bucketDefs[i].From, bucketDefs[i].To,
                bucketEventCount[i], bucketMinutes[i], bucketTodoTotal[i], bucketTodoDone[i], bucketMinByTopic[i]));

        // Daily heatmap & busiest days / weeks
        var dailyHeat = new Dictionary<DateOnly, DayHeat>();
        var busiestDays = new List<DaySummaryPoint>();
        var weekTotals = new Dictionary<DateOnly, (int Events, int Minutes)>();

        for (var d = from; d <= to; d = d.AddDays(1))
        {
            int ec = dayEvCount.GetValueOrDefault(d);
            int mins = dayMinutes.GetValueOrDefault(d);
            int tt = dayTodoTotal.GetValueOrDefault(d);
            int td = dayTodoDone.GetValueOrDefault(d);
            int jc = dayJournalCount.GetValueOrDefault(d);
            int score = ec * 2 + (mins / 60) + td + jc;
            int intensity = score == 0 ? 0 : score <= 2 ? 1 : score <= 5 ? 2 : score <= 9 ? 3 : 4;
            dailyHeat[d] = new DayHeat(d, ec, mins, tt, td, jc, intensity);

            if (ec > 0 || mins > 0)
            {
                busiestDays.Add(new DaySummaryPoint(d, ec, mins));
                var weekStart = d.AddDays(-((int)d.DayOfWeek));
                var cur = weekTotals.TryGetValue(weekStart, out var w) ? w : (Events: 0, Minutes: 0);
                weekTotals[weekStart] = (cur.Events + ec, cur.Minutes + mins);
            }
        }

        var topDays = busiestDays.OrderByDescending(x => x.Minutes).ThenByDescending(x => x.EventCount).Take(3).ToList();
        var topWeeks = weekTotals.Select(kv => new WeekSummaryPoint(kv.Key, kv.Value.Events, kv.Value.Minutes))
            .OrderByDescending(x => x.Minutes).ThenByDescending(x => x.EventCount).Take(3).ToList();

        // Highlights
        var periodCountdowns = new List<(DateOnly Date, string Title, CountdownType Type)>();
        foreach (var cd in countdowns)
        {
            if (CountdownCalc.TryParseDate(cd.Date, out var cdate) && !cd.Lunar && cdate >= from && cdate <= to)
                periodCountdowns.Add((cdate, cd.Title, cd.Type));
        }
        periodCountdowns.Sort((a, b) => a.Date.CompareTo(b.Date));

        var periodHolidays = new List<(DateOnly Date, string Name)>();
        for (var d = from; d <= to; d = d.AddDays(1))
            if (holidayNameOf(d) is { Length: > 0 } hn) periodHolidays.Add((d, hn));

        var orderedEvs = evList.OrderBy(o => o.Date).ThenBy(o => o.StartTime ?? TimeOnly.MinValue).ToList();
        (DateOnly Date, string Title)? firstEv = orderedEvs.Count > 0 ? (orderedEvs[0].Date, orderedEvs[0].Event.Title) : null;
        (DateOnly Date, string Title)? lastEv = orderedEvs.Count > 0 ? (orderedEvs[^1].Date, orderedEvs[^1].Event.Title) : null;
        string? mostActiveTopic = topicRows.FirstOrDefault(r => r.Id != UncategorizedId)?.Name;

        var rhythm = new RhythmStats(
            weekdayHour, topDays, topWeeks, workdays,
            totalWorkWindowMin > 0 ? (double)totalWorkFreeMin / totalWorkWindowMin : 1.0,
            workdays > 0 ? (int)Math.Round((double)longestFreeSum / workdays) : 0,
            fragmentedGaps, weekendOrHolidayEvents, earlyMorning, lateNight, clashCount);

        var seriesAdherence = seriesGroups
            .Select(kv => new SeriesAdherenceRow(kv.Key, kv.Value.Sample, kv.Value.Total, kv.Value.Done))
            .OrderByDescending(x => x.Total)
            .Take(5)
            .ToList();

        var highlights = new PeriodHighlights(
            periodCountdowns, periodHolidays,
            multiDayList.OrderByDescending(x => x.Days).ThenBy(x => x.Start).Take(6).ToList(),
            longestEvent, mostActiveTopic, firstEv, lastEv);

        var journalStats = BuildJournalStats(journalItems, itemTags, tagById, to);

        return new PeriodStats(
            from, to, evList.Count, timedMinutesTotal, unionBusyMinutes, allDayOrMultiCount, allDayDaysSet.Count,
            todoItems.Count, todoDone, actCreated, actDone, actMoved, putOffTotal, activitySince,
            journalItems.Count, dayJournalCount.Count,
            topicRows, useColorFallback, uncategorizedCount,
            totalEntries > 0 ? (double)uncategorizedCount / totalEntries : 0,
            trends, rhythm, dailyHeat, putOffList.Take(5).ToList(),
            todoItems.Count - todoDone, seriesAdherence, highlights, journalStats);
    }

    /// <summary>Compute current streak (ending at or before <paramref name="asOf"/>) and longest consecutive day streak.</summary>
    public static (int Current, int Longest) ComputeStreaks(IEnumerable<DateOnly> days, DateOnly asOf)
    {
        var sorted = days.Distinct().Order().ToList();
        if (sorted.Count == 0) return (0, 0);
        int longest = 1, cur = 1;
        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i].DayNumber == sorted[i - 1].DayNumber + 1) { cur++; if (cur > longest) longest = cur; }
            else cur = 1;
        }
        // Current streak counts backward from asOf (or asOf - 1 if user hasn't logged today yet)
        var set = sorted.ToHashSet();
        var cursor = set.Contains(asOf) ? asOf : set.Contains(asOf.AddDays(-1)) ? asOf.AddDays(-1) : (DateOnly?)null;
        int current = 0;
        while (cursor is { } d && set.Contains(d)) { current++; cursor = d.AddDays(-1); }
        return (current, longest);
    }

    private static JournalPeriodStats? BuildJournalStats(
        List<Item> journals,
        IReadOnlyDictionary<string, List<Tag>> itemTags,
        Dictionary<string, Tag> tagById,
        DateOnly asOf)
    {
        if (journals.Count == 0) return null;
        var allDays = new List<DateOnly>();
        var ratings = new List<int>();
        var byTopic = new Dictionary<string, (string Name, string Color, string? Icon, string? Unit, List<Item> Items)>(StringComparer.Ordinal);
        var excerpts = new List<JournalExcerpt>();

        foreach (var ji in journals)
        {
            var d = DateOnly.ParseExact(ji.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            allDays.Add(d);
            if (ji.Rating is >= 1 and <= 5) ratings.Add(ji.Rating.Value);
            var primary = itemTags.TryGetValue(ji.Id, out var tl) && tl.Count > 0 ? tl[0] : null;
            string tid = primary?.Id ?? UncategorizedId;
            string name = primary?.Name ?? "일반 일지";
            string color = primary?.Color ?? UncategorizedColor;
            string? icon = primary?.Icon;
            string? unit = primary?.Journal?.Unit;
            if (!byTopic.TryGetValue(tid, out var grp)) byTopic[tid] = grp = (name, color, icon, unit, []);
            grp.Items.Add(ji);
            excerpts.Add(new JournalExcerpt(d, name, color, ji.Content, ji.Rating, ji.MetricValue, unit));
        }

        var (curAll, longAll) = ComputeStreaks(allDays, asOf);
        var topicSummaries = new List<JournalTopicSummary>();
        foreach (var (tid, grp) in byTopic)
        {
            var tDays = grp.Items.Select(i => DateOnly.ParseExact(i.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture)).ToList();
            var (tc, tl) = ComputeStreaks(tDays, asOf);
            var tRatings = grp.Items.Where(i => i.Rating is >= 1 and <= 5).Select(i => i.Rating!.Value).ToList();
            var tVals = grp.Items.Where(i => i.MetricValue.HasValue).Select(i => i.MetricValue!.Value).ToList();
            topicSummaries.Add(new JournalTopicSummary(
                tid, grp.Name, grp.Color, grp.Icon, grp.Items.Count, tDays.Distinct().Count(), tc, tl,
                tRatings.Count > 0 ? tRatings.Average() : null,
                tVals.Count > 0 ? tVals.Sum() : null,
                grp.Unit));
        }
        topicSummaries = topicSummaries.OrderByDescending(x => x.EntryCount).ToList();
        var topExcerpts = excerpts.OrderByDescending(e => e.Rating ?? 0).ThenByDescending(e => e.Day).Take(4).ToList();

        return new JournalPeriodStats(
            journals.Count, allDays.Distinct().Count(), curAll, longAll,
            ratings.Count > 0 ? ratings.Average() : null,
            topicSummaries, topExcerpts);
    }

    /// <summary>Export a PeriodStats report into a multi-sheet .xlsx workbook (요약 + 주제별 + 추세).</summary>
    public static void ExportXlsx(Stream output, string periodLabel, PeriodStats stats)
    {
        var summary = new XlsxSheet("요약") { ColumnWidths = { 24, 24, 30 } };
        summary.AddRow(new XlsxCell($"M-DeskCal 기간 리포트 — {periodLabel}", XlsxStyle.Title));
        summary.AddRow(new XlsxCell("기간", XlsxStyle.Header), new XlsxCell($"{stats.From:yyyy-MM-dd} ~ {stats.To:yyyy-MM-dd}", XlsxStyle.Normal));
        summary.AddRow(new XlsxCell("일정 건수", XlsxStyle.Bold), new XlsxCell(stats.EventCount));
        summary.AddRow(new XlsxCell("일정 시간 (분)", XlsxStyle.Bold), new XlsxCell(stats.TimedEventMinutes), new XlsxCell(FormatDuration(stats.TimedEventMinutes)));
        summary.AddRow(new XlsxCell("종일·다일 일정 일수", XlsxStyle.Bold), new XlsxCell(stats.AllDaySpanDays));
        summary.AddRow(new XlsxCell("할 일 (완료/전체)", XlsxStyle.Bold), new XlsxCell($"{stats.TodoDone}/{stats.TodoTotal}"),
            new XlsxCell(stats.TodoCompletionRate is { } r ? $"{Math.Round(r * 100)}%" : "-"));
        summary.AddRow(new XlsxCell("미룬 횟수", XlsxStyle.Bold), new XlsxCell(stats.PutOffCount));
        summary.AddRow(new XlsxCell("업무 시간 여유율", XlsxStyle.Bold), new XlsxCell($"{Math.Round(stats.Rhythm.FreeRatio * 100)}%"));
        summary.AddRow(new XlsxCell("평균 최장 빈 시간 (분)", XlsxStyle.Bold), new XlsxCell(stats.Rhythm.AvgLongestFreeMinutes));
        summary.AddRow(new XlsxCell("시간 겹침 건수", XlsxStyle.Bold), new XlsxCell(stats.Rhythm.ClashCount));

        var topics = new XlsxSheet("주제별") { FreezeFirstRow = true, AutoFilter = true, ColumnWidths = { 18, 12, 14, 12, 12, 12 } };
        topics.AddRow(
            new XlsxCell("주제", XlsxStyle.Header), new XlsxCell("일정 건수", XlsxStyle.Header),
            new XlsxCell("일정 시간(분)", XlsxStyle.Header), new XlsxCell("시간 비중(%)", XlsxStyle.Header),
            new XlsxCell("할 일 완료", XlsxStyle.Header), new XlsxCell("할 일 전체", XlsxStyle.Header));
        foreach (var t in stats.Topics)
            topics.AddRow(new XlsxCell(t.Name), new XlsxCell(t.EventCount), new XlsxCell(t.TimedMinutes),
                new XlsxCell(Math.Round(t.ShareOfMinutes * 100, 1)), new XlsxCell(t.TodoDone), new XlsxCell(t.TodoTotal));

        var trends = new XlsxSheet("추세") { FreezeFirstRow = true, ColumnWidths = { 14, 14, 14, 12, 14, 12, 12 } };
        trends.AddRow(
            new XlsxCell("구간", XlsxStyle.Header), new XlsxCell("시작", XlsxStyle.Header), new XlsxCell("종료", XlsxStyle.Header),
            new XlsxCell("일정 건수", XlsxStyle.Header), new XlsxCell("일정 시간(분)", XlsxStyle.Header),
            new XlsxCell("할 일 완료", XlsxStyle.Header), new XlsxCell("할 일 전체", XlsxStyle.Header));
        foreach (var b in stats.Trends)
            trends.AddRow(new XlsxCell(b.Label), new XlsxCell(b.From, XlsxStyle.Date), new XlsxCell(b.To, XlsxStyle.Date),
                new XlsxCell(b.EventCount), new XlsxCell(b.TimedMinutes), new XlsxCell(b.TodoDone), new XlsxCell(b.TodoTotal));

        XlsxWriter.Write(output, [summary, topics, trends]);
    }

    public static string FormatDuration(int minutes)
    {
        if (minutes <= 0) return "0분";
        int h = minutes / 60, m = minutes % 60;
        if (h == 0) return $"{m}분";
        return m == 0 ? $"{h}시간" : $"{h}시간 {m}분";
    }

    private static List<(string Label, DateOnly From, DateOnly To)> BuildBuckets(PeriodKind kind, DateOnly from, DateOnly to)
    {
        var list = new List<(string, DateOnly, DateOnly)>();
        int totalDays = to.DayNumber - from.DayNumber + 1;
        if (kind == PeriodKind.Month || (kind == PeriodKind.Custom && totalDays is > 21 and <= 90))
        {
            int w = 1;
            var cur = from;
            while (cur <= to)
            {
                var end = cur.AddDays(6);
                if (end > to) end = to;
                list.Add(($"{w++}주", cur, end));
                cur = end.AddDays(1);
            }
            return list;
        }
        if (kind == PeriodKind.Custom && totalDays <= 21)
        {
            for (var d = from; d <= to; d = d.AddDays(1))
                list.Add(($"{d.Month}/{d.Day}", d, d));
            return list;
        }
        // Monthly buckets (Quarter, HalfYear, Year, long Custom)
        var m = new DateOnly(from.Year, from.Month, 1);
        while (m <= to)
        {
            var mStart = m < from ? from : m;
            var mEnd = new DateOnly(m.Year, m.Month, DateTime.DaysInMonth(m.Year, m.Month));
            if (mEnd > to) mEnd = to;
            list.Add(($"{m.Month}월", mStart, mEnd));
            m = m.AddMonths(1);
        }
        return list;
    }

    private static string ColorLabel(string hex) => hex switch
    {
        "#4C8DFF" or "#3B82F6" or "#9CC9FF" => "파랑",
        "#34C759" or "#22C55E" or "#16A34A" => "초록",
        "#FF9500" or "#F59E0B" or "#FFD27F" => "주황",
        "#AF52DE" or "#A855F7" => "보라",
        "#FF3B30" or "#EF4444" or "#FF6B6B" => "빨강",
        "#00B8D9" or "#06B6D4" => "청록",
        "#FF6B9D" or "#EC4899" => "분홍",
        "#EAB308" or "#FFE066" => "노랑",
        _ => $"색상 {hex}",
    };
}
