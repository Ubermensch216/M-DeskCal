namespace DeskCal.Data;

/// <summary>
/// A cheap fingerprint of everything a sync carries (to-dos, events, notes, tags, D-days, repeat rules, reminders, tag links, skipped
/// days, the timetable, and optionally holidays.json): it changes whenever any of them is added, edited or deleted - by this program
/// or by another process on the same database (the MCP server). Comparing fingerprints tells "something was edited since the last sync"
/// without collecting the whole calendar. Including masked timestamp sums ensures edits are still noticed even if another device synced
/// a record with a future timestamp (clock skew).
/// </summary>
public sealed class ChangeWatch(DeskCalDb db, string? holidaysPath)
{
    public ChangeWatch(DeskCalDb db) : this(db, null) { }

    private const string Sql = """
        SELECT
          (SELECT COUNT(*) || ':' || COALESCE(MAX(updated_at), 0) || ':' || COALESCE(SUM(updated_at & 2147483647), 0) FROM items) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(MAX(updated_at), 0) || ':' || COALESCE(SUM(updated_at & 2147483647), 0) FROM events) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(MAX(updated_at), 0) || ':' || COALESCE(SUM(updated_at & 2147483647), 0) FROM notes) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(MAX(updated_at), 0) || ':' || COALESCE(SUM(updated_at & 2147483647), 0) FROM tags) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(MAX(updated_at), 0) || ':' || COALESCE(SUM(updated_at & 2147483647), 0) FROM countdowns) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(MAX(updated_at), 0) || ':' || COALESCE(SUM(updated_at & 2147483647), 0) FROM item_series) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(MAX(rowid), 0) || ':' || TOTAL(offset_minutes) || ':' || COALESCE(GROUP_CONCAT(SUBSTR(id, 1, 8) || ':' || COALESCE(custom_time, '') || ':' || COALESCE(sound, '')), '') FROM reminders) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(MAX(rowid), 0) || ':' || COALESCE(SUM(pos + UNICODE(tag_id)), 0) FROM entity_tags) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(GROUP_CONCAT(event_id || ':' || day), '') FROM event_exceptions) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(MAX(rowid), 0) FROM timetable_cells) || '|' ||
          COALESCE((SELECT value FROM settings WHERE key = 'timetable.updated_at'), '0')
        """;

    private const string EventSql = """
        SELECT
          (SELECT COUNT(*) || ':' || COALESCE(MAX(updated_at), 0) || ':' || COALESCE(SUM(updated_at & 2147483647), 0) FROM events) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(GROUP_CONCAT(event_id || ':' || day), '') FROM event_exceptions) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(MAX(rowid), 0) || ':' || TOTAL(offset_minutes) || ':' || COALESCE(GROUP_CONCAT(SUBSTR(id, 1, 8) || ':' || COALESCE(custom_time, '') || ':' || COALESCE(sound, '')), '') FROM reminders WHERE owner_type = 1)
        """;

    public string Fingerprint()
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = Sql;
        string fp = cmd.ExecuteScalar() as string ?? "";
        if (string.IsNullOrEmpty(holidaysPath)) return fp;
        return fp + "|" + FileStamp(holidaysPath);
    }

    /// <summary>A cheap fingerprint of event-only data (events, skipped occurrences, event reminders) for CalDAV sync.</summary>
    public string EventFingerprint()
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = EventSql;
        return cmd.ExecuteScalar() as string ?? "";
    }

    private static string FileStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? $"h:{info.LastWriteTimeUtc.Ticks}:{info.Length}" : "h:0";
        }
        catch (IOException) { return "h:err"; }
        catch (UnauthorizedAccessException) { return "h:err"; }
    }
}

/// <summary>
/// Tracks whether local calendar data has changed since the last completed sync.
/// Supports both debounced polling (<see cref="Observe"/>: waits for two identical looks in a row)
/// and event-driven immediate sync (<see cref="IsDirty"/>: true as soon as the fingerprint differs from the synced baseline).
/// Call <see cref="MarkSynced"/> after each successful sync so remote changes pulled in are not re-uploaded.
/// </summary>
public sealed class QuickSyncGate
{
    private string? _synced, _lastSeen;

    /// <summary>Record the fingerprint a finished sync left behind (changes it brought in from elsewhere are not local edits).</summary>
    public void MarkSynced(string fingerprint) { _synced = fingerprint; _lastSeen = fingerprint; }

    /// <summary>True when a sync should start now (requires two identical observations in a row).</summary>
    public bool Observe(string fingerprint)
    {
        if (_synced is null) { MarkSynced(fingerprint); return false; }   // the first look only sets the baseline
        bool settled = fingerprint == _lastSeen;
        _lastSeen = fingerprint;
        return settled && fingerprint != _synced;
    }

    /// <summary>True as soon as <paramref name="fingerprint"/> differs from the synced baseline (first call only sets the baseline).</summary>
    public bool IsDirty(string fingerprint)
    {
        if (_synced is null) { MarkSynced(fingerprint); return false; }
        _lastSeen = fingerprint;
        return fingerprint != _synced;
    }
}
