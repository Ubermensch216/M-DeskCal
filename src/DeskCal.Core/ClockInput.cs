using System.Globalization;
using System.Text.RegularExpressions;

namespace DeskCal.Core;

/// <summary>
/// Forgiving clock-time parsing, formatting, stepping, and duration arithmetic for interactive time inputs.
/// Accepts standard <c>HH:mm</c> / <c>H:mm</c> as well as shorthand typing such as <c>9</c>, <c>930</c>, <c>1430</c>,
/// <c>9.30</c>, <c>오후 2시</c>, <c>오후 2시 30분</c>, <c>오전 9시 반</c>, and <c>2:30pm</c>.
/// </summary>
public static partial class ClockInput
{
    private enum Meridiem { None, Am, Pm }

    [GeneratedRegex(@"^(?:(?<kr>오전|오후)\s*)?(?<h>\d{1,2})(?:\s*시(?:\s*(?:(?<half>반)|(?<m>\d{1,2})\s*분?))?|\s*[:.;\-\s]\s*(?<m>\d{1,2})\s*분?)?\s*(?<en>[ap]m?)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex FlexibleRx();

    public static string Format(TimeOnly time) =>
        time.ToString("HH:mm", CultureInfo.InvariantCulture);

    public static string FormatKorean(TimeOnly time)
    {
        string period = time.Hour < 12 ? "오전" : "오후";
        int h12 = time.Hour % 12;
        if (h12 == 0) h12 = 12;
        return $"{period} {h12}:{time.Minute:00}";
    }

    public static bool TryParse(string? text, out TimeOnly time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = text.Trim();

        // Fast path: strict HH:mm / H:mm
        if (ReminderPlanner.TryParseClock(s, out time)) return true;

        // Compact 3- or 4-digit pure numeric input: "930" -> 09:30, "1430" -> 14:30
        if (s.Length is 3 or 4 && s.All(char.IsAsciiDigit))
        {
            int split = s.Length - 2;
            int hh = int.Parse(s[..split], CultureInfo.InvariantCulture);
            int mm = int.Parse(s[split..], CultureInfo.InvariantCulture);
            if (hh is >= 0 and <= 23 && mm is >= 0 and <= 59)
            {
                time = new TimeOnly(hh, mm);
                return true;
            }
            return false;
        }

        // Flexible pattern: "9", "14", "9.30", "14 30", "오후 2시 30분", "오전 9시 반", "2:30pm", "2pm"
        var m = FlexibleRx().Match(s);
        if (!m.Success) return false;

        int h = int.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture);
        int min = m.Groups["half"].Success
            ? 30
            : (m.Groups["m"].Success ? int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture) : 0);

        if (min is < 0 or > 59) return false;

        var mer = Meridiem.None;
        if (m.Groups["kr"].Success && m.Groups["en"].Success) return false;
        if (m.Groups["kr"].Success)
            mer = m.Groups["kr"].Value == "오후" ? Meridiem.Pm : Meridiem.Am;
        else if (m.Groups["en"].Success)
            mer = m.Groups["en"].Value.StartsWith("p", StringComparison.OrdinalIgnoreCase) ? Meridiem.Pm : Meridiem.Am;

        if (mer != Meridiem.None)
        {
            if (h is < 1 or > 12) return false;
            h = mer == Meridiem.Am
                ? (h == 12 ? 0 : h)
                : (h == 12 ? 12 : h + 12);
        }
        else if (h is < 0 or > 23)
        {
            return false;
        }

        time = new TimeOnly(h, min);
        return true;
    }

    /// <summary>Step <paramref name="current"/> by <paramref name="deltaMinutes"/>, wrapping around 00:00..23:59.</summary>
    public static TimeOnly Step(TimeOnly current, int deltaMinutes)
    {
        int total = current.Hour * 60 + current.Minute + deltaMinutes;
        int wrapped = ((total % 1440) + 1440) % 1440;
        return new TimeOnly(wrapped / 60, wrapped % 60);
    }

    /// <summary>Add a positive duration in minutes to <paramref name="start"/>, returning the end time and any day rollover.</summary>
    public static (TimeOnly EndTime, int DayOffset) AddDuration(TimeOnly start, int durationMinutes)
    {
        int total = start.Hour * 60 + start.Minute + Math.Max(0, durationMinutes);
        int days = total / 1440;
        int rem = total % 1440;
        return (new TimeOnly(rem / 60, rem % 60), days);
    }
}
