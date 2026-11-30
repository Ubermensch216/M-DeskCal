using System.Globalization;

namespace DeskCal.Core;

public enum PeriodKind { Month = 0, Quarter = 1, HalfYear = 2, Year = 3, Custom = 4 }

public enum CompareMode { Previous = 0, YearOverYear = 1 }

/// <summary>
/// A calendar reporting window (monthly, quarterly, half-yearly, yearly, or custom) with progress tracking
/// and fair comparison-window calculation.
/// </summary>
public sealed record PeriodRange(PeriodKind Kind, DateOnly From, DateOnly To, DateOnly AsOf)
{
    public int TotalDays => Math.Max(1, To.DayNumber - From.DayNumber + 1);

    public bool IsInProgress => AsOf >= From && AsOf < To;
    public bool IsFuture => AsOf < From;

    /// <summary>How many days of this period have elapsed as of <see cref="AsOf"/> (0..TotalDays).</summary>
    public int ElapsedDays =>
        AsOf < From ? 0 :
        AsOf >= To ? TotalDays :
        AsOf.DayNumber - From.DayNumber + 1;

    public double ProgressRatio => (double)ElapsedDays / TotalDays;

    /// <summary>End date up to which current-period activity has occurred (AsOf when in progress, To otherwise).</summary>
    public DateOnly EffectiveTo => IsInProgress ? AsOf : To;

    public string Label => Kind switch
    {
        PeriodKind.Month => $"{From.Year}년 {From.Month}월",
        PeriodKind.Quarter => $"{From.Year}년 {(From.Month - 1) / 3 + 1}분기",
        PeriodKind.HalfYear => $"{From.Year}년 {(From.Month <= 6 ? "상반기" : "하반기")}",
        PeriodKind.Year => $"{From.Year}년",
        _ => $"{From:yyyy.MM.dd} ~ {To:yyyy.MM.dd}",
    };

    public string ProgressLabel =>
        IsFuture ? "예정된 기간" :
        IsInProgress ? $"{AsOf.Month}/{AsOf.Day}까지 · {(int)Math.Round(ProgressRatio * 100)}% 경과" :
        $"{From:yyyy.MM.dd} ~ {To:yyyy.MM.dd} ({TotalDays}일)";

    public static PeriodRange Of(PeriodKind kind, DateOnly anchor, DateOnly today) => kind switch
    {
        PeriodKind.Month => new(kind, new(anchor.Year, anchor.Month, 1), new(anchor.Year, anchor.Month, DateTime.DaysInMonth(anchor.Year, anchor.Month)), today),
        PeriodKind.Quarter => QuarterOf(anchor, today),
        PeriodKind.HalfYear => HalfYearOf(anchor, today),
        PeriodKind.Year => new(kind, new(anchor.Year, 1, 1), new(anchor.Year, 12, 31), today),
        _ => new(PeriodKind.Custom, anchor.AddDays(-29), anchor, today),
    };

    public static PeriodRange Custom(DateOnly from, DateOnly to, DateOnly today) =>
        from <= to ? new(PeriodKind.Custom, from, to, today) : new(PeriodKind.Custom, to, from, today);

    public PeriodRange Shift(int delta, DateOnly today) => Kind switch
    {
        PeriodKind.Month => Of(PeriodKind.Month, From.AddMonths(delta), today),
        PeriodKind.Quarter => Of(PeriodKind.Quarter, From.AddMonths(delta * 3), today),
        PeriodKind.HalfYear => Of(PeriodKind.HalfYear, From.AddMonths(delta * 6), today),
        PeriodKind.Year => Of(PeriodKind.Year, From.AddYears(delta), today),
        _ => Custom(From.AddDays(delta * TotalDays), To.AddDays(delta * TotalDays), today),
    };

    /// <summary>
    /// Comparison range for <paramref name="mode"/>. When this period is in progress, <see cref="ComparisonEffectiveTo"/>
    /// clips the comparison to the same number of elapsed days for apples-to-apples deltas.
    /// </summary>
    public PeriodRange ComparisonRange(CompareMode mode)
    {
        if (mode == CompareMode.YearOverYear)
        {
            var prevFrom = SafeAddYears(From, -1);
            var prevTo = Kind switch
            {
                PeriodKind.Month => new DateOnly(prevFrom.Year, prevFrom.Month, DateTime.DaysInMonth(prevFrom.Year, prevFrom.Month)),
                PeriodKind.Quarter => QuarterOf(prevFrom, AsOf).To,
                PeriodKind.HalfYear => HalfYearOf(prevFrom, AsOf).To,
                PeriodKind.Year => new DateOnly(prevFrom.Year, 12, 31),
                _ => SafeAddYears(To, -1),
            };
            return new PeriodRange(Kind, prevFrom, prevTo, AsOf);
        }
        return Shift(-1, AsOf);
    }

    public DateOnly ComparisonEffectiveTo(PeriodRange comparison)
    {
        if (!IsInProgress) return comparison.To;
        int clip = Math.Max(1, Math.Min(ElapsedDays, comparison.TotalDays));
        return comparison.From.AddDays(clip - 1);
    }

    /// <summary>The immediately following period (for the "next period preview" section).</summary>
    public PeriodRange NextPeriod() => Shift(1, AsOf);

    private static PeriodRange QuarterOf(DateOnly d, DateOnly today)
    {
        int startMonth = ((d.Month - 1) / 3) * 3 + 1;
        int endMonth = startMonth + 2;
        return new(PeriodKind.Quarter, new(d.Year, startMonth, 1), new(d.Year, endMonth, DateTime.DaysInMonth(d.Year, endMonth)), today);
    }

    private static PeriodRange HalfYearOf(DateOnly d, DateOnly today)
    {
        int startMonth = d.Month <= 6 ? 1 : 7;
        int endMonth = startMonth + 5;
        return new(PeriodKind.HalfYear, new(d.Year, startMonth, 1), new(d.Year, endMonth, DateTime.DaysInMonth(d.Year, endMonth)), today);
    }

    private static DateOnly SafeAddYears(DateOnly d, int years)
    {
        int y = Math.Clamp(d.Year + years, 1900, 2100);
        int day = Math.Min(d.Day, DateTime.DaysInMonth(y, d.Month));
        return new DateOnly(y, d.Month, day);
    }

    public static string Key(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
