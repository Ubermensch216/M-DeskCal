namespace DeskCal.Core;

public enum NoteLineKind { Text, Todo, Done }

public sealed record NoteRun(string Text, bool Highlight = false, bool Bold = false);

public sealed record NoteLine(NoteLineKind Kind, IReadOnlyList<NoteRun> Runs)
{
    public string Plain => string.Concat(Runs.Select(r => r.Text));
}

/// <summary>
/// Reads the formatting M-MobileMemo writes into a memo as plain text: a line starting <c>- [ ] </c> / <c>- [x] </c> is a checklist
/// item, <c>==text==</c> is highlighted, <c>**text**</c> is bold. Must give the same result as M-MobileMemo's <c>MemoText</c>.
/// </summary>
public static class NoteText
{
    private const string TodoMark = "- [ ] ", DoneMark = "- [x] ";

    public static IReadOnlyList<NoteLine> Parse(string? content) =>
        (content ?? "").ReplaceLineEndings("\n").Split('\n').Select(line =>
        {
            var kind = line.StartsWith(TodoMark, StringComparison.Ordinal) ? NoteLineKind.Todo
                : line.StartsWith(DoneMark, StringComparison.OrdinalIgnoreCase) ? NoteLineKind.Done
                : NoteLineKind.Text;
            return new NoteLine(kind, Runs(kind == NoteLineKind.Text ? line : line[TodoMark.Length..]));
        }).ToList();

    /// <summary>The memo's title, else its first line with text (without the marks), else a placeholder.</summary>
    public static string DisplayTitle(string title, string content) =>
        title.Trim() is { Length: > 0 } t ? t
        : Parse(content).Select(l => l.Plain.Trim()).FirstOrDefault(s => s.Length > 0) ?? "제목 없음";

    // A mark without its closing pair, or an empty pair ("===="), stays literal text.
    private static List<NoteRun> Runs(string line)
    {
        var runs = new List<NoteRun>();
        int start = 0, i = 0;
        while (i < line.Length - 1)
        {
            string mark = line.Substring(i, 2);
            int close = mark is "==" or "**" ? line.IndexOf(mark, i + 2, StringComparison.Ordinal) : -1;
            if (close <= i + 2) { i++; continue; }
            if (i > start) runs.Add(new NoteRun(line[start..i]));
            runs.Add(new NoteRun(line[(i + 2)..close], Highlight: mark == "==", Bold: mark == "**"));
            i = start = close + 2;
        }
        if (start < line.Length) runs.Add(new NoteRun(line[start..]));
        return runs;
    }
}
