using DeskCal.Core;

namespace DeskCal.Data;

/// <summary>
/// The order the user put the notes in by dragging. It stays on this device: the settings hold the ids, the notes themselves (and their
/// edit times, which a sync compares) are not touched. Until something is moved the notes are listed as ever, the last edited first.
/// </summary>
public sealed class NoteOrder(SettingsStore settings, NoteRepository notes)
{
    private const string Key = "memo.order";

    /// <summary>The user moved notes.</summary>
    public event Action? Changed;

    /// <summary>The notes in the user's order.</summary>
    public IReadOnlyList<Note> List() =>
        Sort(notes.List(), (settings.GetString(Key) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Put the <paramref name="moved"/> notes together before the shown note number <paramref name="at"/> (behind the last one: at the end).</summary>
    /// <param name="shown">The ids of the listed notes as the user sees them, which may be older than what is stored; the notes a folder or a search leaves out keep their places.</param>
    /// <returns>False, and nothing is stored, when that changes nothing.</returns>
    public bool Move(IReadOnlyList<string> shown, IReadOnlyCollection<string> moved, int at)
    {
        var all = List().Select(n => n.Id).ToList();
        var next = Rearrange(all, shown, moved, at);
        if (next.SequenceEqual(Rearrange(all, shown, [], 0))) return false;
        settings.SetString(Key, string.Join('\n', next));
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Notes in the order of these ids. Notes without a place (new, or from another device) come first, the newest on top: by when they were
    /// made, so that editing one does not move it. Without any ids the notes stay as they are.
    /// </summary>
    public static IReadOnlyList<Note> Sort(IReadOnlyList<Note> notes, IReadOnlyList<string> order)
    {
        if (order.Count == 0) return notes;
        var place = new Dictionary<string, int>();
        foreach (string id in order) place.TryAdd(id, place.Count);
        return [.. notes.OrderBy(n => place.GetValueOrDefault(n.Id, -1)).ThenByDescending(n => n.CreatedAt)];
    }

    /// <summary>All ids after moving some of the shown ones: the shown ids share out the places they had, every other id stays where it is.</summary>
    public static IReadOnlyList<string> Rearrange(IReadOnlyList<string> all, IReadOnlyList<string> shown, IReadOnlyCollection<string> moved, int at)
    {
        var known = all.ToHashSet();      // a shown note may have been deleted meanwhile
        var next = new Queue<string>(shown.Take(at).Except(moved).Concat(shown.Where(moved.Contains)).Concat(shown.Skip(at).Except(moved)).Where(known.Contains));
        var places = next.ToHashSet();
        return [.. all.Select(id => places.Contains(id) ? next.Dequeue() : id)];
    }
}
