namespace DeskCal.Data;

/// <summary>
/// The folders that sort the notes (not the shared folder a sync writes to), by the same rules as M-MobileMemo's MemoServices. A note
/// carries its folder's name to the other devices; this device's list and order, and so an empty folder, stay here in the settings.
/// </summary>
public sealed class NoteFolders(SettingsStore settings, NoteRepository notes)
{
    private const string Key = "memo.folders";

    /// <summary>The longest name the screens let one type, as on the phone.</summary>
    public const int MaxNameLength = 30;

    /// <summary>This device's folders in its own order, then the ones only the notes name (made on another device).</summary>
    public IReadOnlyList<string> List()
    {
        var own = Own();
        return [.. own, .. notes.List().Select(n => n.Folder).OfType<string>().Distinct().Except(own).Order(StringComparer.CurrentCulture)];
    }

    private List<string> Own() => [.. (settings.GetString(Key) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    /// <summary>A typed name as it is stored. Upper and lower case are different names.</summary>
    public static string Clean(string name) => name.Trim().Replace('\n', ' ');

    /// <returns>False when the name is empty or already there.</returns>
    public bool Add(string name)
    {
        name = Clean(name);
        if (name.Length == 0 || List().Contains(name)) return false;
        settings.SetString(Key, string.Join('\n', [.. Own(), name]));
        return true;
    }

    /// <summary>Rename (newName set) or remove (newName null) a folder; its notes move along or out of any folder, none is deleted.</summary>
    /// <returns>False when there is no such folder, or the new name is empty or another folder's.</returns>
    public bool Change(string name, string? newName)
    {
        newName = newName is null ? null : Clean(newName);
        var all = List();
        if (!all.Contains(name) || newName is { Length: 0 } || (newName is not null && newName != name && all.Contains(newName))) return false;
        var own = Own();
        int i = own.IndexOf(name);
        if (i < 0) { if (newName is not null) own.Add(newName); }
        else if (newName is null) own.RemoveAt(i);
        else own[i] = newName;
        settings.SetString(Key, string.Join('\n', own));
        notes.SetFolder([.. notes.List().Where(n => n.Folder == name).Select(n => n.Id)], newName);
        return true;
    }
}
