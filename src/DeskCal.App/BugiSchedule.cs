using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using DeskCal.Core;
using DeskCal.Data;

namespace DeskCal.App;

/// <summary>
/// Shares today's and tomorrow's schedule with a running deskPet_Bugi through its local API (<c>PUT /api/schedule</c> on
/// 127.0.0.1), so Bugi can talk and move along with the day: a morning briefing, 30 minutes before / at the start / after an
/// event, tomorrow's big event before leaving work. Repeating events are expanded here (Bugi cannot read the database).
/// What goes out: dates, times, titles (unless turned off or the content lock is on), #tags (unless locked) and done flags —
/// never event bodies or notes.
/// </summary>
internal static class BugiSchedule
{
    internal const int MaxEvents = 200, MaxTitle = 100, MaxTags = 10;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMilliseconds(1500) };

    internal sealed record Input(
        DateOnly Today, DateTime Now,
        IReadOnlyList<EventOccurrence> Events, IReadOnlyDictionary<string, List<Tag>> EventTags,
        IReadOnlyList<Item> Items, IReadOnlyDictionary<string, List<Tag>> ItemTags,
        IReadOnlyList<(string Title, int Days)> Countdowns,
        bool Titles, bool Tags);

    /// <summary>Reads what Bugi needs for today and tomorrow from the repositories.</summary>
    internal static Input Collect(EventRepository events, ItemRepository items, TagRepository tags, CountdownRepository countdowns,
                                  Func<DateOnly, bool>? isDayOff, DateTime now, bool titles, bool tagsAllowed)
    {
        var today = DateOnly.FromDateTime(now);
        var tomorrow = today.AddDays(1);
        var occ = EventOccurrences.Expand(events.GetAllActive(), events.GetExceptions(), today, tomorrow, isDayOff);
        var list = items.GetRange(D(today), D(tomorrow)).Where(i => !i.Deleted && i.Kind == ItemKind.Todo).ToList();
        var cds = CountdownCalc.Ordered(countdowns.List(), today)
            .Where(x => !x.Status.Elapsed && x.Status.Days >= 0 && x.Status.Days <= 7)
            .Select(x => (x.Countdown.Title, x.Status.Days)).ToList();
        return new Input(today, now, occ, tags.GetAllEntityTags(EntityNames.Event), list, tags.GetAllEntityTags(EntityNames.Item), cds, titles, tagsAllowed);
    }

    /// <summary>The JSON body for Bugi's <c>PUT /api/schedule</c>.</summary>
    internal static string BuildJson(Input input)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("source", "m-deskcal");
            w.WriteNumber("version", 1);
            w.WriteString("today", D(input.Today));
            w.WriteString("received", input.Now.ToString("s", CultureInfo.InvariantCulture));
            w.WriteBoolean("titles", input.Titles);
            w.WriteStartArray("events");
            int n = 0;
            foreach (var day in new[] { input.Today, input.Today.AddDays(1) })
            {
                foreach (var o in input.Events.Where(o => o.CoversDay(day)))
                {
                    if (n++ >= MaxEvents) break;
                    bool startsToday = o.Date == day;
                    bool timed = startsToday && !o.IsAllDay;
                    w.WriteStartObject();
                    w.WriteString("id", o.Event.Id);
                    w.WriteString("kind", "event");
                    w.WriteString("date", D(day));
                    if (timed)
                    {
                        w.WriteString("start", T(o.StartTime!.Value));
                        if (!o.IsMultiDay && o.EndTime is { } end) w.WriteString("end", T(end));
                    }
                    w.WriteBoolean("allDay", !timed);
                    w.WriteBoolean("done", o.Event.Done);
                    w.WriteString("title", input.Titles ? Title(o.Event.Title) : "");
                    WriteTags(w, input.Tags ? input.EventTags.GetValueOrDefault(o.Event.Id) : null);
                    w.WriteEndObject();
                }
                foreach (var i in input.Items.Where(i => i.Day == D(day)))
                {
                    if (n++ >= MaxEvents) break;
                    w.WriteStartObject();
                    w.WriteString("id", i.Id);
                    w.WriteString("kind", "todo");
                    w.WriteString("date", D(day));
                    w.WriteBoolean("allDay", true);
                    w.WriteBoolean("done", i.Done);
                    w.WriteString("title", input.Titles ? Title(i.Content) : "");
                    WriteTags(w, input.Tags ? input.ItemTags.GetValueOrDefault(i.Id) : null);
                    w.WriteEndObject();
                }
            }
            w.WriteEndArray();
            w.WriteStartArray("countdowns");
            foreach (var (title, days) in input.Countdowns.Take(20))
            {
                w.WriteStartObject();
                w.WriteString("title", input.Titles ? Title(title) : "");
                w.WriteNumber("days", days);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteTags(Utf8JsonWriter w, List<Tag>? tags)
    {
        w.WriteStartArray("tags");
        if (tags is not null) foreach (var t in tags.Take(MaxTags)) w.WriteStringValue(t.Name);
        w.WriteEndArray();
    }

    /// <summary>First line only, trimmed and shortened (a to-do can hold several lines).</summary>
    internal static string Title(string? text)
    {
        string first = (text ?? "").Replace("\r", "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        return first.Length <= MaxTitle ? first : first[..MaxTitle];
    }

    private static string D(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string T(TimeOnly t) => t.ToString("HH\\:mm", CultureInfo.InvariantCulture);

    internal static async Task<bool> PushAsync(string json, HttpMessageInvoker? client = null, string? discoveryPath = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, BugiNotifier.ResolveBaseUrl(discoveryPath) + "/api/schedule")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        return await SendAsync(req, client).ConfigureAwait(false);
    }

    /// <summary>Asks Bugi to forget the shared schedule (when sharing is turned off).</summary>
    internal static async Task<bool> ClearAsync(HttpMessageInvoker? client = null, string? discoveryPath = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete, BugiNotifier.ResolveBaseUrl(discoveryPath) + "/api/schedule");
        return await SendAsync(req, client).ConfigureAwait(false);
    }

    private static async Task<bool> SendAsync(HttpRequestMessage req, HttpMessageInvoker? client)
    {
        try
        {
            using var resp = await (client ?? Http).SendAsync(req, CancellationToken.None).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return false;   // Bugi is not running: try again later
        }
    }
}

/// <summary>
/// Keeps Bugi's copy of the schedule fresh: sends it when the data, the day or the sharing options change, and again every
/// 10 minutes (Bugi may have been started later). While Bugi is unreachable it retries once a minute. Turning sharing off
/// sends one <c>DELETE</c>.
/// </summary>
internal sealed class BugiSchedulePusher : IDisposable
{
    private readonly Func<bool> _enabled;
    private readonly Func<string> _fingerprint;
    private readonly Func<string> _build;
    private readonly DispatcherTimer _timer;
    private string? _sentFingerprint;
    private DateTime _sentAt = DateTime.MinValue, _nextTry = DateTime.MinValue;
    private bool _busy, _shared, _loggedFailure;

    internal BugiSchedulePusher(Func<bool> enabled, Func<string> fingerprint, Func<string> build)
    {
        _enabled = enabled; _fingerprint = fingerprint; _build = build;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _timer.Tick += async (_, _) => await TickAsync();
    }

    internal void Start() { _timer.Start(); _ = TickAsync(); }

    /// <summary>Send soon (e.g. right after a settings change) instead of waiting for the next tick.</summary>
    internal void Kick() { _nextTry = DateTime.MinValue; _ = TickAsync(); }

    private async Task TickAsync()
    {
        if (_busy) return;
        var now = DateTime.Now;
        _busy = true;
        try
        {
            if (!_enabled())
            {
                if (_shared && await BugiSchedule.ClearAsync()) { _shared = false; _sentFingerprint = null; }
                return;
            }
            string fp = _fingerprint() + "|" + now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            bool due = fp != _sentFingerprint || now - _sentAt > TimeSpan.FromMinutes(10);
            if (!due || now < _nextTry) return;
            string json = _build();
            if (await BugiSchedule.PushAsync(json))
            {
                _sentFingerprint = fp; _sentAt = DateTime.Now; _shared = true; _loggedFailure = false;
            }
            else
            {
                _nextTry = DateTime.Now.AddMinutes(1);
                if (!_loggedFailure) { _loggedFailure = true; AppLog.Write("bugi schedule push failed (Bugi not running?)"); }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("bugi schedule push error: " + ex.Message);
            _nextTry = DateTime.Now.AddMinutes(1);
        }
        finally { _busy = false; }
    }

    public void Dispose() => _timer.Stop();
}
