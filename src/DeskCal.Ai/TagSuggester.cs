using DeskCal.Core;
using DeskCal.Data;

namespace DeskCal.Ai;

public sealed record TagSuggestion(
    string Entity,
    string EntityId,
    string Day,
    string Text,
    Tag SuggestedTag,
    double Confidence,
    string Reason);

/// <summary>
/// Suggests topic tags for uncategorized events and to-do items without ever mutating the database on its own.
/// Stage 1: deterministic keyword rules (and exact tag-name matches).
/// Stage 2: local embedding kNN vote against already-tagged entries (when embeddings exist for the current model).
/// </summary>
public static class TagSuggester
{
    public const double MinNeighborSim = 0.55;
    public const double MinVoteConfidence = 0.58;

    /// <summary>Suggest a single best tag for a piece of text using keyword rules only.</summary>
    public static (Tag Tag, double Confidence, string Reason)? MatchByRules(string text, IReadOnlyList<Tag> activeTags)
    {
        if (string.IsNullOrWhiteSpace(text) || activeTags.Count == 0) return null;
        foreach (var tag in activeTags)
        {
            if (tag.Archived || tag.Deleted) continue;
            if (tag.Rules?.Keywords is { Count: > 0 } kws)
            {
                foreach (var kw in kws)
                {
                    if (string.IsNullOrWhiteSpace(kw)) continue;
                    if (text.Contains(kw.Trim(), StringComparison.OrdinalIgnoreCase))
                        return (tag, 0.90, $"키워드 '{kw.Trim()}'");
                }
            }
            if (tag.Name.Length >= 2 && text.Contains(tag.Name, StringComparison.OrdinalIgnoreCase))
                return (tag, 0.85, $"주제 이름 '#{tag.Name}'");
        }
        return null;
    }

    /// <summary>Scan uncategorized events and items and propose tags using rules first, then local embedding kNN vote.</summary>
    public static IReadOnlyList<TagSuggestion> SuggestUncategorized(
        EventRepository events,
        ItemRepository items,
        TagRepository tags,
        EmbeddingRepository? embeddings = null,
        string? embedModel = null,
        int maxResults = 80)
    {
        var activeTags = tags.List(includeArchived: false);
        if (activeTags.Count == 0) return [];
        var tagById = activeTags.ToDictionary(t => t.Id, StringComparer.Ordinal);

        var evTags = tags.GetAllEntityTags(EntityNames.Event);
        var itTags = tags.GetAllEntityTags(EntityNames.Item);

        // Optional local embedding vectors for kNN voting
        Dictionary<(string Entity, string Id), float[]>? vecMap = null;
        List<(string PrimaryTagId, float[] Vec)> taggedVecs = [];
        if (embeddings is not null && !string.IsNullOrWhiteSpace(embedModel))
        {
            var rows = embeddings.Load(embedModel);
            if (rows.Count > 0)
            {
                vecMap = rows.ToDictionary(r => (r.Entity, r.EntityId), r => r.Vector);
                foreach (var (eid, tl) in evTags)
                    if (tl.Count > 0 && tagById.ContainsKey(tl[0].Id) && vecMap.TryGetValue((EmbeddingEntity.Event, eid), out var v))
                        taggedVecs.Add((tl[0].Id, v));
                foreach (var (iid, tl) in itTags)
                    if (tl.Count > 0 && tagById.ContainsKey(tl[0].Id) && vecMap.TryGetValue((EmbeddingEntity.Item, iid), out var v))
                        taggedVecs.Add((tl[0].Id, v));
            }
        }

        (Tag Tag, double Confidence, string Reason)? MatchByEmbedding(string entity, string id)
        {
            if (vecMap is null || taggedVecs.Count == 0 || !vecMap.TryGetValue((entity, id), out var qv)) return null;
            var neighbors = new List<(string TagId, double Sim)>();
            foreach (var (tid, tv) in taggedVecs)
            {
                double sim = Dot(qv, tv);
                if (sim >= MinNeighborSim) neighbors.Add((tid, sim));
            }
            if (neighbors.Count == 0) return null;

            var top = neighbors.OrderByDescending(x => x.Sim).Take(5).ToList();
            var scores = new Dictionary<string, double>(StringComparer.Ordinal);
            double total = 0;
            foreach (var (tid, sim) in top)
            {
                scores[tid] = scores.GetValueOrDefault(tid) + sim;
                total += sim;
            }
            var best = scores.OrderByDescending(kv => kv.Value).First();
            double conf = total > 0 ? (best.Value / total) * top[0].Sim : 0;
            if (conf < MinVoteConfidence || !tagById.TryGetValue(best.Key, out var tag)) return null;
            return (tag, Math.Round(conf, 2), $"유사 기록 {top.Count}건 기반");
        }

        var results = new List<TagSuggestion>();

        // 1) Uncategorized events (newest first)
        foreach (var e in events.GetAllActive().OrderByDescending(x => x.Start, StringComparer.Ordinal))
        {
            if (results.Count >= maxResults) break;
            if (evTags.TryGetValue(e.Id, out var tl) && tl.Count > 0) continue;
            string hay = e.Body.Length == 0 ? e.Title : e.Title + " " + e.Body;
            var match = MatchByRules(hay, activeTags) ?? MatchByEmbedding(EmbeddingEntity.Event, e.Id);
            if (match is { } m)
                results.Add(new TagSuggestion(EntityNames.Event, e.Id, e.Start.Length >= 10 ? e.Start[..10] : e.Start, e.Title, m.Tag, m.Confidence, m.Reason));
        }

        // 2) Uncategorized items (newest first)
        foreach (var i in items.GetForSearch(null, null, includeDeleted: false).OrderByDescending(x => x.Day, StringComparer.Ordinal))
        {
            if (results.Count >= maxResults) break;
            if (itTags.TryGetValue(i.Id, out var tl) && tl.Count > 0) continue;
            var match = MatchByRules(i.Content, activeTags) ?? MatchByEmbedding(EmbeddingEntity.Item, i.Id);
            if (match is { } m)
                results.Add(new TagSuggestion(EntityNames.Item, i.Id, i.Day, i.Content, m.Tag, m.Confidence, m.Reason));
        }

        return results.OrderByDescending(r => r.Confidence).ThenByDescending(r => r.Day, StringComparer.Ordinal).Take(maxResults).ToList();
    }

    private static double Dot(float[] a, float[] b)
    {
        if (a.Length != b.Length) return -1;
        double s = 0;
        for (int i = 0; i < a.Length; i++) s += a[i] * b[i];
        return s;
    }
}
