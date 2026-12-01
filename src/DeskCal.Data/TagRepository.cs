using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using DeskCal.Core;
using Microsoft.Data.Sqlite;

namespace DeskCal.Data;

/// <summary>
/// Manages topic tags (<c>tags</c>) and their ordered assignment to events and day-cell items (<c>entity_tags</c>).
/// Position 0 is the entry's primary topic (used for default cell colour and 100%-summed time breakdown).
/// </summary>
public sealed partial class TagRepository(DeskCalDb db, IClock clock) : RepoBase(db, clock)
{
    internal const string Cols = "id, name, color, icon, sort, archived, private, goal, journal, rules, updated_at, deleted";

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(TagGoal))]
    [JsonSerializable(typeof(TagJournalConfig))]
    [JsonSerializable(typeof(TagRules))]
    private sealed partial class TagJsonContext : JsonSerializerContext;

    public IReadOnlyList<Tag> List(bool includeArchived = true)
    {
        using var c = Db.Open();
        string sql = includeArchived
            ? $"SELECT {Cols} FROM tags WHERE deleted = 0 ORDER BY sort, name"
            : $"SELECT {Cols} FROM tags WHERE deleted = 0 AND archived = 0 ORDER BY sort, name";
        using var cmd = Cmd(c, sql);
        return ReadAll(cmd, Map);
    }

    public Tag? Get(string id)
    {
        using var c = Db.Open();
        using var cmd = Cmd(c, $"SELECT {Cols} FROM tags WHERE id = $i", null, ("$i", id));
        using var r = cmd.ExecuteReader();
        return r.Read() ? Map(r) : null;
    }

    public Tag? FindByName(string name)
    {
        string? norm = TagSyntax.NormalizeName(name);
        if (norm is null) return null;
        string key = TagSyntax.CanonicalKey(norm);
        using var c = Db.Open();
        using var cmd = Cmd(c, $"SELECT {Cols} FROM tags WHERE norm_name = $n AND deleted = 0", null, ("$n", key));
        using var r = cmd.ExecuteReader();
        return r.Read() ? Map(r) : null;
    }

    public Tag Create(
        string name,
        string? color = null,
        string? icon = null,
        bool isPrivate = false,
        TagGoal? goal = null,
        TagJournalConfig? journal = null,
        TagRules? rules = null)
    {
        string norm = TagSyntax.NormalizeName(name)
            ?? throw new ArgumentException($"올바르지 않은 주제 이름입니다: '{name}'", nameof(name));
        string key = TagSyntax.CanonicalKey(norm);
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        using (var dup = Cmd(c, "SELECT id FROM tags WHERE norm_name = $n AND deleted = 0", tx, ("$n", key)))
            if (dup.ExecuteScalar() is not null)
                throw new InvalidOperationException($"이미 같은 이름의 주제가 있습니다: #{norm}");

        int nextSort = 0;
        using (var sc = Cmd(c, "SELECT COALESCE(MAX(sort), -1) + 1 FROM tags WHERE deleted = 0", tx))
            nextSort = Convert.ToInt32(sc.ExecuteScalar());

        string resolvedColor = CleanHex(color) ?? TagPresets.ColorForIndex(nextSort);
        string? resolvedIcon = string.IsNullOrWhiteSpace(icon) ? null : icon.Trim();
        long now = Clock.NowMs;
        var tag = new Tag(NewId(), norm, resolvedColor, resolvedIcon, nextSort, false, isPrivate, goal, journal, rules, now, false);

        using (var ins = Cmd(c,
            "INSERT INTO tags(id, name, norm_name, color, icon, sort, archived, private, goal, journal, rules, updated_at, deleted) " +
            "VALUES($id,$n,$nn,$col,$ic,$s,0,$pr,$g,$j,$ru,$u,0)", tx,
            ("$id", tag.Id), ("$n", tag.Name), ("$nn", key), ("$col", tag.Color), ("$ic", tag.Icon), ("$s", tag.Sort),
            ("$pr", tag.IsPrivate ? 1 : 0), ("$g", Serialize(tag.Goal)), ("$j", Serialize(tag.Journal)), ("$ru", Serialize(tag.Rules)), ("$u", now)))
            ins.ExecuteNonQuery();

        tx.Commit();
        return tag;
    }

    public Tag GetOrCreate(string name)
    {
        if (FindByName(name) is { } existing) return existing;
        return Create(name);
    }

    public bool Update(Tag tag)
    {
        string norm = TagSyntax.NormalizeName(tag.Name)
            ?? throw new ArgumentException($"올바르지 않은 주제 이름입니다: '{tag.Name}'", nameof(tag));
        string key = TagSyntax.CanonicalKey(norm);
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        using (var dup = Cmd(c, "SELECT id FROM tags WHERE norm_name = $n AND id <> $id AND deleted = 0", tx, ("$n", key), ("$id", tag.Id)))
            if (dup.ExecuteScalar() is not null)
                throw new InvalidOperationException($"이미 같은 이름의 주제가 있습니다: #{norm}");

        long now = Clock.NowMs;
        string col = CleanHex(tag.Color) ?? "#4C8DFF";
        string? icon = string.IsNullOrWhiteSpace(tag.Icon) ? null : tag.Icon.Trim();
        using var cmd = Cmd(c,
            "UPDATE tags SET name=$n, norm_name=$nn, color=$col, icon=$ic, sort=$s, archived=$a, private=$pr, goal=$g, journal=$j, rules=$ru, updated_at=$u " +
            "WHERE id=$id AND deleted=0", tx,
            ("$id", tag.Id), ("$n", norm), ("$nn", key), ("$col", col), ("$ic", icon), ("$s", tag.Sort),
            ("$a", tag.Archived ? 1 : 0), ("$pr", tag.IsPrivate ? 1 : 0),
            ("$g", Serialize(tag.Goal)), ("$j", Serialize(tag.Journal)), ("$ru", Serialize(tag.Rules)), ("$u", now));
        int changed = cmd.ExecuteNonQuery();
        tx.Commit();
        return changed > 0;
    }

    public bool Rename(string id, string newName)
    {
        var cur = Get(id);
        if (cur is null || cur.Deleted) return false;
        return Update(cur with { Name = newName });
    }

    public bool SetArchived(string id, bool archived)
    {
        using var c = Db.Open();
        using var cmd = Cmd(c, "UPDATE tags SET archived=$a, updated_at=$u WHERE id=$id AND deleted=0", null,
            ("$a", archived ? 1 : 0), ("$u", Clock.NowMs), ("$id", id));
        return cmd.ExecuteNonQuery() > 0;
    }

    public void Reorder(IReadOnlyList<string> orderedIds)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        long now = Clock.NowMs;
        for (int i = 0; i < orderedIds.Count; i++)
        {
            using var cmd = Cmd(c, "UPDATE tags SET sort=$s, updated_at=$u WHERE id=$id AND deleted=0", tx,
                ("$s", i), ("$u", now), ("$id", orderedIds[i]));
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>Merge <paramref name="fromId"/> into <paramref name="intoId"/>: re-link all entries and soft-delete <paramref name="fromId"/>.</summary>
    public bool Merge(string fromId, string intoId)
    {
        if (fromId == intoId) return false;
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        using (var chk = Cmd(c, "SELECT COUNT(*) FROM tags WHERE id IN ($a, $b) AND deleted = 0", tx, ("$a", fromId), ("$b", intoId)))
            if (Convert.ToInt32(chk.ExecuteScalar()) < 2) return false;

        long now = Clock.NowMs;
        var affected = new List<(string Entity, string EntityId, int Pos)>();
        using (var sel = Cmd(c, "SELECT entity, entity_id, pos FROM entity_tags WHERE tag_id = $f", tx, ("$f", fromId)))
        using (var r = sel.ExecuteReader())
            while (r.Read()) affected.Add((r.GetString(0), r.GetString(1), r.GetInt32(2)));

        foreach (var (ent, eid, pos) in affected)
        {
            using (var ins = Cmd(c, "INSERT OR IGNORE INTO entity_tags(entity, entity_id, tag_id, pos) VALUES($e,$ei,$t,$p)", tx,
                ("$e", ent), ("$ei", eid), ("$t", intoId), ("$p", pos)))
                ins.ExecuteNonQuery();
            using (var del = Cmd(c, "DELETE FROM entity_tags WHERE entity=$e AND entity_id=$ei AND tag_id=$f", tx,
                ("$e", ent), ("$ei", eid), ("$f", fromId)))
                del.ExecuteNonQuery();
            NormalizePositions(c, tx, ent, eid);
            TouchEntity(c, tx, ent, eid, now);
        }

        using (var sd = Cmd(c, "UPDATE tags SET deleted=1, updated_at=$u WHERE id=$f", tx, ("$u", now), ("$f", fromId)))
            sd.ExecuteNonQuery();

        tx.Commit();
        return true;
    }

    /// <summary>Soft-delete a tag and unlink all entries (they become uncategorized if they had no other tags).</summary>
    public bool SoftDelete(string id)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        long now = Clock.NowMs;

        var affected = new List<(string Entity, string EntityId)>();
        using (var sel = Cmd(c, "SELECT entity, entity_id FROM entity_tags WHERE tag_id = $id", tx, ("$id", id)))
        using (var r = sel.ExecuteReader())
            while (r.Read()) affected.Add((r.GetString(0), r.GetString(1)));

        using (var del = Cmd(c, "DELETE FROM entity_tags WHERE tag_id = $id", tx, ("$id", id)))
            del.ExecuteNonQuery();
        foreach (var (ent, eid) in affected)
        {
            NormalizePositions(c, tx, ent, eid);
            TouchEntity(c, tx, ent, eid, now);
        }

        using var sd = Cmd(c, "UPDATE tags SET deleted=1, updated_at=$u WHERE id=$id AND deleted=0", tx, ("$u", now), ("$id", id));
        int changed = sd.ExecuteNonQuery();
        tx.Commit();
        return changed > 0;
    }

    /// <summary>Create preset tags that do not already exist by name. Returns how many were created.</summary>
    public int ApplyPreset(IReadOnlyList<TagPresets.PresetTag> preset)
    {
        int created = 0;
        foreach (var p in preset)
        {
            if (FindByName(p.Name) is not null) continue;
            Create(p.Name, p.Color, p.Icon, journal: p.Journal, rules: p.Keywords.Length > 0 ? new TagRules(p.Keywords) : null);
            created++;
        }
        return created;
    }

    public Dictionary<string, (int Events, int Items)> GetUsageCounts()
    {
        var map = new Dictionary<string, (int Events, int Items)>(StringComparer.Ordinal);
        using var c = Db.Open();
        using (var cmd = Cmd(c,
            "SELECT et.tag_id, COUNT(*) FROM entity_tags et JOIN events e ON e.id = et.entity_id " +
            "WHERE et.entity = 'event' AND e.deleted = 0 GROUP BY et.tag_id"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) map[r.GetString(0)] = (r.GetInt32(1), 0);

        using (var cmd = Cmd(c,
            "SELECT et.tag_id, COUNT(*) FROM entity_tags et JOIN items i ON i.id = et.entity_id " +
            "WHERE et.entity = 'item' AND i.deleted = 0 GROUP BY et.tag_id"))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                string id = r.GetString(0);
                int items = r.GetInt32(1);
                map[id] = map.TryGetValue(id, out var cur) ? (cur.Events, items) : (0, items);
            }
        return map;
    }

    public (int Events, int Items) CountLinked(string tagId) =>
        GetUsageCounts().TryGetValue(tagId, out var c) ? c : (0, 0);

    // ---- entity_tags assignment ------------------------------------------------------------------

    public IReadOnlyList<string> GetEntityTagIds(string entity, string entityId)
    {
        using var c = Db.Open();
        using var cmd = Cmd(c,
            "SELECT et.tag_id FROM entity_tags et JOIN tags t ON t.id = et.tag_id " +
            "WHERE et.entity = $e AND et.entity_id = $ei AND t.deleted = 0 ORDER BY et.pos", null,
            ("$e", entity), ("$ei", entityId));
        return ReadAll(cmd, r => r.GetString(0));
    }

    public IReadOnlyList<Tag> GetEntityTags(string entity, string entityId)
    {
        using var c = Db.Open();
        using var cmd = Cmd(c,
            $"SELECT {PrefixedCols("t")} FROM entity_tags et JOIN tags t ON t.id = et.tag_id " +
            "WHERE et.entity = $e AND et.entity_id = $ei AND t.deleted = 0 ORDER BY et.pos", null,
            ("$e", entity), ("$ei", entityId));
        return ReadAll(cmd, Map);
    }

    /// <summary>Load tags for every entity of <paramref name="entity"/> ("item" or "event") in one query.</summary>
    public Dictionary<string, List<Tag>> GetAllEntityTags(string entity)
    {
        var map = new Dictionary<string, List<Tag>>(StringComparer.Ordinal);
        using var c = Db.Open();
        using var cmd = Cmd(c,
            $"SELECT et.entity_id, {PrefixedCols("t")} FROM entity_tags et JOIN tags t ON t.id = et.tag_id " +
            "WHERE et.entity = $e AND t.deleted = 0 ORDER BY et.entity_id, et.pos", null, ("$e", entity));
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string eid = r.GetString(0);
            var tag = Map(r, offset: 1);
            (map.TryGetValue(eid, out var list) ? list : map[eid] = []).Add(tag);
        }
        return map;
    }

    public Dictionary<string, List<Tag>> GetEntityTagsBulk(string entity, IEnumerable<string> entityIds)
    {
        var ids = entityIds.Distinct(StringComparer.Ordinal).ToList();
        var map = new Dictionary<string, List<Tag>>(StringComparer.Ordinal);
        if (ids.Count == 0) return map;

        using var c = Db.Open();
        // Chunk in batches of 400 to stay well under SQLite variable limit
        for (int start = 0; start < ids.Count; start += 400)
        {
            var chunk = ids.GetRange(start, Math.Min(400, ids.Count - start));
            var pars = new List<(string, object?)> { ("$e", entity) };
            var names = new List<string>(chunk.Count);
            for (int i = 0; i < chunk.Count; i++)
            {
                string p = "$id" + i;
                names.Add(p);
                pars.Add((p, chunk[i]));
            }
            using var cmd = Cmd(c,
                $"SELECT et.entity_id, {PrefixedCols("t")} FROM entity_tags et JOIN tags t ON t.id = et.tag_id " +
                $"WHERE et.entity = $e AND t.deleted = 0 AND et.entity_id IN ({string.Join(",", names)}) ORDER BY et.entity_id, et.pos",
                null, [.. pars]);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string eid = r.GetString(0);
                var tag = Map(r, offset: 1);
                (map.TryGetValue(eid, out var list) ? list : map[eid] = []).Add(tag);
            }
        }
        return map;
    }

    /// <summary>Replace the ordered tag list on an item or event. Bumps parent updated_at if changed.</summary>
    public bool SetEntityTags(string entity, string entityId, IEnumerable<string> tagIds)
    {
        var clean = tagIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var current = new List<string>();
        using (var sel = Cmd(c, "SELECT tag_id FROM entity_tags WHERE entity=$e AND entity_id=$ei ORDER BY pos", tx, ("$e", entity), ("$ei", entityId)))
        using (var r = sel.ExecuteReader())
            while (r.Read()) current.Add(r.GetString(0));

        if (current.SequenceEqual(clean, StringComparer.Ordinal)) return false;

        ReplaceEntityTagsInTx(c, tx, entity, entityId, clean);
        TouchEntity(c, tx, entity, entityId, Clock.NowMs);
        tx.Commit();
        return true;
    }

    public HashSet<string> GetEntityIdsByTag(string entity, string tagId)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        using var c = Db.Open();
        using var cmd = Cmd(c, "SELECT entity_id FROM entity_tags WHERE entity=$e AND tag_id=$t", null, ("$e", entity), ("$t", tagId));
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add(r.GetString(0));
        return set;
    }

    /// <summary>Copy ordered tags from one entity to another inside an existing transaction.</summary>
    internal static void CopyEntityTagsInTx(SqliteConnection c, SqliteTransaction tx, string entity, string fromId, string toId)
    {
        var tagIds = new List<string>();
        using (var sel = Cmd(c, "SELECT tag_id FROM entity_tags WHERE entity=$e AND entity_id=$f ORDER BY pos", tx, ("$e", entity), ("$f", fromId)))
        using (var r = sel.ExecuteReader())
            while (r.Read()) tagIds.Add(r.GetString(0));
        if (tagIds.Count > 0) ReplaceEntityTagsInTx(c, tx, entity, toId, tagIds);
    }

    internal static void ReplaceEntityTagsInTx(SqliteConnection c, SqliteTransaction tx, string entity, string entityId, IReadOnlyList<string> tagIds)
    {
        using (var del = Cmd(c, "DELETE FROM entity_tags WHERE entity=$e AND entity_id=$ei", tx, ("$e", entity), ("$ei", entityId)))
            del.ExecuteNonQuery();
        for (int i = 0; i < tagIds.Count; i++)
        {
            using var ins = Cmd(c, "INSERT OR IGNORE INTO entity_tags(entity, entity_id, tag_id, pos) VALUES($e,$ei,$t,$p)", tx,
                ("$e", entity), ("$ei", entityId), ("$t", tagIds[i]), ("$p", i));
            ins.ExecuteNonQuery();
        }
    }

    // ---- helpers ---------------------------------------------------------------------------------

    private static void NormalizePositions(SqliteConnection c, SqliteTransaction tx, string entity, string entityId)
    {
        var ids = new List<string>();
        using (var sel = Cmd(c, "SELECT tag_id FROM entity_tags WHERE entity=$e AND entity_id=$ei ORDER BY pos, tag_id", tx, ("$e", entity), ("$ei", entityId)))
        using (var r = sel.ExecuteReader())
            while (r.Read()) ids.Add(r.GetString(0));
        for (int i = 0; i < ids.Count; i++)
        {
            using var upd = Cmd(c, "UPDATE entity_tags SET pos=$p WHERE entity=$e AND entity_id=$ei AND tag_id=$t", tx,
                ("$p", i), ("$e", entity), ("$ei", entityId), ("$t", ids[i]));
            upd.ExecuteNonQuery();
        }
    }

    private static void TouchEntity(SqliteConnection c, SqliteTransaction tx, string entity, string entityId, long now)
    {
        string? table = entity switch { EntityNames.Item => "items", EntityNames.Event => "events", _ => null };
        if (table is null) return;
        using var cmd = Cmd(c, $"UPDATE {table} SET updated_at=$u WHERE id=$i", tx, ("$u", now), ("$i", entityId));
        cmd.ExecuteNonQuery();
    }

    private static string PrefixedCols(string alias) =>
        string.Join(", ", Cols.Split(", ").Select(col => $"{alias}.{col}"));

    internal static Tag Map(SqliteDataReader r) => Map(r, 0);

    internal static Tag Map(SqliteDataReader r, int offset) => new(
        r.GetString(offset + 0),
        r.GetString(offset + 1),
        r.GetString(offset + 2),
        Str(r, offset + 3),
        r.GetInt32(offset + 4),
        r.GetInt32(offset + 5) != 0,
        r.GetInt32(offset + 6) != 0,
        Deserialize(Str(r, offset + 7), TagJsonContext.Default.TagGoal),
        Deserialize(Str(r, offset + 8), TagJsonContext.Default.TagJournalConfig),
        Deserialize(Str(r, offset + 9), TagJsonContext.Default.TagRules),
        r.GetInt64(offset + 10),
        r.GetInt32(offset + 11) != 0);

    internal static string? Serialize(TagGoal? value) =>
        value is null ? null : JsonSerializer.Serialize(value, TagJsonContext.Default.TagGoal);

    internal static string? Serialize(TagJournalConfig? value) =>
        value is null ? null : JsonSerializer.Serialize(value, TagJsonContext.Default.TagJournalConfig);

    internal static string? Serialize(TagRules? value) =>
        value is null ? null : JsonSerializer.Serialize(value, TagJsonContext.Default.TagRules);

    private static T? Deserialize<T>(string? json, JsonTypeInfo<T> typeInfo) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize(json, typeInfo); }
        catch (JsonException) { return null; }
    }

    public static string? CleanHex(string? color)
    {
        if (string.IsNullOrWhiteSpace(color)) return null;
        string s = color.Trim();
        if (s.Length == 7 && s[0] == '#' && s[1..].All(Uri.IsHexDigit)) return s.ToUpperInvariant();
        return null;
    }
}
