using System.Globalization;
using DeskCal.Core;

namespace DeskCal.Data;

/// <summary>Loads/saves <see cref="BoardSettings"/> as namespaced keys ("board.*") in the settings table.</summary>
public sealed class BoardSettingsStore(SettingsStore store)
{
    public const string Prefix = "board.";

    public BoardSettings Load()
    {
        var d = new BoardSettings();   // defaults
        var all = store.GetAll(Prefix);
        string? Str(string key) => all.TryGetValue(Prefix + key, out var v) ? v : null;
        bool Bool(string key, bool fallback) => Str(key) switch { "1" => true, "0" => false, _ => fallback };
        int Int(string key, int fallback) =>
            int.TryParse(Str(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;
        T ParseEnum<T>(string key, T fallback) where T : struct, Enum =>
            System.Enum.TryParse<T>(Str(key), ignoreCase: true, out var v) && System.Enum.IsDefined(v) ? v : fallback;
        double ParseDouble(string key, double fallback) =>
            double.TryParse(Str(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : fallback;

        var s = d with
        {
            ShowLunar = Bool("show_lunar", d.ShowLunar),
            ShowSolarTerms = Bool("show_terms", d.ShowSolarTerms),
            ShowHolidays = Bool("show_holidays", d.ShowHolidays),
            ShowFestivals = Bool("show_festivals", d.ShowFestivals),
            HolidayColor = Str("holiday_color") ?? d.HolidayColor,
            HolidayBgColor = Str("holiday_bg_color") ?? d.HolidayBgColor,
            TermColor = Str("term_color") ?? d.TermColor,
            Bullet = ParseEnum("bullet", d.Bullet),
            ShowCompleted = Bool("show_completed", d.ShowCompleted),
            MoveDoneToBottom = Bool("done_to_bottom", d.MoveDoneToBottom),
            ShowReminderMark = Bool("reminder_mark", d.ShowReminderMark),
            TagDisplay = ParseEnum("tag_display", d.TagDisplay),
            UnknownTag = ParseEnum("unknown_tag", d.UnknownTag),
            LineGap = Int("line_gap", d.LineGap),
            PastWeeks = Int("past_weeks", d.PastWeeks),
            CompleteSound = Bool("complete_sound", d.CompleteSound),
            ReminderSound = Bool("reminder_sound", d.ReminderSound),
            BugiAlert = Bool("bugi_alert", d.BugiAlert),
            BugiSchedule = Bool("bugi_schedule", d.BugiSchedule),
            BugiScheduleTitles = Bool("bugi_schedule_titles", d.BugiScheduleTitles),
            Mode = ParseEnum("mode", d.Mode),
            FirstDayOfWeek = ParseEnum("first_dow", d.FirstDayOfWeek),
            MaxRows = Int("max_rows", d.MaxRows),
            ShowWeekNumbers = Bool("week_numbers", d.ShowWeekNumbers),
            WeekRule = ParseEnum("week_rule", d.WeekRule),
            OffDaysMask = Int("off_days", d.OffDaysMask),
            ShowOffDays = Bool("show_off_days", d.ShowOffDays),
            FontFamily = Str("font") ?? d.FontFamily,
            FontSize = ParseDouble("font_size", d.FontSize),
            TextColor = Str("text_color") ?? d.TextColor,
            OffDayColor = Str("off_color") ?? d.OffDayColor,
            BackgroundColor = Str("bg_color") ?? d.BackgroundColor,
            BackgroundOpacity = ParseDouble("bg_opacity", d.BackgroundOpacity),
            NoteOpacity = ParseDouble("note_opacity", d.NoteOpacity),
            Shadow = Bool("shadow", d.Shadow),
            CellGap = Int("cell_gap", d.CellGap),
            SkinFolder = Str("skin_folder") ?? d.SkinFolder,
            SkinFit = ParseEnum("skin_fit", d.SkinFit),
            SkinRotateMinutes = Int("skin_rotate", d.SkinRotateMinutes),
        };
        return s.Sanitized();
    }

    public void Save(BoardSettings settings)
    {
        var s = settings.Sanitized();
        var inv = CultureInfo.InvariantCulture;
        static string B(bool v) => v ? "1" : "0";
        store.SetMany([
            (Prefix + "show_lunar", B(s.ShowLunar)),
            (Prefix + "show_terms", B(s.ShowSolarTerms)),
            (Prefix + "show_holidays", B(s.ShowHolidays)),
            (Prefix + "show_festivals", B(s.ShowFestivals)),
            (Prefix + "holiday_color", s.HolidayColor),
            (Prefix + "holiday_bg_color", s.HolidayBgColor),
            (Prefix + "term_color", s.TermColor),
            (Prefix + "bullet", s.Bullet.ToString()),
            (Prefix + "show_completed", B(s.ShowCompleted)),
            (Prefix + "done_to_bottom", B(s.MoveDoneToBottom)),
            (Prefix + "reminder_mark", B(s.ShowReminderMark)),
            (Prefix + "tag_display", s.TagDisplay.ToString()),
            (Prefix + "unknown_tag", s.UnknownTag.ToString()),
            (Prefix + "line_gap", s.LineGap.ToString(inv)),
            (Prefix + "past_weeks", s.PastWeeks.ToString(inv)),
            (Prefix + "complete_sound", B(s.CompleteSound)),
            (Prefix + "reminder_sound", B(s.ReminderSound)),
            (Prefix + "bugi_alert", B(s.BugiAlert)),
            (Prefix + "bugi_schedule", B(s.BugiSchedule)),
            (Prefix + "bugi_schedule_titles", B(s.BugiScheduleTitles)),
            (Prefix + "mode", s.Mode.ToString()),
            (Prefix + "first_dow", s.FirstDayOfWeek.ToString()),
            (Prefix + "max_rows", s.MaxRows.ToString(inv)),
            (Prefix + "week_numbers", B(s.ShowWeekNumbers)),
            (Prefix + "week_rule", s.WeekRule.ToString()),
            (Prefix + "off_days", s.OffDaysMask.ToString(inv)),
            (Prefix + "show_off_days", B(s.ShowOffDays)),
            (Prefix + "font", s.FontFamily),
            (Prefix + "font_size", s.FontSize.ToString("R", inv)),
            (Prefix + "text_color", s.TextColor),
            (Prefix + "off_color", s.OffDayColor),
            (Prefix + "bg_color", s.BackgroundColor),
            (Prefix + "bg_opacity", s.BackgroundOpacity.ToString("R", inv)),
            (Prefix + "note_opacity", s.NoteOpacity.ToString("R", inv)),
            (Prefix + "shadow", B(s.Shadow)),
            (Prefix + "cell_gap", s.CellGap.ToString(inv)),
            (Prefix + "skin_folder", s.SkinFolder),
            (Prefix + "skin_fit", s.SkinFit.ToString()),
            (Prefix + "skin_rotate", s.SkinRotateMinutes.ToString(inv)),
        ]);
    }

    /// <summary>"Restore defaults" for every appearance/layout key. Window geometry (board.x/y/w/h) is kept.</summary>
    public void ResetToDefaults()
    {
        string[] geometry = ["board.x", "board.y", "board.w", "board.h"];
        foreach (var key in store.GetAll(Prefix).Keys)
            if (!geometry.Contains(key)) store.Remove(key);
    }
}
