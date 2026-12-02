namespace DeskCal.Data;

/// <summary>
/// A cheap fingerprint of everything a sync carries (to-dos, events, notes, tags, D-days, repeat rules, reminders, tag links, skipped
/// days, the timetable): it changes whenever any of them is added, edited or deleted - by this program or by another process on the
/// same database (the MCP server). Comparing fingerprints tells "something was edited since the last sync" without collecting the
/// whole calendar. Edit times only grow, soft deletes move them, hard deletes change counts, inserts move rowids.
/// </summary>
public sealed class ChangeWatch(DeskCalDb db)
{
    private const string Sql = """
        SELECT
          (SELECT COUNT(*) || ':' || COALESCE(MAX(updated_at), 0) FROM items) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(MAX(updated_at), 0) FROM events) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(MAX(updated_at), 0) FROM notes) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(MAX(updated_at), 0) FROM tags) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(MAX(updated_at), 0) FROM countdowns) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(MAX(updated_at), 0) FROM item_series) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(MAX(rowid), 0) || ':' || TOTAL(offset_minutes) FROM reminders) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(MAX(rowid), 0) FROM entity_tags) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(MAX(rowid), 0) FROM event_exceptions) || '|' ||
          (SELECT COUNT(*) || ':' || COALESCE(MAX(rowid), 0) FROM timetable_cells) || '|' ||
          COALESCE((SELECT value FROM settings WHERE key = 'timetable.updated_at'), '0')
        """;

    public string Fingerprint()
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = Sql;
        return cmd.ExecuteScalar() as string ?? "";
    }
}

/// <summary>
/// When to sync after local edits: once the calendar differs from what the last sync left AND has stopped changing (two looks in a row
/// see the same fingerprint), so a burst of typing makes one sync, not many. Pure logic: the caller looks every so often (the desktop
/// every 30 seconds) and calls <see cref="MarkSynced"/> after each sync, whoever started it.
/// </summary>
public sealed class QuickSyncGate
{
    private string? _synced, _lastSeen;

    /// <summary>Record the fingerprint a finished sync left behind (changes it brought in from elsewhere are not local edits).</summary>
    public void MarkSynced(string fingerprint) { _synced = fingerprint; _lastSeen = fingerprint; }

    /// <summary>True when a sync should start now.</summary>
    public bool Observe(string fingerprint)
    {
        if (_synced is null) { MarkSynced(fingerprint); return false; }   // the first look only sets the baseline
        bool settled = fingerprint == _lastSeen;
        _lastSeen = fingerprint;
        return settled && fingerprint != _synced;
    }
}
